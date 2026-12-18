using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Network;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.App.Tests;

/// <summary>Сервисная проверка в базе станции: справочник сервисных бортов и вид отметки.</summary>
public sealed class ServiceBoardsStoreTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "otk-service-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _key = PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!;
    private SqliteCalibrationStore _store = null!;

    public async Task InitializeAsync()
    {
        _store = new SqliteCalibrationStore(AppPaths.ForInstallState(isInstalled: false, _root), "test");
        await _store.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        _store.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Временный каталог.
        }

        return Task.CompletedTask;
    }

    private PrecheckRecord Service(string uid, bool gps, bool compass) => PrecheckSignature.Sign(
        new PrecheckRecord(
            Guid.NewGuid(), uid, PrecheckSources.Esp32, "F4:12:FA:00:11:22", string.Empty, string.Empty,
            "ArduCopter V4.5.7", "0x32", gps && compass ? PrecheckVerdicts.Pass : PrecheckVerdicts.Fail, "[]",
            new DateTimeOffset(2026, 12, 17, 9, 0, 0, 123, TimeSpan.Zero), string.Empty)
        {
            Mode = PrecheckModes.Service,
            Gps = gps,
            Compass = compass,
        },
        _key);

    [Fact]
    public async Task Board_goes_into_service_and_out_by_edition()
    {
        var added = await _store.SaveServiceBoardAsync(" 3a00ff ", " замена GPS ", true, _key);
        Assert.Equal("3A00FF", added.BoardUid);
        Assert.Equal("замена GPS", added.Note);
        Assert.True(added.IsAcceptable(_key));
        Assert.Equal(["3A00FF"], ServiceBoardRecord.ActiveUids(await _store.ListServiceBoardsAsync()));

        var removed = await _store.SaveServiceBoardAsync("3A00FF", added.Note, false, _key);
        Assert.True(removed.IsNewerThan(added));
        Assert.Empty(ServiceBoardRecord.ActiveUids(await _store.ListServiceBoardsAsync()));
        Assert.False(Assert.Single(await _store.ListServiceBoardsAsync()).IsActive);
    }

    [Fact]
    public async Task Bad_uid_is_refused()
    {
        await Assert.ThrowsAsync<CalibrationStoreException>(() => _store.SaveServiceBoardAsync("not-hex", "", true, _key));
    }

    [Fact]
    public async Task Merge_takes_newer_signed_editions_only()
    {
        var mine = await _store.SaveServiceBoardAsync("AB", "", true, _key);
        var stale = (mine with { IsActive = false, ChangedUtc = mine.ChangedUtc.AddMinutes(-1), ChangedBy = "peer" }).Sign(_key);
        var foreign = (mine with { IsActive = false, ChangedUtc = mine.ChangedUtc.AddMinutes(1), ChangedBy = "peer" })
            .Sign(PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!);
        var newer = (mine with { IsActive = false, ChangedUtc = mine.ChangedUtc.AddMinutes(1), ChangedBy = "peer" }).Sign(_key);
        var other = new ServiceBoardRecord("CD", "", true, mine.ChangedUtc, "peer", string.Empty).Sign(_key);

        Assert.Equal(0, await _store.MergeServiceBoardsAsync([stale, foreign], _key));
        Assert.Equal(2, await _store.MergeServiceBoardsAsync([newer, other], _key));
        Assert.Equal(["CD"], ServiceBoardRecord.ActiveUids(await _store.ListServiceBoardsAsync()));
    }

    [Fact]
    public async Task Service_precheck_is_stored_and_exported_with_mode()
    {
        var record = Service("AB01", gps: true, compass: false);
        await _store.AddPrecheckAsync(record);

        var back = (await _store.GetLatestPrecheckAsync("AB01"))!;
        Assert.Equal(PrecheckModes.Service, back.Mode);
        Assert.True(back.Gps);
        Assert.False(back.Compass);
        Assert.True(PrecheckSync.IsAcceptable(back, _key));

        var (items, _) = await _store.ListPrechecksForErpAsync(10);
        var erp = Assert.Single(items);
        Assert.Equal("service", erp.Mode);
        Assert.True(erp.Gps);
        Assert.False(erp.Compass);
        Assert.Null(erp.ReferenceId);
    }

    [Fact]
    public async Task Migration_from_v10_keeps_prechecks_as_params()
    {
        var old = PrecheckSignature.Sign(
            new PrecheckRecord(
                Guid.NewGuid(), "AA02", PrecheckSources.Esp32, "F4:12:FA:00:11:22", "local:3", "hash", "ArduCopter V4.5.7",
                "0x32", PrecheckVerdicts.Pass, "[]", new DateTimeOffset(2026, 12, 14, 9, 0, 0, 123, TimeSpan.Zero), string.Empty),
            _key);
        await _store.AddLocalPrecheckAsync(old);
        var dbPath = _store.DatabaseFilePath;
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        // Форма v10: без вида проверки в отметке и без справочника сервисных бортов.
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE Precheck DROP COLUMN Mode;
                ALTER TABLE Precheck DROP COLUMN Gps;
                ALTER TABLE Precheck DROP COLUMN Compass;
                DROP TABLE ServiceBoard;
                ALTER TABLE Reference DROP COLUMN EscFirmware;
                ALTER TABLE Reference DROP COLUMN EscFields;
                PRAGMA user_version = 10;
                """;
            await command.ExecuteNonQueryAsync();
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _store = new SqliteCalibrationStore(AppPaths.ForInstallState(isInstalled: false, _root), "test");
        await _store.InitializeAsync();

        var back = (await _store.GetLatestPrecheckAsync("AA02"))!;
        Assert.Equal(PrecheckModes.Params, back.Mode);
        Assert.Null(back.Gps);
        Assert.True(PrecheckSync.IsAcceptable(back, _key));
        Assert.Empty(await _store.ListServiceBoardsAsync());
        await _store.SaveServiceBoardAsync("AA02", "", true, _key);
        Assert.Single(await _store.ListServiceBoardsAsync());
    }
}
