using System.Net;
using System.Text;
using System.Text.Json;
using ARDU_OTK.Shared.Erp;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Tests;

/// <summary>Выгрузка в Strigon ERP: клиент и импорт слесарей.</summary>
public sealed class ErpTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return respond(request, LastBody);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static ErpRun Run(long id) => new(
        id, "UAV-7", "pass", "ivanov",
        new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 12, 15, 10, 4, 0, TimeSpan.Zero),
        "0034ABCD", null, null, "Гриф-2", "abc", "ArduCopter V4.6.2", "0.22.0", 6, 0, []);

    [Fact]
    public async Task Tester_token_is_asked_with_station_token_and_mac()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, """{"device_id":"AA:BB:CC:DD:EE:FF","token":"t-1"}"""));
        var client = new ErpClient(new HttpClient(handler), "https://os.strigon.tech", "station-token");

        var issued = await client.IssueTesterTokenAsync("AA:BB:CC:DD:EE:FF", "Тестер 3", CancellationToken.None);

        Assert.True(issued.Ok);
        Assert.Equal("t-1", issued.Value!.Token);
        Assert.Equal("https://os.strigon.tech/api/otk/sync/tester-token", handler.Last!.RequestUri!.ToString());
        Assert.Equal("station-token", handler.Last.Headers.Authorization!.Parameter);
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("AA:BB:CC:DD:EE:FF", body.RootElement.GetProperty("device_id").GetString());
        Assert.Equal("Тестер 3", body.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Tester_disabled_in_erp_gets_no_token()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.Forbidden, """{"detail":"тестер отключён в ERP"}"""));
        var client = new ErpClient(new HttpClient(handler), "https://os.strigon.tech", "station-token");

        var issued = await client.IssueTesterTokenAsync("AA:BB:CC:DD:EE:FF", null, CancellationToken.None);

        Assert.False(issued.Ok);
        Assert.Contains("отключён", issued.Error);
    }

    [Fact]
    public async Task Label_is_asked_by_station_run_with_station_token()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK,
            """{"job_id":15,"serial_number":"UAV-7","printer_online":false}"""));
        var client = new ErpClient(new HttpClient(handler), "https://os.strigon.tech", "station-token");

        var asked = await client.RequestLabelAsync(42, CancellationToken.None);

        Assert.True(asked.Ok);
        Assert.Equal(new ErpLabelRequest(15, "UAV-7", false), asked.Value);
        Assert.Equal("https://os.strigon.tech/api/otk/labels/station", handler.Last!.RequestUri!.ToString());
        Assert.Equal("station-token", handler.Last.Headers.Authorization!.Parameter);
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal(42, body.RootElement.GetProperty("station_run_id").GetInt64());
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Label_refusal_carries_http_status(HttpStatusCode code)
    {
        var client = new ErpClient(new HttpClient(new FakeHandler((_, _) => Json(code, """{"detail":"нет"}"""))), "https://e.x", "t");

        var asked = await client.RequestLabelAsync(42, CancellationToken.None);

        Assert.False(asked.Ok);
        Assert.Equal(code, asked.Status);
    }

    [Theory]
    [InlineData("https://os.strigon.tech", "https://os.strigon.tech/")]
    [InlineData(" https://erp.example/base ", "https://erp.example/base/")]
    [InlineData("http://localhost:8000", "http://localhost:8000/")]
    public void Base_url_is_normalized(string input, string expected) =>
        Assert.Equal(expected, ErpClient.NormalizeBaseUrl(input)!.ToString());

    [Theory]
    [InlineData("")]
    [InlineData("os.strigon.tech")]
    [InlineData("http://os.strigon.tech")]   // токен открытым текстом — нельзя
    public void Insecure_or_empty_url_is_rejected(string input) => Assert.Null(ErpClient.NormalizeBaseUrl(input));

    [Fact]
    public async Task Runs_are_posted_with_station_token_and_snake_case()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, """{"station":"Стенд-1","accepted":1,"duplicates":0}"""));
        var client = new ErpClient(new HttpClient(handler), "https://erp.example", "tok");

        var result = await client.SendRunsAsync([Run(42)], CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(1, result.Value!.Accepted);
        Assert.Equal("https://erp.example/api/otk/ingest/runs", handler.Last!.RequestUri!.ToString());
        Assert.Equal("Bearer tok", handler.Last.Headers.Authorization!.ToString());
        using var doc = JsonDocument.Parse(handler.LastBody!);
        var run = doc.RootElement.GetProperty("runs")[0];
        Assert.Equal(42, run.GetProperty("station_run_id").GetInt64());
        Assert.Equal("0034ABCD", run.GetProperty("board_uid").GetString());
        Assert.Equal(DateTimeOffset.Parse("2026-12-15T10:00:00Z"), run.GetProperty("started_at").GetDateTimeOffset());
    }

    [Fact]
    public async Task Prechecks_carry_mode_and_service_sensor_results()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, """{"station":"Стенд-1","accepted":2,"duplicates":0}"""));
        var client = new ErpClient(new HttpClient(handler), "https://erp.example", "tok");
        var at = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

        var result = await client.SendPrechecksAsync(
            [
                new ErpPrecheck("p-1", "AB", "esp32", "AA:BB", "pass", at, "ref", "hash", null, null, "[]", null, null),
                new ErpPrecheck("s-1", "CD", "esp32", "AA:BB", "fail", at, null, null, null, null, "[]", null, null,
                    PrecheckModes.Service, Gps: true, Compass: false),
            ],
            CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal("https://erp.example/api/otk/ingest/prechecks", handler.Last!.RequestUri!.ToString());
        using var doc = JsonDocument.Parse(handler.LastBody!);
        var items = doc.RootElement.GetProperty("prechecks");

        Assert.Equal("params", items[0].GetProperty("mode").GetString());
        Assert.False(items[0].TryGetProperty("gps", out _));
        Assert.False(items[0].TryGetProperty("compass", out _));

        Assert.Equal("service", items[1].GetProperty("mode").GetString());
        Assert.True(items[1].GetProperty("gps").GetBoolean());
        Assert.False(items[1].GetProperty("compass").GetBoolean());
    }

    [Fact]
    public async Task Refusals_and_network_errors_are_results_not_exceptions()
    {
        var unauthorized = new ErpClient(new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized))), "https://e.x", "t");
        var r1 = await unauthorized.SendRunsAsync([Run(1)], CancellationToken.None);
        Assert.False(r1.Ok);
        Assert.True(r1.Unauthorized);

        var badRequest = new ErpClient(new HttpClient(new FakeHandler((_, _) => Json(HttpStatusCode.BadRequest, """{"detail":"прогон 1: пустой номер борта"}"""))), "https://e.x", "t");
        var r2 = await badRequest.SendRunsAsync([Run(1)], CancellationToken.None);
        Assert.Contains("пустой номер борта", r2.Error);

        var offline = new ErpClient(new HttpClient(new FakeHandler((_, _) => throw new HttpRequestException("нет сети"))), "https://e.x", "t");
        var r3 = await offline.SendRunsAsync([Run(1)], CancellationToken.None);
        Assert.StartsWith("Нет связи с ERP", r3.Error);
    }

    [Fact]
    public async Task Fitters_are_read()
    {
        var id = Guid.NewGuid();
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK,
            $$"""[{"user_id":12,"master_id":"{{id}}","name":"Петров П.П.","is_active":true}]"""));
        var client = new ErpClient(new HttpClient(handler), "https://e.x", "t");

        var result = await client.GetFittersAsync(CancellationToken.None);

        Assert.Equal(HttpMethod.Get, handler.Last!.Method);
        Assert.Equal(new ErpFitter(12, id, "Петров П.П.", true), Assert.Single(result.Value!));
    }

    private static MasterRecord Master(Guid id, string code, string name, bool active = true) =>
        new(id, code, name, active, DateTimeOffset.UtcNow, "node", string.Empty);

    [Fact]
    public void Master_plan_adds_new_updates_changed_and_never_touches_local()
    {
        var newbie = Guid.NewGuid();
        var renamed = Guid.NewGuid();
        var same = Guid.NewGuid();
        var retired = Guid.NewGuid();
        var unknownRetired = Guid.NewGuid();
        var local = Guid.NewGuid();

        var plan = ErpMasterPlan.Plan(
            [
                new ErpFitter(1, newbie, "  Новиков   Н. ", true),
                new ErpFitter(2, renamed, "Петрова", true),
                new ErpFitter(3, same, "Сидоров", true),
                new ErpFitter(4, retired, "Уволенный", false),
                new ErpFitter(5, unknownRetired, "Давно уволенный", false),
            ],
            [
                Master(renamed, "2", "Петрова (девичья)"),
                Master(same, "3", "Сидоров"),
                Master(retired, "4", "Уволенный"),
                Master(local, "", "Местный мастер"),
            ]);

        Assert.Equal(3, plan.Count);
        Assert.Contains(new ErpMasterChange(newbie, "1", "Новиков Н.", true, IsNew: true), plan);
        Assert.Contains(new ErpMasterChange(renamed, "2", "Петрова", true, IsNew: false), plan);
        Assert.Contains(new ErpMasterChange(retired, "4", "Уволенный", false, IsNew: false), plan);
        Assert.DoesNotContain(plan, c => c.Id == local || c.Id == same || c.Id == unknownRetired);
    }
}
