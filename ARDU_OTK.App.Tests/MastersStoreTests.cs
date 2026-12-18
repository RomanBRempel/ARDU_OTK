using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Network;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.App.Tests;

/// <summary>Справочник мастеров в базе станции и мастер в хранимой отметке.</summary>
public sealed class MastersStoreTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "otk-masters-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public async Task Saved_master_is_signed_and_listed()
    {
        var saved = await _store.SaveMasterAsync(Guid.Empty, " 1024 ", " Иванов И. И. ", true, _key);

        Assert.NotEqual(Guid.Empty, saved.Id);
        Assert.Equal("Иванов И. И.", saved.Name);
        Assert.True(saved.IsAcceptable(_key));
        var listed = Assert.Single(await _store.ListMastersAsync());
        Assert.Equal(saved, listed);
        Assert.True(listed.IsAcceptable(_key));
    }

    [Fact]
    public async Task Edit_replaces_and_stale_or_foreign_editions_are_ignored()
    {
        var first = await _store.SaveMasterAsync(Guid.Empty, "", "Иванов", true, _key);
        var stale = first with { Name = "Старое", ChangedUtc = first.ChangedUtc.AddMinutes(-5) };
        var foreign = (first with { Name = "Чужое", ChangedUtc = first.ChangedUtc.AddMinutes(5) })
            .Sign(PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!);
        var newer = (first with { Name = "Иванов-Петров", ChangedUtc = first.ChangedUtc.AddMinutes(5), ChangedBy = "peer" }).Sign(_key);

        Assert.Equal(0, await _store.MergeMastersAsync([stale.Sign(_key), foreign], _key));
        Assert.Equal("Иванов", Assert.Single(await _store.ListMastersAsync()).Name);

        Assert.Equal(1, await _store.MergeMastersAsync([newer], _key));
        Assert.Equal("Иванов-Петров", Assert.Single(await _store.ListMastersAsync()).Name);
    }

    [Fact]
    public async Task Migration_from_v8_keeps_prechecks_without_master()
    {
        var old = PrecheckSignature.Sign(
            new PrecheckRecord(
                Guid.NewGuid(), "AA02", PrecheckSources.Esp32, "F4:12:FA:00:11:22", "local:3", "hash", "ArduCopter V4.5.7",
                "0x32", PrecheckVerdicts.Fail, "[]", new DateTimeOffset(2026, 12, 14, 9, 0, 0, 123, TimeSpan.Zero), string.Empty),
            _key);
        await _store.AddLocalPrecheckAsync(old);
        var dbPath = _store.DatabaseFilePath;
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        // Форма v8: без столбцов мастера, без справочника (v9), без UID в прогоне (v10) и без сервисной проверки (v11).
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE Precheck DROP COLUMN MasterId;
                ALTER TABLE Precheck DROP COLUMN MasterName;
                ALTER TABLE Precheck DROP COLUMN Mode;
                ALTER TABLE Precheck DROP COLUMN Gps;
                ALTER TABLE Precheck DROP COLUMN Compass;
                DROP TABLE ServiceBoard;
                DROP TABLE Master;
                ALTER TABLE Run DROP COLUMN BoardUid;
                ALTER TABLE Reference DROP COLUMN EscFirmware;
                ALTER TABLE Reference DROP COLUMN EscFields;
                PRAGMA user_version = 8;
                """;
            await command.ExecuteNonQueryAsync();
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _store = new SqliteCalibrationStore(AppPaths.ForInstallState(isInstalled: false, _root), "test");
        await _store.InitializeAsync();

        var back = (await _store.GetLatestPrecheckAsync("AA02"))!;
        Assert.Equal(string.Empty, back.MasterId);
        Assert.True(PrecheckSync.IsAcceptable(back, _key));
        Assert.Empty(await _store.ListMastersAsync());
        await _store.SaveMasterAsync(Guid.Empty, "", "Иванов", true, _key);
        Assert.Single(await _store.ListMastersAsync());
    }

    [Fact]
    public async Task Local_edit_wins_over_edition_from_station_with_clock_ahead()
    {
        var first = await _store.SaveMasterAsync(Guid.Empty, "", "Иванов", true, _key);
        // Соседняя станция с часами на сутки вперёд.
        var future = (first with { Name = "Из будущего", ChangedUtc = first.ChangedUtc.AddDays(1), ChangedBy = "peer" }).Sign(_key);
        Assert.Equal(1, await _store.MergeMastersAsync([future], _key));

        var edited = await _store.SaveMasterAsync(first.Id, "7", "Иванов-Петров", false, _key);

        Assert.True(edited.ChangedUtc > future.ChangedUtc);
        Assert.True(edited.IsNewerThan(future));
        Assert.True(edited.IsAcceptable(_key));
        var listed = Assert.Single(await _store.ListMastersAsync());
        Assert.Equal(edited, listed);
        Assert.Equal("Иванов-Петров", listed.Name);
    }

    [Fact]
    public async Task Rejects_empty_name()
    {
        await Assert.ThrowsAsync<CalibrationStoreException>(() => _store.SaveMasterAsync(Guid.Empty, "1", "  ", true, _key));
    }

    [Fact]
    public async Task Precheck_keeps_master()
    {
        var record = PrecheckSignature.Sign(
            new PrecheckRecord(
                Guid.NewGuid(), "AA01", PrecheckSources.Esp32, "F4:12:FA:00:11:22", "local:3", "hash", "ArduCopter V4.5.7",
                "0x32", PrecheckVerdicts.Pass, "[]", new DateTimeOffset(2026, 12, 15, 9, 0, 0, 123, TimeSpan.Zero), string.Empty)
            {
                MasterId = Guid.NewGuid().ToString("D"),
                MasterName = "Иванов",
            },
            _key);

        await _store.AddLocalPrecheckAsync(record);
        var back = (await _store.GetLatestPrecheckAsync("AA01"))!;

        Assert.Equal(record.MasterId, back.MasterId);
        Assert.Equal("Иванов", back.MasterName);
        Assert.True(PrecheckSync.IsAcceptable(back, _key));
    }
}
