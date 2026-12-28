using ARDU_OTK.Services.Store;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.App.Tests;

/// <summary>Настройки снятых функций не остаются в базе станции.</summary>
public sealed class RetiredSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "otk-retired-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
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

    [Fact]
    public async Task Label_portal_settings_are_erased_and_others_kept()
    {
        string dbPath;
        using (var store = new SqliteCalibrationStore(AppPaths.ForInstallState(isInstalled: false, _root), "test"))
        {
            await store.InitializeAsync();
            dbPath = store.DatabaseFilePath;
        }

        // База станции после выпуска 0.29.0 с настроенной печатью через портал.
        await ExecuteAsync(dbPath, """
            INSERT INTO Setting (Name, SettingValue, UpdatedUtc) VALUES
                ('label.portalUrl',       'https://portal.example.org', '2026-12-19T00:00:00Z'),
                ('label.portalToken',     'dpapi:AAAA',                 '2026-12-19T00:00:00Z'),
                ('label.printerHost',     '192.168.1.50',               '2026-12-19T00:00:00Z'),
                ('erp.url',               'https://erp.example.org',    '2026-12-19T00:00:00Z'),
                ('workstation.operator',  'ivanov',                     '2026-12-19T00:00:00Z');
            """);

        using (var store = new SqliteCalibrationStore(AppPaths.ForInstallState(isInstalled: false, _root), "test"))
        {
            await store.InitializeAsync();
        }

        Assert.Equal(0L, await ExecuteAsync(dbPath, "SELECT COUNT(*) FROM Setting WHERE Name LIKE 'label.%';"));
        Assert.Equal(2L, await ExecuteAsync(dbPath,
            "SELECT COUNT(*) FROM Setting WHERE Name IN ('erp.url', 'workstation.operator');"));
    }

    private static async Task<object?> ExecuteAsync(string dbPath, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }
}
