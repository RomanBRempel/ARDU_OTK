using System.Globalization;
using ARDU_OTK.Shared.Precheck;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.Services.Store;

/// <summary>Справочник сервисных бортов (<see cref="ServiceBoardRecord"/>).</summary>
public sealed partial class SqliteCalibrationStore
{
    private const string ServiceBoardColumns = "BoardUid, Note, IsActive, ChangedUtc, ChangedBy, Signature";

    /// <summary>Все редакции справочника, включённые и выключенные, по UID.</summary>
    public async Task<IReadOnlyList<ServiceBoardRecord>> ListServiceBoardsAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {ServiceBoardColumns} FROM ServiceBoard ORDER BY BoardUid;";
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var boards = new List<ServiceBoardRecord>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                boards.Add(ReadServiceBoard(reader));
            }

            return boards;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Новая редакция сервисного борта с этой станции: ставит UID в сервис
    /// (<paramref name="isActive"/>) или выводит из него. Подписывается ключом
    /// сети; без ключа редакция остаётся только на этой станции.
    /// </summary>
    public async Task<ServiceBoardRecord> SaveServiceBoardAsync(
        string boardUid,
        string note,
        bool isActive,
        byte[]? key,
        CancellationToken ct = default)
    {
        var uid = ServiceBoardRecord.NormalizeUid(boardUid)
            ?? throw new CalibrationStoreException(
                $"UID — hex-знаки, до {ServiceBoardRecord.MaxUidLength}, как его показывает станция у подключённого полётника.");
        var trimmedNote = (note ?? string.Empty).Trim();
        if (trimmedNote.Length > ServiceBoardRecord.MaxNoteLength || trimmedNote.Contains('\n', StringComparison.Ordinal))
        {
            throw new CalibrationStoreException($"Пометка — одной строкой, до {ServiceBoardRecord.MaxNoteLength} знаков.");
        }

        ThrowIfDisposed();
        var node = await GetNodeIdAsync(ct).ConfigureAwait(false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var current = await ReadServiceBoardAsync(connection, transaction, uid, ct).ConfigureAwait(false);

                if (isActive && current?.IsActive != true)
                {
                    var active = await ScalarAsync(
                        connection, transaction, "SELECT COUNT(*) FROM ServiceBoard WHERE IsActive = 1;", ct).ConfigureAwait(false);
                    if (Convert.ToInt64(active, CultureInfo.InvariantCulture) >= ServiceBoardRecord.MaxActive)
                    {
                        throw new CalibrationStoreException(
                            $"В сервисе уже {ServiceBoardRecord.MaxActive} бортов — столько держит тестер. Выведите из сервиса проверенные.");
                    }
                }

                // Как у мастеров: местная правка всегда новее того, что станция
                // видит, даже если хранимая редакция пришла со станции, чьи часы впереди.
                var changedUtc = ParseUtc(FormatUtc(DateTimeOffset.UtcNow));
                if (current is not null && changedUtc <= current.ChangedUtc)
                {
                    changedUtc = current.ChangedUtc.AddMilliseconds(1);
                }

                var record = new ServiceBoardRecord(uid, trimmedNote, isActive, changedUtc, node, string.Empty);
                if (key is not null)
                {
                    record = record.Sign(key);
                }

                if (current is not null && !record.IsNewerThan(current))
                {
                    throw new CalibrationStoreException(
                        "Правка не сохранена: в справочнике более поздняя редакция. Обновите список и повторите.");
                }

                await UpsertServiceBoardAsync(connection, transaction, record, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return record;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Принимает редакции сервисных бортов: каждая заменяет хранимую, если она
    /// новее (<see cref="ServiceBoardRecord.IsNewerThan"/>).
    /// </summary>
    /// <param name="key">Ключ сети для проверки подписи; <c>null</c> — редакции свои, не проверяются.</param>
    /// <returns>Сколько редакций принято.</returns>
    public async Task<int> MergeServiceBoardsAsync(IEnumerable<ServiceBoardRecord> incoming, byte[]? key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var accepted = 0;
                foreach (var board in incoming)
                {
                    if (key is not null && !board.IsAcceptable(key))
                    {
                        continue;
                    }

                    var current = await ReadServiceBoardAsync(connection, transaction, board.BoardUid, ct).ConfigureAwait(false);
                    if (current is not null && !board.IsNewerThan(current))
                    {
                        continue;
                    }

                    await UpsertServiceBoardAsync(connection, transaction, board, ct).ConfigureAwait(false);
                    accepted++;
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return accepted;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<ServiceBoardRecord?> ReadServiceBoardAsync(
        SqliteConnection connection, SqliteTransaction transaction, string uid, CancellationToken ct)
    {
        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = $"SELECT {ServiceBoardColumns} FROM ServiceBoard WHERE BoardUid = $uid;";
        AddParameter(select, "$uid", uid);
        await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadServiceBoard(reader) : null;
    }

    private static Task UpsertServiceBoardAsync(
        SqliteConnection connection, SqliteTransaction transaction, ServiceBoardRecord board, CancellationToken ct) =>
        ExecuteAsync(
            connection,
            transaction,
            $"""
            INSERT INTO ServiceBoard ({ServiceBoardColumns})
            VALUES ($uid, $note, $active, $changed, $by, $sig)
            ON CONFLICT(BoardUid) DO UPDATE SET
                Note = excluded.Note, IsActive = excluded.IsActive,
                ChangedUtc = excluded.ChangedUtc, ChangedBy = excluded.ChangedBy, Signature = excluded.Signature;
            """,
            ct,
            ("$uid", board.BoardUid),
            ("$note", board.Note),
            ("$active", board.IsActive ? 1 : 0),
            ("$changed", FormatUtc(board.ChangedUtc)),
            ("$by", board.ChangedBy),
            ("$sig", board.Signature));

    private static ServiceBoardRecord ReadServiceBoard(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2) != 0,
            ParseUtc(reader.GetString(3)),
            reader.GetString(4),
            reader.GetString(5));
}
