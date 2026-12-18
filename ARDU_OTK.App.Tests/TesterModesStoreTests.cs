using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Erp;
using ARDU_OTK.Shared.Network;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.App.Tests;

/// <summary>Режим тестера в базе станции и отметки регуляторов (схема v12).</summary>
public sealed class TesterModesStoreTests : IAsyncLifetime
{
    private static readonly Guid Master = Guid.Parse("6f1c1e2a-0000-5000-8000-0000000000aa");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "otk-modes-" + Guid.NewGuid().ToString("N"));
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

    private PrecheckRecord Record(string uid, string mode = PrecheckModes.Params) => PrecheckSignature.Sign(
        new PrecheckRecord(
            Guid.NewGuid(), uid, PrecheckSources.Esp32, "F4:12:FA:00:11:22", string.Empty, string.Empty,
            "AM32 2.18", string.Empty, PrecheckVerdicts.Pass, "[]",
            new DateTimeOffset(2026, 12, 18, 9, 0, 0, 123, TimeSpan.Zero), string.Empty)
        { Mode = mode },
        _key);

    [Fact]
    public async Task Erp_choice_is_stored_once_and_local_choice_wins_over_erp_clock_ahead()
    {
        var future = DateTimeOffset.UtcNow.AddDays(1);
        ErpTesterMode[] erp = [new(Master.ToString("D"), TesterModes.Gps, future)];

        Assert.Equal(1, await _store.MergeErpTesterModesAsync(erp));
        Assert.Equal(0, await _store.MergeErpTesterModesAsync(erp));
        var fromErp = (await _store.ListTesterModesAsync())[Master];
        Assert.Equal(TesterModes.Gps, fromErp.Mode);
        Assert.Equal(TesterModeSources.Erp, fromErp.Source);

        // Часы ERP впереди, а выбор на станции сделан позже: он и действует.
        var local = await _store.SaveLocalTesterModeAsync(Master, TesterModes.Fc);
        Assert.True(local.SetAtUtc > fromErp.SetAtUtc);
        Assert.Equal(local, (await _store.ListTesterModesAsync())[Master]);
        Assert.Equal(0, await _store.MergeErpTesterModesAsync(erp));
    }

    [Fact]
    public async Task Rejects_mode_without_master_or_unknown()
    {
        await Assert.ThrowsAsync<CalibrationStoreException>(() => _store.SaveLocalTesterModeAsync(Guid.Empty, TesterModes.Gps));
        await Assert.ThrowsAsync<CalibrationStoreException>(() => _store.SaveLocalTesterModeAsync(Master, "turbo"));
    }

    [Fact]
    public async Task Esc_record_is_stored_and_exported_as_is()
    {
        var record = Record("ESC-0034ABCD", PrecheckModes.Esc);
        Assert.True(PrecheckSync.IsAcceptable(record, _key));
        await _store.AddLocalPrecheckAsync(record);

        var (prechecks, _) = await _store.ListPrechecksForErpAsync(500);
        var sent = Assert.Single(prechecks);
        Assert.Equal("esc", sent.Mode);
        Assert.Equal("ESC-0034ABCD", sent.BoardUid);
        Assert.Null(sent.Gps);
    }

    [Fact]
    public async Task Migration_from_v11_keeps_rowids_under_erp_cursor()
    {
        await _store.AddLocalPrecheckAsync(Record("AA01"));
        await _store.AddLocalPrecheckAsync(Record("AA02"));
        var dbPath = _store.DatabaseFilePath;
        _store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        // Форма v11: Precheck без 'esc' в ограничении, без TesterMode (v12) и раздела регулятора (v13).
        // rowid с пропусками: миграция, перенумеровавшая строки, сдвинула бы их под курсор ERP.
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE Precheck_v11 (
                    Id TEXT PRIMARY KEY, OriginNode TEXT NOT NULL, OriginSeq INTEGER NOT NULL,
                    BoardUid TEXT NOT NULL, Source TEXT NOT NULL CHECK (Source IN ('esp32','station')),
                    DeviceId TEXT NOT NULL, ReferenceId TEXT NOT NULL, ReferenceHash TEXT NOT NULL,
                    Firmware TEXT NOT NULL, BoardType TEXT NOT NULL,
                    Verdict TEXT NOT NULL CHECK (Verdict IN ('pass','fail')), Detail TEXT NOT NULL,
                    CheckedUtc TEXT NOT NULL, ReceivedUtc TEXT NOT NULL, Signature TEXT NOT NULL,
                    MasterId TEXT NOT NULL DEFAULT '', MasterName TEXT NOT NULL DEFAULT '',
                    Mode TEXT NOT NULL DEFAULT 'params' CHECK (Mode IN ('params','service')),
                    Gps INTEGER, Compass INTEGER, UNIQUE (OriginNode, OriginSeq));
                INSERT INTO Precheck_v11 (rowid, Id, OriginNode, OriginSeq, BoardUid, Source, DeviceId, ReferenceId,
                    ReferenceHash, Firmware, BoardType, Verdict, Detail, CheckedUtc, ReceivedUtc, Signature,
                    MasterId, MasterName, Mode, Gps, Compass)
                SELECT rowid * 10, Id, OriginNode, OriginSeq, BoardUid, Source, DeviceId, ReferenceId,
                    ReferenceHash, Firmware, BoardType, Verdict, Detail, CheckedUtc, ReceivedUtc, Signature,
                    MasterId, MasterName, Mode, Gps, Compass FROM Precheck;
                DROP TABLE Precheck;
                ALTER TABLE Precheck_v11 RENAME TO Precheck;
                DROP TABLE TesterMode;
                ALTER TABLE Reference DROP COLUMN EscFirmware;
                ALTER TABLE Reference DROP COLUMN EscFields;
                PRAGMA user_version = 11;
                """;
            await command.ExecuteNonQueryAsync();
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _store = new SqliteCalibrationStore(AppPaths.ForInstallState(isInstalled: false, _root), "test");
        await _store.InitializeAsync();
        await _store.SetErpPrecheckCursorAsync(10);

        var (pending, last) = await _store.ListPrechecksForErpAsync(500);
        Assert.Equal("AA02", Assert.Single(pending).BoardUid);
        Assert.Equal(20, last);
        Assert.True(PrecheckSync.IsAcceptable((await _store.GetLatestPrecheckAsync("AA01"))!, _key));

        // После миграции принимаются отметки регуляторов и хранится режим мастера.
        await _store.AddLocalPrecheckAsync(Record("ESC-0034ABCD", PrecheckModes.Esc));
        await _store.SaveLocalTesterModeAsync(Master, TesterModes.Esc);
        Assert.Equal(TesterModes.Esc, (await _store.ListTesterModesAsync())[Master].Mode);
    }
}
