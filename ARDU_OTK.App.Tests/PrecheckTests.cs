using System.Buffers.Binary;
using ARDU_OTK.Services.Fc;
using ARDU_OTK.Services.Fc.Mavlink;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Precheck;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.App.Tests;

/// <summary>Предпроверка борта: UID платы, вердикт сверки и хранение отметок.</summary>
public sealed class PrecheckTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "otk-precheck-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<SqliteCalibrationStore> _stores = [];

    public PrecheckTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.Dispose();
        }

        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Временный каталог.
        }
    }

    // --- UID из AUTOPILOT_VERSION ------------------------------------------

    private static byte[] AutopilotVersionPayload(ulong uid, byte[]? uid2)
    {
        // capabilities, uid, 4×u32 версий, vendor, product, 3×8 custom, uid2[18].
        var payload = new byte[8 + 8 + 16 + 4 + 24 + 18];
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(8), uid);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16), 0x04050700);
        uid2?.CopyTo(payload.AsSpan(60));
        return payload;
    }

    [Fact]
    public void Uid2_is_read_without_trailing_zeros()
    {
        var uid2 = Convert.FromHexString("3A0029000E51333437363834");
        var message = AutopilotVersionMessage.Decode(AutopilotVersionPayload(0x1122, uid2));

        Assert.Equal("3A0029000E51333437363834", message.BoardUid);
        Assert.Equal(4, message.Major);
    }

    [Fact]
    public void Uid64_is_used_when_uid2_is_empty()
    {
        var message = AutopilotVersionMessage.Decode(AutopilotVersionPayload(0x00AB_CDEF_0123_4567, null));

        Assert.Equal("00ABCDEF01234567", message.BoardUid);
    }

    [Fact]
    public void Truncated_frame_of_old_board_has_no_uid()
    {
        // MAVLink2 срезает хвостовые нули: от кадра без uid остаются только версии.
        var full = AutopilotVersionPayload(0, null);
        var message = AutopilotVersionMessage.Decode(full.AsSpan(0, 20));

        Assert.Equal(string.Empty, message.BoardUid);
    }

    // --- Вердикт -----------------------------------------------------------

    private static CalibrationReference Reference(string firmware = "ArduCopter V4.5.7 (abcdef12)") => new(
        7, "Борт-А", "", "a.param", "MissionPlanner", "COMPASS_USE,1", "hash-a", 1,
        5, 5, true, "", firmware, "test", DateTimeOffset.UtcNow, null, 0);

    private static ParameterTransferPlan Plan(params ParameterDifference[] differences) =>
        new(10, 10 - differences.Length, differences, 0);

    [Fact]
    public void Clean_board_with_same_firmware_passes()
    {
        var record = StationPrecheck.Evaluate(
            Plan(), Reference(), "ArduCopter V4.5.7 (abcdef12)", "3a00", "node-1", DateTimeOffset.UtcNow);

        Assert.True(record.IsPass);
        Assert.Equal("3A00", record.BoardUid);
        Assert.Equal("local:7", record.ReferenceId);
        Assert.Equal("hash-a", record.ReferenceHash);
        Assert.Empty(StationPrecheck.ReadDetail(record));
    }

    [Fact]
    public void Firmware_mismatch_fails_even_with_clean_parameters()
    {
        var record = StationPrecheck.Evaluate(
            Plan(), Reference(), "ArduCopter V4.6.0 (00000000)", "3A00", "node-1", DateTimeOffset.UtcNow);

        Assert.False(record.IsPass);
        var m = Assert.Single(StationPrecheck.ReadDetail(record));
        Assert.Equal("firmware", m.Kind);
        Assert.Equal("ArduCopter V4.6.0 (00000000)", m.Actual);
    }

    [Fact]
    public void Missing_firmware_report_fails_when_reference_knows_firmware()
    {
        var record = StationPrecheck.Evaluate(Plan(), Reference(), null, "3A00", "node-1", DateTimeOffset.UtcNow);

        Assert.False(record.IsPass);
        Assert.Null(Assert.Single(StationPrecheck.ReadDetail(record)).Actual);
    }

    [Fact]
    public void Reference_without_firmware_checks_parameters_only()
    {
        var record = StationPrecheck.Evaluate(Plan(), Reference(firmware: ""), null, "3A00", "node-1", DateTimeOffset.UtcNow);

        Assert.True(record.IsPass);
    }

    [Fact]
    public void Parameter_differences_fail_and_are_listed()
    {
        var record = StationPrecheck.Evaluate(
            Plan(
                new ParameterDifference("RC1_MIN", ParameterDiffKind.Differs, 1000, 1100, MavParamType.Int16, true, true, ""),
                new ParameterDifference("SERVO9_FUNCTION", ParameterDiffKind.MissingOnBoard, 33, null, MavParamType.Int16, false, false, "")),
            Reference(firmware: ""),
            null,
            "3A00",
            "node-1",
            DateTimeOffset.UtcNow);

        Assert.False(record.IsPass);
        var detail = StationPrecheck.ReadDetail(record);
        Assert.Equal(["RC1_MIN", "SERVO9_FUNCTION"], detail.Select(d => d.Name));
        Assert.Equal(["differs", "missing"], detail.Select(d => d.Kind));
        Assert.Equal("1100", detail[0].Actual);
        Assert.Null(detail[1].Actual);
    }

    // --- Хранилище ---------------------------------------------------------

    private async Task<SqliteCalibrationStore> StoreAsync(string name)
    {
        var store = new SqliteCalibrationStore(
            AppPaths.ForInstallState(isInstalled: false, Path.Combine(_root, name)), "test");
        await store.InitializeAsync();
        _stores.Add(store);
        return store;
    }

    private static PrecheckRecord Record(string uid, string verdict, DateTimeOffset checkedUtc) => new(
        Guid.NewGuid(), uid, PrecheckSources.Station, "node", "local:1", "hash", "", "", verdict, "[]", checkedUtc, "");

    [Fact]
    public async Task Local_prechecks_get_increasing_sequence_of_this_node()
    {
        var store = await StoreAsync("stand");
        var node = await store.GetNodeIdAsync();

        var first = await store.AddLocalPrecheckAsync(Record("3A00", PrecheckVerdicts.Fail, DateTimeOffset.UtcNow.AddMinutes(-5)));
        var second = await store.AddLocalPrecheckAsync(Record("3A00", PrecheckVerdicts.Pass, DateTimeOffset.UtcNow));

        Assert.Equal(node, first.OriginNode);
        Assert.Equal(node, await store.GetNodeIdAsync());
        Assert.Equal(1, first.OriginSeq);
        Assert.Equal(2, second.OriginSeq);
    }

    [Fact]
    public async Task Latest_precheck_is_by_check_time_and_uid_case_insensitive()
    {
        var store = await StoreAsync("stand");
        var now = DateTimeOffset.UtcNow;

        await store.AddLocalPrecheckAsync(Record("3A00", PrecheckVerdicts.Pass, now));
        await store.AddLocalPrecheckAsync(Record("3a00", PrecheckVerdicts.Fail, now.AddHours(-1)));
        await store.AddLocalPrecheckAsync(Record("FFFF", PrecheckVerdicts.Fail, now.AddHours(1)));

        var latest = await store.GetLatestPrecheckAsync("3a00");
        Assert.NotNull(latest);
        Assert.Equal(PrecheckVerdicts.Pass, latest.Verdict);
        Assert.Equal(2, (await store.ListPrechecksAsync("3A00")).Count);
        Assert.Null(await store.GetLatestPrecheckAsync("0000"));
    }

    [Fact]
    public async Task Record_round_trips_through_store_unchanged()
    {
        var store = await StoreAsync("stand");
        var record = new PrecheckRecord(
            Guid.NewGuid(), "3A00", PrecheckSources.Esp32, "AA:BB", "net-ref", "h", "fw", "board",
            PrecheckVerdicts.Fail, "[{\"name\":\"X\"}]",
            new DateTimeOffset(2026, 12, 14, 10, 0, 0, 250, TimeSpan.Zero), "sig");

        var stored = await store.AddLocalPrecheckAsync(record);
        var read = await store.GetLatestPrecheckAsync("3A00");

        Assert.Equal(stored, read);
    }

    [Fact]
    public async Task Schema_v7_database_migrates_to_prechecks()
    {
        var store = await StoreAsync("old");
        var path = store.DatabaseFilePath;
        store.Dispose();
        _stores.Remove(store);
        SqliteConnection.ClearAllPools();

        // Приводим базу к виду версии 7: таблицы отметок ещё нет, UID в прогоне (v10) тоже.
        await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE Precheck; DROP TABLE ServiceBoard; ALTER TABLE Run DROP COLUMN BoardUid; "
                + "ALTER TABLE Reference DROP COLUMN EscFirmware; ALTER TABLE Reference DROP COLUMN EscFields; PRAGMA user_version = 7;";
            await command.ExecuteNonQueryAsync();
        }

        var migrated = await StoreAsync("old");
        await migrated.AddLocalPrecheckAsync(Record("3A00", PrecheckVerdicts.Pass, DateTimeOffset.UtcNow));

        Assert.NotNull(await migrated.GetLatestPrecheckAsync("3A00"));
    }
}
