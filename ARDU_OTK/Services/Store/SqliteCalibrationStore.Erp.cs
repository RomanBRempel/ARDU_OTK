using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Shared.Erp;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.Services.Store;

/// <summary>Настройки выгрузки в Strigon ERP. Пустой адрес или токен — выгрузка не настроена.</summary>
public sealed record ErpSettings(bool Enabled, string Url, string Token)
{
    public bool IsConfigured => Enabled && Url.Length > 0 && Token.Length > 0;
}

/// <summary>Выгрузка в Strigon ERP: настройки и чтение того, что ещё не отправлено.</summary>
/// <remarks>
/// <para>
/// Очереди как таблицы нет: очередь — это сами прогоны и отметки, а в настройках
/// хранится, докуда они уже отправлены. Так выгрузка не может разойтись с
/// реестром, и ничего не надо удалять: реестр станции остаётся полным при
/// любой судьбе ERP.
/// </para>
/// <para>
/// Курсор прогонов останавливается на первом открытом прогоне: прогон с меньшим
/// номером может закончиться позже большего, и курсор, перепрыгнувший через
/// него, потерял бы его навсегда. Брошенные прогоны закрывает уборка на старте.
/// </para>
/// </remarks>
public sealed partial class SqliteCalibrationStore
{
    private const string SettingErpPrefix = "erp.";
    private const string SettingErpEnabled = "erp.enabled";
    private const string SettingErpUrl = "erp.url";
    private const string SettingErpToken = "erp.token";
    private const string SettingErpRunCursor = "erp.runCursor";
    private const string SettingErpPrecheckCursor = "erp.precheckCursor";

    private static readonly byte[] ErpTokenEntropy = Encoding.UTF8.GetBytes("ARDU_OTK.erp-token/1");

    /// <summary>
    /// v9 → v10: UID платы в прогоне.
    /// </summary>
    /// <remarks>
    /// Только добавление столбца с <c>NULL</c>: старые прогоны остаются «UID не
    /// известен» — так и есть. 🔴 Литерал заморожен в форме версии 10.
    /// </remarks>
    private const string MigrateV9ToV10Sql = """
        ALTER TABLE Run ADD COLUMN BoardUid TEXT;

        PRAGMA user_version = 10;
        """;

    public async Task<ErpSettings> GetErpSettingsAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var values = await ReadSettingsAsync(connection, null, SettingErpPrefix, ct).ConfigureAwait(false);
            return new ErpSettings(
                values.TryGetValue(SettingErpEnabled, out var enabled) && enabled == "1",
                values.TryGetValue(SettingErpUrl, out var url) ? url : string.Empty,
                values.TryGetValue(SettingErpToken, out var token) ? UnprotectToken(token) : string.Empty);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Сохраняет настройки. Смена адреса ERP сбрасывает курсоры: другая ERP
    /// должна получить реестр целиком (повтор безопасен — ERP узнаёт записи).
    /// </summary>
    public async Task SaveErpSettingsAsync(ErpSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var now = FormatUtc(DateTimeOffset.UtcNow);
                var values = await ReadSettingsAsync(connection, transaction, SettingErpPrefix, ct).ConfigureAwait(false);
                var url = settings.Url.Trim();
                if (!values.TryGetValue(SettingErpUrl, out var oldUrl) || !string.Equals(oldUrl, url, StringComparison.OrdinalIgnoreCase))
                {
                    await UpsertSettingAsync(connection, transaction, SettingErpRunCursor, null, now, ct).ConfigureAwait(false);
                    await UpsertSettingAsync(connection, transaction, SettingErpPrecheckCursor, null, now, ct).ConfigureAwait(false);
                }

                await UpsertSettingAsync(connection, transaction, SettingErpEnabled, settings.Enabled ? "1" : "0", now, ct).ConfigureAwait(false);
                await UpsertSettingAsync(connection, transaction, SettingErpUrl, url, now, ct).ConfigureAwait(false);
                await UpsertSettingAsync(connection, transaction, SettingErpToken,
                    settings.Token.Trim().Length == 0 ? null : ProtectToken(settings.Token.Trim()), now, ct).ConfigureAwait(false);
                await CommitAsync(transaction, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Сдвигает курсор прогонов: всё до <paramref name="runId"/> включительно отправлено.</summary>
    public Task SetErpRunCursorAsync(long runId, CancellationToken ct = default) =>
        SetErpCursorAsync(SettingErpRunCursor, runId, ct);

    /// <summary>Сдвигает курсор отметок (rowid таблицы Precheck).</summary>
    public Task SetErpPrecheckCursorAsync(long rowId, CancellationToken ct = default) =>
        SetErpCursorAsync(SettingErpPrecheckCursor, rowId, ct);

    /// <summary>
    /// Завершённые прогоны после курсора, по порядку, до первого открытого.
    /// </summary>
    /// <returns>Пачка и номер последнего прогона в ней (новый курсор); пусто — нечего слать.</returns>
    public async Task<(IReadOnlyList<ErpRun> Runs, long LastId)> ListRunsForErpAsync(int limit, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var cursor = await ReadCursorAsync(connection, SettingErpRunCursor, ct).ConfigureAwait(false);

            var rows = new List<(long Id, ErpRun Run)>();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT Id, UnitIdRawAtRun, UnitIdAtRun, Verdict, Operator, StartedUtc, EndedUtc,
                           BoardUid, VerdictReason, FailedStage, ReferenceNameAtRun, ReferenceHash,
                           FirmwareBanner, AppVersion, CheckCount, FailedCheckCount
                    FROM Run WHERE Id > $cursor ORDER BY Id LIMIT $limit;
                    """;
                AddParameter(command, "$cursor", cursor);
                AddParameter(command, "$limit", limit);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (reader.IsDBNull(6))
                    {
                        break; // открытый прогон: дальше курсор не идёт
                    }

                    var raw = reader.GetString(1);
                    rows.Add((reader.GetInt64(0), new ErpRun(
                        reader.GetInt64(0),
                        raw.Length > 0 ? raw : reader.GetString(2),
                        reader.IsDBNull(3) ? VerdictAborted : reader.GetString(3),
                        reader.GetString(4).Length > 0 ? reader.GetString(4) : "—",
                        ParseUtc(reader.GetString(5)),
                        ParseUtc(reader.GetString(6)),
                        NullIfEmpty(reader, 7),
                        NullIfEmpty(reader, 8),
                        NullIfEmpty(reader, 9),
                        NullIfEmpty(reader, 10),
                        NullIfEmpty(reader, 11),
                        NullIfEmpty(reader, 12),
                        NullIfEmpty(reader, 13),
                        reader.GetInt32(14),
                        reader.GetInt32(15),
                        [])));
                }
            }

            var runs = new List<ErpRun>(rows.Count);
            foreach (var (id, run) in rows)
            {
                runs.Add(run.FailedCheckCount == 0
                    ? run
                    : run with { FailedChecks = await ReadFailedChecksAsync(connection, id, ct).ConfigureAwait(false) });
            }

            return (runs, rows.Count == 0 ? cursor : rows[^1].Id);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Отметки предпроверки после курсора (свои и пришедшие от соседей), по порядку записи.</summary>
    public async Task<(IReadOnlyList<ErpPrecheck> Prechecks, long LastRowId)> ListPrechecksForErpAsync(int limit, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var cursor = await ReadCursorAsync(connection, SettingErpPrecheckCursor, ct).ConfigureAwait(false);

            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT rowid, {PrecheckColumns} FROM Precheck WHERE rowid > $cursor ORDER BY rowid LIMIT $limit;";
            AddParameter(command, "$cursor", cursor);
            AddParameter(command, "$limit", limit);

            var items = new List<ErpPrecheck>();
            var last = cursor;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                last = reader.GetInt64(0);
                // Столбцы после rowid — в порядке PrecheckColumns.
                items.Add(new ErpPrecheck(
                    reader.GetString(1),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetString(11),
                    ParseUtc(reader.GetString(13)),
                    NullIfEmpty(reader, 7),
                    NullIfEmpty(reader, 8),
                    NullIfEmpty(reader, 9),
                    NullIfEmpty(reader, 10),
                    NullIfEmpty(reader, 12),
                    NullIfEmpty(reader, 16),
                    NullIfEmpty(reader, 17),
                    reader.GetString(18),
                    FlagFromDb(reader, 19),
                    FlagFromDb(reader, 20)));
            }

            return (items, last);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<IReadOnlyList<ErpFailedCheck>> ReadFailedChecksAsync(
        SqliteConnection connection, long runId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CheckId, Title, Detail, Measured, LimitValue
            FROM RunCheck WHERE RunId = $runId AND Outcome = 'Fail' ORDER BY Id;
            """;
        AddParameter(command, "$runId", runId);
        var checks = new List<ErpFailedCheck>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            checks.Add(new ErpFailedCheck(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : FiniteOrNull(reader.GetDouble(3)),
                reader.IsDBNull(4) ? null : FiniteOrNull(reader.GetDouble(4))));
        }

        return checks;
    }

    private async Task SetErpCursorAsync(string key, long value, CancellationToken ct)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await UpsertSettingAsync(connection, transaction, key, value.ToString(CultureInfo.InvariantCulture),
                    FormatUtc(DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
                await CommitAsync(transaction, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<long> ReadCursorAsync(SqliteConnection connection, string key, CancellationToken ct)
    {
        var values = await ReadSettingsAsync(connection, null, key, ct).ConfigureAwait(false);
        return values.TryGetValue(key, out var text)
            && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private static string? NullIfEmpty(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) || reader.GetString(ordinal).Length == 0 ? null : reader.GetString(ordinal);

    // JSON не знает NaN и бесконечности: замер «не получен» — это null.
    private static double? FiniteOrNull(double value) => double.IsFinite(value) ? value : null;

    /// <summary>Токен станции даёт право писать в журнал ERP: на диске — только под DPAPI пользователя.</summary>
    private static string ProtectToken(string token, byte[]? entropy = null) =>
        "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token), entropy ?? ErpTokenEntropy, DataProtectionScope.CurrentUser));

    private static string UnprotectToken(string stored, byte[]? entropy = null)
    {
        if (!stored.StartsWith("dpapi:", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        try
        {
            return Encoding.UTF8.GetString(
                ProtectedData.Unprotect(Convert.FromBase64String(stored[6..]), entropy ?? ErpTokenEntropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Чужой профиль Windows или испорченная запись: токен ввести заново.
            return string.Empty;
        }
    }
}
