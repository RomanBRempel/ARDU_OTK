using System.Net;
using System.Text;
using ARDU_OTK.Services.Erp;
using ARDU_OTK.Services.Store;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.App.Tests;

/// <summary>Кнопка «Печать этикетки»: станция просит этикетку у Strigon ERP.</summary>
public sealed class ErpLabelServiceTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "otk-label-" + Guid.NewGuid().ToString("N"));
    private readonly HttpListener _erp = new();
    private readonly List<string> _requests = [];
    private readonly Queue<(int Status, string Body)> _answers = new();
    private SqliteCalibrationStore _store = null!;
    private string _url = null!;

    public async Task InitializeAsync()
    {
        _store = new SqliteCalibrationStore(AppPaths.ForInstallState(isInstalled: false, _root), "test");
        await _store.InitializeAsync();

        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        }

        _erp.Prefixes.Add(_url);
        _erp.Start();
        _ = Task.Run(ServeAsync);
    }

    public Task DisposeAsync()
    {
        _erp.Close();
        _store.Dispose();
        SqliteConnection.ClearAllPools();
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

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                var context = await _erp.GetContextAsync();
                using var reader = new StreamReader(context.Request.InputStream);
                _requests.Add($"{context.Request.HttpMethod} {context.Request.Url!.AbsolutePath} {await reader.ReadToEndAsync()}");
                var (status, body) = _answers.Dequeue();
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
                context.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
            // Тест закончился.
        }
    }

    private ErpLabelService Service() => new(_store, new ErpExportService(_store));

    private Task ConfigureAsync() => _store.SaveErpSettingsAsync(new ErpSettings(true, _url, "station-token"));

    [Fact]
    public async Task Without_erp_the_operator_is_told_where_to_set_it_up()
    {
        var outcome = await Service().PrintAsync(new LabelRun(42, "UAV-7"));

        Assert.False(outcome.Accepted);
        Assert.Contains("Выгрузка в ERP", outcome.Message);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task Run_not_yet_in_erp_is_asked_again_and_printed_once()
    {
        await ConfigureAsync();
        _answers.Enqueue((409, """{"detail":"Прогон ещё не дошёл до ERP."}"""));
        _answers.Enqueue((200, """{"job_id":15,"serial_number":"UAV-7","printer_online":true}"""));

        var outcome = await Service().PrintAsync(new LabelRun(42, "UAV-7"));

        Assert.True(outcome.Accepted, outcome.Message);
        Assert.Contains("отправлена на принтер", outcome.Message);
        Assert.Equal(2, _requests.Count);
        Assert.All(_requests, r => Assert.Equal("""POST /api/otk/labels/station {"station_run_id":42}""", r));
    }

    [Fact]
    public async Task Offline_printer_is_named()
    {
        await ConfigureAsync();
        _answers.Enqueue((200, """{"job_id":15,"serial_number":"UAV-7","printer_online":false}"""));

        var outcome = await Service().PrintAsync(new LabelRun(42, "UAV-7"));

        Assert.True(outcome.Accepted, outcome.Message);
        Assert.Contains("не на связи", outcome.Message);
    }

    [Fact]
    public async Task Old_erp_is_named_and_not_asked_again()
    {
        await ConfigureAsync();
        _answers.Enqueue((404, """{"detail":"Not Found"}"""));

        var outcome = await Service().PrintAsync(new LabelRun(42, "UAV-7"));

        Assert.False(outcome.Accepted);
        Assert.Contains("ещё не обновлена", outcome.Message);
        Assert.Single(_requests);
    }
}
