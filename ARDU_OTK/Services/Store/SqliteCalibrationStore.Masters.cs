using System.Globalization;
using ARDU_OTK.Shared.Precheck;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.Services.Store;

/// <summary>Справочник мастеров (<see cref="MasterRecord"/>).</summary>
public sealed partial class SqliteCalibrationStore
{
    private const string MasterColumns = "Id, Code, Name, IsActive, ChangedUtc, ChangedBy, Signature";

    /// <summary>Все мастера, включённые и выключенные, по ФИО.</summary>
    public async Task<IReadOnlyList<MasterRecord>> ListMastersAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {MasterColumns} FROM Master ORDER BY Name COLLATE NOCASE, Id;";
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var masters = new List<MasterRecord>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                masters.Add(ReadMaster(reader));
            }

            return masters;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Новая редакция мастера с этой станции: заводит нового или правит
    /// существующего. Подписывается ключом сети; без ключа редакция остаётся
    /// только на этой станции — соседи её не примут.
    /// </summary>
    public async Task<MasterRecord> SaveMasterAsync(
        Guid id,
        string code,
        string name,
        bool isActive,
        byte[]? key,
        CancellationToken ct = default)
    {
        var trimmedName = (name ?? string.Empty).Trim();
        var trimmedCode = (code ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
        {
            throw new CalibrationStoreException("У мастера должно быть ФИО.");
        }

        if (trimmedName.Length > MasterRecord.MaxNameLength || trimmedCode.Length > MasterRecord.MaxCodeLength)
        {
            throw new CalibrationStoreException(
                $"ФИО — до {MasterRecord.MaxNameLength} знаков, табельный номер — до {MasterRecord.MaxCodeLength}.");
        }

        if (trimmedName.Contains('\n', StringComparison.Ordinal) || trimmedCode.Contains('\n', StringComparison.Ordinal))
        {
            throw new CalibrationStoreException("ФИО и табельный номер — одной строкой.");
        }

        ThrowIfDisposed();
        var node = await GetNodeIdAsync(ct).ConfigureAwait(false);
        var masterId = id == Guid.Empty ? Guid.NewGuid() : id;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var current = await ReadMasterAsync(connection, transaction, masterId, ct).ConfigureAwait(false);

                // 🔴 Редакции сходятся по ChangedUtc (последний пишущий побеждает), а
                // часы станций не сверены. Если хранимая редакция пришла со станции,
                // чьи часы впереди, правка «по своим часам» проигрывала бы ей и молча
                // терялась. Местная правка — всегда новее того, что станция видит:
                // её время не раньше хранимого плюс миллисекунда (точность хранения:
                // подпись считается по тому, что прочтут из базы).
                var changedUtc = ParseUtc(FormatUtc(DateTimeOffset.UtcNow));
                if (current is not null && changedUtc <= current.ChangedUtc)
                {
                    changedUtc = current.ChangedUtc.AddMilliseconds(1);
                }

                var record = new MasterRecord(masterId, trimmedCode, trimmedName, isActive, changedUtc, node, string.Empty);
                if (key is not null)
                {
                    record = record.Sign(key);
                }

                // Правка, которую слияние не примет, не сохранена — и сообщать о
                // ней как о сохранённой нельзя.
                if (current is not null && !record.IsNewerThan(current))
                {
                    throw new CalibrationStoreException(
                        "Правка мастера не сохранена: в справочнике более поздняя редакция. Обновите список и повторите.");
                }

                await UpsertMasterAsync(connection, transaction, record, ct).ConfigureAwait(false);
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
    /// Принимает редакции мастеров: каждая заменяет хранимую, если она новее
    /// (<see cref="MasterRecord.IsNewerThan"/>).
    /// </summary>
    /// <param name="key">Ключ сети для проверки подписи; <c>null</c> — редакции свои, не проверяются.</param>
    /// <returns>Сколько редакций принято.</returns>
    public async Task<int> MergeMastersAsync(IEnumerable<MasterRecord> incoming, byte[]? key, CancellationToken ct = default)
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
                foreach (var master in incoming)
                {
                    if (key is not null && !master.IsAcceptable(key))
                    {
                        continue;
                    }

                    var current = await ReadMasterAsync(connection, transaction, master.Id, ct).ConfigureAwait(false);
                    if (current is not null && !master.IsNewerThan(current))
                    {
                        continue;
                    }

                    await UpsertMasterAsync(connection, transaction, master, ct).ConfigureAwait(false);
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

    private static async Task<MasterRecord?> ReadMasterAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid id, CancellationToken ct)
    {
        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = $"SELECT {MasterColumns} FROM Master WHERE Id = $id;";
        AddParameter(select, "$id", id.ToString("D", CultureInfo.InvariantCulture));
        await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadMaster(reader) : null;
    }

    private static Task UpsertMasterAsync(
        SqliteConnection connection, SqliteTransaction transaction, MasterRecord master, CancellationToken ct) =>
        ExecuteAsync(
            connection,
            transaction,
            $"""
            INSERT INTO Master ({MasterColumns})
            VALUES ($id, $code, $name, $active, $changed, $by, $sig)
            ON CONFLICT(Id) DO UPDATE SET
                Code = excluded.Code, Name = excluded.Name, IsActive = excluded.IsActive,
                ChangedUtc = excluded.ChangedUtc, ChangedBy = excluded.ChangedBy, Signature = excluded.Signature;
            """,
            ct,
            ("$id", master.Id.ToString("D", CultureInfo.InvariantCulture)),
            ("$code", master.Code),
            ("$name", master.Name),
            ("$active", master.IsActive ? 1 : 0),
            ("$changed", FormatUtc(master.ChangedUtc)),
            ("$by", master.ChangedBy),
            ("$sig", master.Signature));

    private static MasterRecord ReadMaster(SqliteDataReader reader) =>
        new(
            Guid.Parse(reader.GetString(0)),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3) != 0,
            ParseUtc(reader.GetString(4)),
            reader.GetString(5),
            reader.GetString(6));
}
