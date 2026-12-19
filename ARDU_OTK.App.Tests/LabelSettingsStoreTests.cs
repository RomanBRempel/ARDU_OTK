using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Labels;

namespace ARDU_OTK.App.Tests;

/// <summary>Настройки печати этикеток в базе станции.</summary>
public sealed class LabelSettingsStoreTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "otk-labels-" + Guid.NewGuid().ToString("N"));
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
    public async Task Fresh_station_has_no_label_printing()
    {
        var settings = await _store.GetLabelSettingsAsync();

        Assert.False(settings.HasPortal);
        Assert.False(settings.HasPrinter);
        Assert.Equal(LabelPrinterProtocol.Ipp, settings.PrinterProtocol);
        Assert.Equal(631, settings.PrinterPort);
    }

    [Fact]
    public async Task Printer_binding_and_token_survive_reload()
    {
        await _store.SaveLabelSettingsAsync(new LabelSettings(
            "https://rd.example.org", "rdagt_secret", "192.168.1.50", 9100, LabelPrinterProtocol.Raw));

        var settings = await _store.GetLabelSettingsAsync();

        Assert.Equal("https://rd.example.org", settings.PortalUrl);
        Assert.Equal("rdagt_secret", settings.PortalToken);
        Assert.Equal("192.168.1.50", settings.PrinterHost);
        Assert.Equal(9100, settings.PrinterPort);
        Assert.Equal(LabelPrinterProtocol.Raw, settings.PrinterProtocol);
    }
}
