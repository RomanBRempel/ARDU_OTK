using ARDU_OTK.Shared.Esc;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.Services.Store;

/// <summary>
/// Действующие настройки регуляторов AM32 сети (<see cref="EscSettingsRecord"/>):
/// одна редакция на станцию, расходится по сети как справочник сервисных бортов.
/// </summary>
public sealed partial class SqliteCalibrationStore
{
    private const string EscSettingsColumns = "Id, MinFirmware, Fields, Note, ChangedUtc, ChangedBy, Signature";

    /// <summary>Действующая редакция; <c>null</c> — набор ни разу не задавался.</summary>
    public async Task<EscSettingsRecord?> GetEscSettingsAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            return await ReadEscSettingsAsync(connection, null, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Новая редакция с этой станции: набор <paramref name="settings"/> или
    /// очистка (<c>null</c> — регуляторы не проверяются). Подписывается ключом
    /// сети; без ключа редакция остаётся только на этой станции.
    /// </summary>
    public async Task<EscSettingsRecord> SaveEscSettingsAsync(
        EscSettings? settings,
        string note,
        byte[]? key,
        CancellationToken ct = default)
    {
        var trimmedNote = (note ?? string.Empty).Trim();
        if (trimmedNote.Length > EscSettingsRecord.MaxNoteLength || trimmedNote.Contains('\n', StringComparison.Ordinal))
        {
            throw new CalibrationStoreException($"Пометка — одной строкой, до {EscSettingsRecord.MaxNoteLength} знаков.");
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
                var current = await ReadEscSettingsAsync(connection, transaction, ct).ConfigureAwait(false);

                // Как у сервисных бортов: местная правка всегда новее того, что
                // станция видит, даже если хранимая редакция пришла со станции,
                // чьи часы впереди.
                var changedUtc = ParseUtc(FormatUtc(DateTimeOffset.UtcNow));
                if (current is not null && changedUtc <= current.ChangedUtc)
                {
                    changedUtc = current.ChangedUtc.AddMilliseconds(1);
                }

                var record = new EscSettingsRecord(
                    Guid.NewGuid(),
                    settings?.MinFirmware ?? string.Empty,
                    settings?.FieldsText() ?? string.Empty,
                    trimmedNote,
                    changedUtc,
                    node,
                    string.Empty);
                if (key is not null)
                {
                    record = record.Sign(key);
                }

                await UpsertEscSettingsAsync(connection, transaction, record, ct).ConfigureAwait(false);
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
    /// Принимает редакцию соседа: она заменяет хранимую, если подписана сетью и
    /// новее (<see cref="EscSettingsRecord.IsNewerThan"/>).
    /// </summary>
    /// <returns><c>true</c> — редакция принята.</returns>
    public async Task<bool> MergeEscSettingsAsync(EscSettingsRecord incoming, byte[] key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(key);
        if (!incoming.IsAcceptable(key))
        {
            return false;
        }

        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var current = await ReadEscSettingsAsync(connection, transaction, ct).ConfigureAwait(false);
                if (current is not null && !incoming.IsNewerThan(current))
                {
                    return false;
                }

                await UpsertEscSettingsAsync(connection, transaction, incoming, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return true;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<EscSettingsRecord?> ReadEscSettingsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct)
    {
        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = $"SELECT {EscSettingsColumns} FROM EscSettings WHERE Slot = 1;";
        await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new EscSettingsRecord(
            Guid.Parse(reader.GetString(0)),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            ParseUtc(reader.GetString(4)),
            reader.GetString(5),
            reader.GetString(6));
    }

    private static Task UpsertEscSettingsAsync(
        SqliteConnection connection, SqliteTransaction transaction, EscSettingsRecord record, CancellationToken ct) =>
        ExecuteAsync(
            connection,
            transaction,
            $"""
            INSERT INTO EscSettings (Slot, {EscSettingsColumns})
            VALUES (1, $id, $fw, $fields, $note, $changed, $by, $sig)
            ON CONFLICT(Slot) DO UPDATE SET
                Id = excluded.Id, MinFirmware = excluded.MinFirmware, Fields = excluded.Fields,
                Note = excluded.Note, ChangedUtc = excluded.ChangedUtc, ChangedBy = excluded.ChangedBy,
                Signature = excluded.Signature;
            """,
            ct,
            ("$id", record.Id.ToString("D", System.Globalization.CultureInfo.InvariantCulture)),
            ("$fw", record.MinFirmware),
            ("$fields", record.FieldsText),
            ("$note", record.Note),
            ("$changed", FormatUtc(record.ChangedUtc)),
            ("$by", record.ChangedBy),
            ("$sig", record.Signature));
}
