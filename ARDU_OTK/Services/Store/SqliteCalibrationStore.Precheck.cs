using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Shared.Precheck;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.Services.Store;

/// <summary>Отметки предпроверки бортов: тестером ESP32 или самой станцией.</summary>
public sealed partial class SqliteCalibrationStore
{
    /// <summary>
    /// Ключ станции как узла сети отметок. Создаётся один раз и не меняется:
    /// по нему соседи ведут версионный вектор, и смена ключа выглядела бы как
    /// появление новой станции с пустой историей.
    /// </summary>
    private const string SettingNodeId = "workstation.nodeId";

    /// <summary>
    /// Обмен отметками со станциями в локальной сети включён. Отдельный ключ, а
    /// не поле <see cref="WorkstationSettings"/>: та сохраняется целиком, и
    /// экран, не знающий об обмене, выключал бы его при каждом сохранении.
    /// </summary>
    private const string SettingSyncEnabled = "workstation.syncEnabled";

    /// <summary>
    /// Отметки предпроверки — текущая форма, для создания базы с нуля.
    /// </summary>
    /// <remarks>
    /// 🔴 Записи неизменяемы: ни UPDATE, ни DELETE по этой таблице нет. Слияние
    /// наборов отметок между станциями сводится к объединению только при этом
    /// условии.
    /// </remarks>
    private const string PrecheckSchemaSql = """
        CREATE TABLE IF NOT EXISTS Precheck (
            Id            TEXT    PRIMARY KEY,
            OriginNode    TEXT    NOT NULL,
            OriginSeq     INTEGER NOT NULL,
            BoardUid      TEXT    NOT NULL,
            Source        TEXT    NOT NULL CHECK (Source IN ('esp32','station')),
            DeviceId      TEXT    NOT NULL,
            ReferenceId   TEXT    NOT NULL,
            ReferenceHash TEXT    NOT NULL,
            Firmware      TEXT    NOT NULL,
            BoardType     TEXT    NOT NULL,
            Verdict       TEXT    NOT NULL CHECK (Verdict IN ('pass','fail')),
            Detail        TEXT    NOT NULL,
            CheckedUtc    TEXT    NOT NULL,
            ReceivedUtc   TEXT    NOT NULL,
            Signature     TEXT    NOT NULL,
            MasterId      TEXT    NOT NULL DEFAULT '',
            MasterName    TEXT    NOT NULL DEFAULT '',
            Mode          TEXT    NOT NULL DEFAULT 'params' CHECK (Mode IN ('params','service','esc')),
            Gps           INTEGER,
            Compass       INTEGER,
            UNIQUE (OriginNode, OriginSeq)
        );

        CREATE INDEX IF NOT EXISTS IX_Precheck_Uid ON Precheck(BoardUid, CheckedUtc DESC);

        CREATE TABLE IF NOT EXISTS TesterMode (
            MasterId TEXT    PRIMARY KEY,
            Mode     TEXT    NOT NULL CHECK (Mode IN ('fc','esc','gps')),
            SetUtc   TEXT    NOT NULL,
            Source   TEXT    NOT NULL CHECK (Source IN ('erp','local'))
        );

        CREATE TABLE IF NOT EXISTS ServiceBoard (
            BoardUid   TEXT    PRIMARY KEY,
            Note       TEXT    NOT NULL,
            IsActive   INTEGER NOT NULL,
            ChangedUtc TEXT    NOT NULL,
            ChangedBy  TEXT    NOT NULL,
            Signature  TEXT    NOT NULL
        );

        -- Действующие настройки регуляторов AM32 сети (EscSettingsRecord):
        -- одна редакция, Slot всегда 1. Fields пусто — набор очищен.
        CREATE TABLE IF NOT EXISTS EscSettings (
            Slot        INTEGER PRIMARY KEY CHECK (Slot = 1),
            Id          TEXT    NOT NULL,
            MinFirmware TEXT    NOT NULL,
            Fields      TEXT    NOT NULL,
            Note        TEXT    NOT NULL,
            ChangedUtc  TEXT    NOT NULL,
            ChangedBy   TEXT    NOT NULL,
            Signature   TEXT    NOT NULL
        );

        CREATE TABLE IF NOT EXISTS Master (
            Id         TEXT    PRIMARY KEY,
            Code       TEXT    NOT NULL,
            Name       TEXT    NOT NULL,
            IsActive   INTEGER NOT NULL,
            ChangedUtc TEXT    NOT NULL,
            ChangedBy  TEXT    NOT NULL,
            Signature  TEXT    NOT NULL
        );
        """;

    /// <summary>
    /// v11 → v12: режим тестера — отметки регуляторов (<c>Precheck.Mode = 'esc'</c>)
    /// и режим, выбранный мастеру (<c>TesterMode</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ограничение столбца в SQLite не меняется на месте, поэтому <c>Precheck</c>
    /// перестраивается: те же столбцы в том же порядке, строки переносятся как есть
    /// вместе с <c>rowid</c> — на нём стоит курсор выгрузки в ERP, и без него
    /// отметки ушли бы в ERP второй раз или не ушли вовсе. Подписи не затрагиваются:
    /// значения не меняются.
    /// </para>
    /// <para>🔴 Литерал заморожен в форме версии 12.</para>
    /// </remarks>
    private const string MigrateV11ToV12Sql = """
        CREATE TABLE Precheck_v12 (
            Id            TEXT    PRIMARY KEY,
            OriginNode    TEXT    NOT NULL,
            OriginSeq     INTEGER NOT NULL,
            BoardUid      TEXT    NOT NULL,
            Source        TEXT    NOT NULL CHECK (Source IN ('esp32','station')),
            DeviceId      TEXT    NOT NULL,
            ReferenceId   TEXT    NOT NULL,
            ReferenceHash TEXT    NOT NULL,
            Firmware      TEXT    NOT NULL,
            BoardType     TEXT    NOT NULL,
            Verdict       TEXT    NOT NULL CHECK (Verdict IN ('pass','fail')),
            Detail        TEXT    NOT NULL,
            CheckedUtc    TEXT    NOT NULL,
            ReceivedUtc   TEXT    NOT NULL,
            Signature     TEXT    NOT NULL,
            MasterId      TEXT    NOT NULL DEFAULT '',
            MasterName    TEXT    NOT NULL DEFAULT '',
            Mode          TEXT    NOT NULL DEFAULT 'params' CHECK (Mode IN ('params','service','esc')),
            Gps           INTEGER,
            Compass       INTEGER,
            UNIQUE (OriginNode, OriginSeq)
        );

        INSERT INTO Precheck_v12 (rowid,
            Id, OriginNode, OriginSeq, BoardUid, Source, DeviceId, ReferenceId, ReferenceHash,
            Firmware, BoardType, Verdict, Detail, CheckedUtc, ReceivedUtc, Signature,
            MasterId, MasterName, Mode, Gps, Compass)
        SELECT rowid,
            Id, OriginNode, OriginSeq, BoardUid, Source, DeviceId, ReferenceId, ReferenceHash,
            Firmware, BoardType, Verdict, Detail, CheckedUtc, ReceivedUtc, Signature,
            MasterId, MasterName, Mode, Gps, Compass
        FROM Precheck;

        DROP TABLE Precheck;
        ALTER TABLE Precheck_v12 RENAME TO Precheck;
        CREATE INDEX IF NOT EXISTS IX_Precheck_Uid ON Precheck(BoardUid, CheckedUtc DESC);

        CREATE TABLE IF NOT EXISTS TesterMode (
            MasterId TEXT    PRIMARY KEY,
            Mode     TEXT    NOT NULL CHECK (Mode IN ('fc','esc','gps')),
            SetUtc   TEXT    NOT NULL,
            Source   TEXT    NOT NULL CHECK (Source IN ('erp','local'))
        );

        PRAGMA user_version = 12;
        """;

    /// <summary>
    /// v10 → v11: сервисная проверка — вид проверки и итоги GPS и компаса в
    /// отметке, справочник сервисных бортов.
    /// </summary>
    /// <remarks>
    /// Только добавления. Существующие отметки — сверки параметров (так они и
    /// подписаны), итогов датчиков у них нет. 🔴 Литерал заморожен в форме версии 11.
    /// </remarks>
    private const string MigrateV10ToV11Sql = """
        ALTER TABLE Precheck ADD COLUMN Mode    TEXT NOT NULL DEFAULT 'params' CHECK (Mode IN ('params','service'));
        ALTER TABLE Precheck ADD COLUMN Gps     INTEGER;
        ALTER TABLE Precheck ADD COLUMN Compass INTEGER;

        CREATE TABLE IF NOT EXISTS ServiceBoard (
            BoardUid   TEXT    PRIMARY KEY,
            Note       TEXT    NOT NULL,
            IsActive   INTEGER NOT NULL,
            ChangedUtc TEXT    NOT NULL,
            ChangedBy  TEXT    NOT NULL,
            Signature  TEXT    NOT NULL
        );

        PRAGMA user_version = 11;
        """;

    /// <summary>
    /// v8 → v9: мастера — справочник и мастер в отметке предпроверки.
    /// </summary>
    /// <remarks>
    /// Только добавления: два столбца с пустым значением по умолчанию и новая
    /// таблица. Существующие отметки остаются «без мастера» — так они и подписаны.
    /// 🔴 Литерал заморожен в форме версии 9.
    /// </remarks>
    private const string MigrateV8ToV9Sql = """
        ALTER TABLE Precheck ADD COLUMN MasterId   TEXT NOT NULL DEFAULT '';
        ALTER TABLE Precheck ADD COLUMN MasterName TEXT NOT NULL DEFAULT '';

        CREATE TABLE IF NOT EXISTS Master (
            Id         TEXT    PRIMARY KEY,
            Code       TEXT    NOT NULL,
            Name       TEXT    NOT NULL,
            IsActive   INTEGER NOT NULL,
            ChangedUtc TEXT    NOT NULL,
            ChangedBy  TEXT    NOT NULL,
            Signature  TEXT    NOT NULL
        );

        PRAGMA user_version = 9;
        """;

    /// <summary>
    /// v7 → v8: отметки предпроверки по UID платы.
    /// </summary>
    /// <remarks>
    /// Только новая таблица: существующие строки не трогаются.
    /// 🔴 Литерал заморожен в форме версии 8 — см. <see cref="MigrateV1ToV2Sql"/>.
    /// </remarks>
    private const string MigrateV7ToV8Sql = """
        CREATE TABLE IF NOT EXISTS Precheck (
            Id            TEXT    PRIMARY KEY,
            OriginNode    TEXT    NOT NULL,
            OriginSeq     INTEGER NOT NULL,
            BoardUid      TEXT    NOT NULL,
            Source        TEXT    NOT NULL CHECK (Source IN ('esp32','station')),
            DeviceId      TEXT    NOT NULL,
            ReferenceId   TEXT    NOT NULL,
            ReferenceHash TEXT    NOT NULL,
            Firmware      TEXT    NOT NULL,
            BoardType     TEXT    NOT NULL,
            Verdict       TEXT    NOT NULL CHECK (Verdict IN ('pass','fail')),
            Detail        TEXT    NOT NULL,
            CheckedUtc    TEXT    NOT NULL,
            ReceivedUtc   TEXT    NOT NULL,
            Signature     TEXT    NOT NULL,
            UNIQUE (OriginNode, OriginSeq)
        );

        CREATE INDEX IF NOT EXISTS IX_Precheck_Uid ON Precheck(BoardUid, CheckedUtc DESC);

        PRAGMA user_version = 8;
        """;

    private const string PrecheckColumns = """
        Id, OriginNode, OriginSeq, BoardUid, Source, DeviceId, ReferenceId, ReferenceHash,
        Firmware, BoardType, Verdict, Detail, CheckedUtc, ReceivedUtc, Signature,
        MasterId, MasterName, Mode, Gps, Compass
        """;

    /// <summary>Ключ этой станции в сети отметок; создаётся при первом обращении.</summary>
    public async Task<string> GetNodeIdAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            return await EnsureNodeIdAsync(connection, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Принимает отметку, выполненную или полученную этой станцией: станция
    /// становится её источником и присваивает следующий номер.
    /// </summary>
    /// <returns>Запись с назначенными <see cref="PrecheckRecord.OriginNode"/>, номером и временем приёма.</returns>
    public async Task<PrecheckRecord> AddLocalPrecheckAsync(PrecheckRecord record, CancellationToken ct = default) =>
        (await AddPrecheckAsync(record, ct).ConfigureAwait(false)).Record;

    /// <summary>
    /// Принимает отметку, пришедшую с тестера. Отметка с уже известным ключом не
    /// добавляется второй раз: тестер выдаёт её повторно, если подтверждение
    /// прошлой выдачи не дошло.
    /// </summary>
    /// <returns>Запись в реестре и признак того, что она добавлена сейчас.</returns>
    public async Task<(PrecheckRecord Record, bool Added)> AddPrecheckAsync(PrecheckRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var node = await EnsureNodeIdAsync(connection, ct).ConfigureAwait(false);

            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await using (var existing = connection.CreateCommand())
                {
                    existing.Transaction = transaction;
                    existing.CommandText = $"SELECT {PrecheckColumns} FROM Precheck WHERE Id = $id;";
                    AddParameter(existing, "$id", record.Id.ToString("D", CultureInfo.InvariantCulture));
                    await using var reader = await existing.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return (ReadPrecheck(reader), false);
                    }
                }

                var last = await ScalarAsync(
                    connection,
                    transaction,
                    "SELECT COALESCE(MAX(OriginSeq), 0) FROM Precheck WHERE OriginNode = $node;",
                    ct,
                    ("$node", node)).ConfigureAwait(false);

                var seq = Convert.ToInt64(last, CultureInfo.InvariantCulture) + 1;
                var stored = record with
                {
                    OriginNode = node,
                    OriginSeq = seq,
                    // Время приёма округляется до точности хранения: вызывающий
                    // получает ровно то, что прочтёт из реестра любой следующий запрос.
                    ReceivedUtc = ParseUtc(FormatUtc(DateTimeOffset.UtcNow)),
                };

                await InsertPrecheckAsync(connection, transaction, stored, ct).ConfigureAwait(false);
                await CommitAsync(transaction, ct).ConfigureAwait(false);
                return (stored, true);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Последняя отметка борта; <c>null</c> — борт не проверялся.</summary>
    public async Task<PrecheckRecord?> GetLatestPrecheckAsync(string boardUid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(boardUid);
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT {PrecheckColumns}
                FROM Precheck
                WHERE BoardUid = $uid
                ORDER BY CheckedUtc DESC, ReceivedUtc DESC
                LIMIT 1;
                """;
            AddParameter(command, "$uid", boardUid.Trim().ToUpperInvariant());

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadPrecheck(reader) : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Все отметки борта, новые сначала.</summary>
    public async Task<IReadOnlyList<PrecheckRecord>> ListPrechecksAsync(string boardUid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(boardUid);
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT {PrecheckColumns}
                FROM Precheck
                WHERE BoardUid = $uid
                ORDER BY CheckedUtc DESC, ReceivedUtc DESC;
                """;
            AddParameter(command, "$uid", boardUid.Trim().ToUpperInvariant());

            var records = new List<PrecheckRecord>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                records.Add(ReadPrecheck(reader));
            }

            return records;
        }
        finally
        {
            _gate.Release();
        }
    }

    // --- Обмен со станциями -------------------------------------------------

    /// <summary>Включён ли обмен отметками со станциями. По умолчанию выключен.</summary>
    public async Task<bool> GetSyncEnabledAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var values = await ReadSettingsAsync(connection, null, SettingSyncEnabled, ct).ConfigureAwait(false);
            return values.TryGetValue(SettingSyncEnabled, out var text) && text == "1";
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetSyncEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await UpsertSettingAsync(connection, transaction, SettingSyncEnabled, enabled ? "1" : "0",
                    FormatUtc(DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
                await CommitAsync(transaction, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Версионный вектор: старший номер подписанной отметки по каждому источнику.
    /// </summary>
    /// <remarks>
    /// Неподписанные (местные) отметки в вектор не входят: соседям они не
    /// выдаются, и номер, которого сосед никогда не получит, держал бы векторы
    /// станций навсегда разными.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, long>> GetPrecheckVectorAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT OriginNode, MAX(OriginSeq)
                FROM Precheck
                WHERE Signature <> ''
                GROUP BY OriginNode;
                """;

            var vector = new Dictionary<string, long>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                vector[reader.GetString(0)] = reader.GetInt64(1);
            }

            return vector;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Подписанные отметки источника с номером больше заданного, по возрастанию номера.</summary>
    public async Task<IReadOnlyList<PrecheckRecord>> ListPrechecksAfterAsync(
        string originNode,
        long afterSeq,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originNode);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT {PrecheckColumns}
                FROM Precheck
                WHERE OriginNode = $node AND OriginSeq > $after AND Signature <> ''
                ORDER BY OriginSeq
                LIMIT $limit;
                """;
            AddParameter(command, "$node", originNode);
            AddParameter(command, "$after", afterSeq);
            AddParameter(command, "$limit", limit);

            var records = new List<PrecheckRecord>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                records.Add(ReadPrecheck(reader));
            }

            return records;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Принимает отметку от соседней станции, сохраняя её источник и номер.
    /// Подпись проверяет вызывающий.
    /// </summary>
    /// <returns><c>true</c> — добавлена; <c>false</c> — уже была (или место её номера занято).</returns>
    public async Task<bool> AddReplicatedPrecheckAsync(PrecheckRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.OriginNode);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(record.OriginSeq);
        ThrowIfDisposed();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                // Записи неизменяемы, поэтому совпадение ключа или пары
                // (источник, номер) значит «уже есть»: перезаписывать нечего.
                var known = await ScalarAsync(
                    connection,
                    transaction,
                    "SELECT COUNT(*) FROM Precheck WHERE Id = $id OR (OriginNode = $node AND OriginSeq = $seq);",
                    ct,
                    ("$id", record.Id.ToString("D", CultureInfo.InvariantCulture)),
                    ("$node", record.OriginNode),
                    ("$seq", record.OriginSeq)).ConfigureAwait(false);
                if (Convert.ToInt64(known, CultureInfo.InvariantCulture) > 0)
                {
                    return false;
                }

                await InsertPrecheckAsync(
                    connection,
                    transaction,
                    record with { ReceivedUtc = ParseUtc(FormatUtc(DateTimeOffset.UtcNow)) },
                    ct).ConfigureAwait(false);
                await CommitAsync(transaction, ct).ConfigureAwait(false);
                return true;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<string> EnsureNodeIdAsync(SqliteConnection connection, CancellationToken ct)
    {
        var values = await ReadSettingsAsync(connection, null, SettingNodeId, ct).ConfigureAwait(false);
        if (values.TryGetValue(SettingNodeId, out var existing) && existing.Length > 0)
        {
            return existing;
        }

        var created = Guid.NewGuid().ToString("D", CultureInfo.InvariantCulture);
        var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            await UpsertSettingAsync(connection, transaction, SettingNodeId, created,
                FormatUtc(DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
            await CommitAsync(transaction, ct).ConfigureAwait(false);
        }

        return created;
    }

    private static Task<int> InsertPrecheckAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        PrecheckRecord record,
        CancellationToken ct) => ExecuteAsync(
        connection,
        transaction,
        $"""
        INSERT INTO Precheck ({PrecheckColumns})
        VALUES ($id, $node, $seq, $uid, $source, $device, $refId, $refHash,
                $firmware, $boardType, $verdict, $detail, $checked, $received, $signature,
                $masterId, $masterName, $mode, $gps, $compass);
        """,
        ct,
        ("$id", record.Id.ToString("D", CultureInfo.InvariantCulture)),
        ("$node", record.OriginNode),
        ("$seq", record.OriginSeq),
        ("$uid", record.BoardUid.Trim().ToUpperInvariant()),
        ("$source", record.Source),
        ("$device", record.DeviceId),
        ("$refId", record.ReferenceId),
        ("$refHash", record.ReferenceHash),
        ("$firmware", record.Firmware),
        ("$boardType", record.BoardType),
        ("$verdict", record.Verdict),
        ("$detail", record.Detail),
        ("$checked", FormatUtc(record.CheckedUtc)),
        ("$received", FormatUtc(record.ReceivedUtc)),
        ("$signature", record.Signature),
        ("$masterId", record.MasterId),
        ("$masterName", record.MasterName),
        ("$mode", record.Mode),
        ("$gps", FlagToDb(record.Gps)),
        ("$compass", FlagToDb(record.Compass)));

    private static object FlagToDb(bool? value) => value is null ? DBNull.Value : value.Value ? 1 : 0;

    private static bool? FlagFromDb(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal) != 0;

    private static PrecheckRecord ReadPrecheck(SqliteDataReader reader) =>
        new(
            Guid.Parse(reader.GetString(0)),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetString(9),
            reader.GetString(10),
            reader.GetString(11),
            ParseUtc(reader.GetString(12)),
            reader.GetString(14))
        {
            OriginNode = reader.GetString(1),
            OriginSeq = reader.GetInt64(2),
            ReceivedUtc = ParseUtc(reader.GetString(13)),
            MasterId = reader.GetString(15),
            MasterName = reader.GetString(16),
            Mode = reader.GetString(17),
            Gps = FlagFromDb(reader, 18),
            Compass = FlagFromDb(reader, 19),
        };
}
