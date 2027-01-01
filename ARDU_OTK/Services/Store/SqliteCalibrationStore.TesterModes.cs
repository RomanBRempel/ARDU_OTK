using ARDU_OTK.Shared.Erp;
using ARDU_OTK.Shared.Precheck;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.Services.Store;

/// <summary>Режим тестера, выбранный мастеру (<see cref="TesterModeSetting"/>).</summary>
public sealed partial class SqliteCalibrationStore
{
    /// <summary>Режимы мастеров, известные станции: из ERP и выбранные здесь.</summary>
    public async Task<IReadOnlyDictionary<Guid, TesterModeSetting>> ListTesterModesAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            return await ReadTesterModesAsync(connection, null, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Режим мастеру выбран на этой станции. Время выбора — сейчас, но не раньше
    /// записанного: выбор на станции — последний, даже если часы ERP впереди.
    /// </summary>
    public async Task<TesterModeSetting> SaveLocalTesterModeAsync(Guid masterId, string mode, CancellationToken ct = default)
    {
        if (masterId == Guid.Empty)
        {
            throw new CalibrationStoreException("Режим выбирается мастеру: тестер без мастера не переключается.");
        }

        if (!TesterModes.IsKnown(mode))
        {
            throw new CalibrationStoreException("Режим тестера — FC, ESC или GPS.");
        }

        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var current = await ReadTesterModesAsync(connection, transaction, ct).ConfigureAwait(false);
                var now = TesterModeSetting.Normalize(DateTimeOffset.UtcNow);
                if (current.TryGetValue(masterId, out var known) && now <= known.SetAtUtc)
                {
                    now = known.SetAtUtc.AddMilliseconds(1);
                }

                var setting = new TesterModeSetting(masterId, mode, now, TesterModeSources.Local);
                await UpsertTesterModeAsync(connection, transaction, setting, ct).ConfigureAwait(false);
                await CommitAsync(transaction, ct).ConfigureAwait(false);
                return setting;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Выбор слесарей из ERP: записывается то, что новее известного станции
    /// (<see cref="TesterModeSync.MergeFromErp"/>).
    /// </summary>
    /// <returns>Сколько мастеров сменили режим.</returns>
    public async Task<int> MergeErpTesterModesAsync(IReadOnlyList<ErpTesterMode> incoming, CancellationToken ct = default)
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
                var current = await ReadTesterModesAsync(connection, transaction, ct).ConfigureAwait(false);
                var newer = TesterModeSync.MergeFromErp(current, incoming);
                foreach (var setting in newer)
                {
                    await UpsertTesterModeAsync(connection, transaction, setting, ct).ConfigureAwait(false);
                }

                await CommitAsync(transaction, ct).ConfigureAwait(false);
                return newer.Count;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<Dictionary<Guid, TesterModeSetting>> ReadTesterModesAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT MasterId, Mode, SetUtc, Source FROM TesterMode;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var modes = new Dictionary<Guid, TesterModeSetting>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (Guid.TryParse(reader.GetString(0), out var master))
            {
                modes[master] = new TesterModeSetting(master, reader.GetString(1), ParseUtc(reader.GetString(2)), reader.GetString(3));
            }
        }

        return modes;
    }

    private static Task UpsertTesterModeAsync(
        SqliteConnection connection, SqliteTransaction transaction, TesterModeSetting setting, CancellationToken ct) =>
        ExecuteAsync(
            connection,
            transaction,
            """
            INSERT INTO TesterMode (MasterId, Mode, SetUtc, Source) VALUES ($master, $mode, $set, $source)
            ON CONFLICT (MasterId) DO UPDATE SET Mode = excluded.Mode, SetUtc = excluded.SetUtc, Source = excluded.Source;
            """,
            ct,
            ("$master", setting.MasterId.ToString("D", System.Globalization.CultureInfo.InvariantCulture)),
            ("$mode", setting.Mode),
            ("$set", FormatUtc(setting.SetAtUtc)),
            ("$source", setting.Source));
}
