using System.Net;
using System.Text;
using System.Text.Json;
using ARDU_OTK.Shared.Erp;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Tests;

/// <summary>Режим тестера: слияние выбора по времени, решение о доставке, обмен с ERP.</summary>
public sealed class TesterModeTests
{
    private static readonly Guid MasterA = Guid.Parse("6f1c1e2a-0000-5000-8000-0000000000aa");
    private static readonly Guid MasterB = Guid.Parse("6f1c1e2a-0000-5000-8000-0000000000bb");
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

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

    private static TesterModeSetting Setting(Guid master, string mode, DateTimeOffset at, string source = TesterModeSources.Local) =>
        new(master, mode, at, source);

    private static ErpTesterMode Erp(Guid master, string mode, DateTimeOffset at) =>
        new(master.ToString("D"), mode, at);

    [Fact]
    public void Erp_choice_newer_than_station_wins()
    {
        var current = new Dictionary<Guid, TesterModeSetting> { [MasterA] = Setting(MasterA, TesterModes.Fc, T0) };

        var merged = TesterModeSync.MergeFromErp(current, [Erp(MasterA, TesterModes.Gps, T0.AddMinutes(1))]);

        var setting = Assert.Single(merged);
        Assert.Equal(TesterModes.Gps, setting.Mode);
        Assert.Equal(TesterModeSources.Erp, setting.Source);
        Assert.Equal(T0.AddMinutes(1), setting.SetAtUtc);
    }

    [Fact]
    public void Local_choice_newer_than_erp_is_kept()
    {
        var current = new Dictionary<Guid, TesterModeSetting> { [MasterA] = Setting(MasterA, TesterModes.Fc, T0.AddMinutes(5)) };

        Assert.Empty(TesterModeSync.MergeFromErp(current, [Erp(MasterA, TesterModes.Gps, T0)]));
    }

    [Fact]
    public void Same_erp_choice_with_microseconds_is_not_new_every_minute()
    {
        // ERP хранит микросекунды, станция — миллисекунды.
        var erpTime = T0.AddTicks(1_234_567);
        var first = Assert.Single(TesterModeSync.MergeFromErp(
            new Dictionary<Guid, TesterModeSetting>(), [Erp(MasterA, TesterModes.Gps, erpTime)]));

        var again = TesterModeSync.MergeFromErp(
            new Dictionary<Guid, TesterModeSetting> { [MasterA] = first }, [Erp(MasterA, TesterModes.Gps, erpTime)]);

        Assert.Empty(again);
        Assert.Equal(T0.AddMilliseconds(123), first.SetAtUtc);
    }

    [Fact]
    public void Unknown_mode_bad_key_and_absent_master_are_ignored()
    {
        var current = new Dictionary<Guid, TesterModeSetting> { [MasterB] = Setting(MasterB, TesterModes.Esc, T0) };

        var merged = TesterModeSync.MergeFromErp(
            current,
            [
                Erp(MasterA, "turbo", T0.AddDays(1)),
                new ErpTesterMode("не-guid", TesterModes.Gps, T0.AddDays(1)),
                new ErpTesterMode(Guid.Empty.ToString("D"), TesterModes.Gps, T0.AddDays(1)),
            ]);

        Assert.Empty(merged);
    }

    [Fact]
    public void Delivered_only_when_station_choice_is_newer_than_testers()
    {
        var setting = Setting(MasterA, TesterModes.Gps, T0);
        var at = setting.SetAtUnixMs;

        Assert.Equal(TesterModes.Gps, TesterModeSync.ModeToDeliver(setting, TesterModes.Fc, 0));
        Assert.Equal(TesterModes.Gps, TesterModeSync.ModeToDeliver(setting, TesterModes.Fc, at - 1));
        // У тестера тот же режим — слать нечего.
        Assert.Null(TesterModeSync.ModeToDeliver(setting, TesterModes.Gps, 0));
        // Тестер держит выбор, сделанный позже на другой станции, — не перебрасывать.
        Assert.Null(TesterModeSync.ModeToDeliver(setting, TesterModes.Fc, at));
        Assert.Null(TesterModeSync.ModeToDeliver(setting, TesterModes.Fc, at + 1));
        // Прошивка без режимов и мастер без выбора.
        Assert.Null(TesterModeSync.ModeToDeliver(setting, null, 0));
        Assert.Null(TesterModeSync.ModeToDeliver(null, TesterModes.Fc, 0));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("не-guid", null)]
    [InlineData("00000000-0000-0000-0000-000000000000", null)]
    [InlineData("6F1C1E2A-0000-5000-8000-0000000000AA", "6f1c1e2a-0000-5000-8000-0000000000aa")]
    public void Master_key_of_tester(string text, string? expected) =>
        Assert.Equal(expected is null ? null : Guid.Parse(expected), TesterModeSync.MasterKey(text));

    [Fact]
    public async Task Tester_modes_are_read_from_erp()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK,
            $$"""[{"master_id":"{{MasterA}}","user_id":7,"mode":"gps","set_at":"2026-12-18T09:00:00.123456+00:00"}]"""));
        var client = new ErpClient(new HttpClient(handler), "https://e.x", "t");

        var result = await client.GetTesterModesAsync(CancellationToken.None);

        Assert.Equal(HttpMethod.Get, handler.Last!.Method);
        Assert.Equal("https://e.x/api/otk/sync/tester-modes", handler.Last.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Last.Headers.Authorization!.Scheme);
        var mode = Assert.Single(result.Value!);
        Assert.Equal(MasterA.ToString("D"), mode.MasterId);
        Assert.Equal(TesterModes.Gps, mode.Mode);
        Assert.Equal(T0.AddTicks(1_234_560), mode.SetAt);
    }

    [Fact]
    public async Task Erp_unavailable_gives_error_not_exception()
    {
        var client = new ErpClient(new HttpClient(new FakeHandler((_, _) => throw new HttpRequestException("нет сети"))), "https://e.x", "t");

        var result = await client.GetTesterModesAsync(CancellationToken.None);

        Assert.False(result.Ok);
    }

    [Fact]
    public async Task Tester_report_has_erp_field_names()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, """{"station":"st-1","accepted":1}"""));
        var client = new ErpClient(new HttpClient(handler), "https://e.x", "t");

        var result = await client.SendTestersAsync(
            [new ErpTesterReport("F4:12:FA:00:11:22", T0, "Стол 3", MasterA.ToString("D"), TesterModes.Gps, "0.23.0")],
            CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(1, result.Value!.Accepted);
        Assert.Equal("https://e.x/api/otk/ingest/testers", handler.Last!.RequestUri!.ToString());
        var tester = JsonDocument.Parse(handler.LastBody!).RootElement.GetProperty("testers")[0];
        Assert.Equal("F4:12:FA:00:11:22", tester.GetProperty("device_id").GetString());
        Assert.Equal(T0, tester.GetProperty("seen_at").GetDateTimeOffset());
        Assert.Equal("Стол 3", tester.GetProperty("name").GetString());
        Assert.Equal(MasterA.ToString("D"), tester.GetProperty("master_id").GetString());
        Assert.Equal("gps", tester.GetProperty("mode").GetString());
        Assert.Equal("0.23.0", tester.GetProperty("firmware").GetString());
    }

    [Fact]
    public void Sightings_keep_latest_per_tester_and_drop_reported()
    {
        var sightings = new ErpTesterSightings();
        sightings.Observe(new ErpTesterReport("AA", T0, "", "", TesterModes.Fc, "0.22.0"));
        sightings.Observe(new ErpTesterReport("aa", T0.AddSeconds(10), "Стол", "", TesterModes.Gps, "0.23.0"));
        sightings.Observe(new ErpTesterReport("AA", T0.AddSeconds(5), "старое", "", TesterModes.Fc, "0.22.0"));
        sightings.Observe(new ErpTesterReport("  ", T0, null, null, null, null));

        var batch = sightings.Take(500);
        var item = Assert.Single(batch);
        Assert.Equal(TesterModes.Gps, item.Mode);
        Assert.Null(item.MasterId);
        Assert.Equal("Стол", item.Name);

        sightings.MarkReported(batch);
        Assert.Empty(sightings.Take(500));

        // Тот же сигнал ещё раз — уже доложен; новый — снова к докладу.
        sightings.Observe(new ErpTesterReport("AA", T0.AddSeconds(10), "Стол", "", TesterModes.Gps, "0.23.0"));
        Assert.Empty(sightings.Take(500));
        sightings.Observe(new ErpTesterReport("AA", T0.AddSeconds(20), "Стол", "", TesterModes.Fc, "0.23.0"));
        Assert.Equal(TesterModes.Fc, Assert.Single(sightings.Take(500)).Mode);
    }

    [Fact]
    public void Sightings_batch_is_limited_and_oldest_first()
    {
        var sightings = new ErpTesterSightings();
        for (var i = 0; i < 7; i++)
        {
            sightings.Observe(new ErpTesterReport($"T{i}", T0.AddSeconds(-i), null, null, null, null));
        }

        var batch = sightings.Take(3);
        Assert.Equal(["T6", "T5", "T4"], batch.Select(t => t.DeviceId));
        sightings.MarkReported(batch);
        Assert.Equal(4, sightings.Take(500).Count);
    }

    [Fact]
    public void Tester_heard_again_while_report_in_flight_stays_pending()
    {
        var sightings = new ErpTesterSightings();
        sightings.Observe(new ErpTesterReport("AA", T0, null, null, TesterModes.Fc, null));
        var batch = sightings.Take(500);
        sightings.Observe(new ErpTesterReport("AA", T0.AddSeconds(10), null, null, TesterModes.Gps, null));

        sightings.MarkReported(batch);

        Assert.Equal(TesterModes.Gps, Assert.Single(sightings.Take(500)).Mode);
    }

    [Fact]
    public void Esc_record_needs_no_sensor_results()
    {
        var record = new PrecheckRecord(
            Guid.NewGuid(), "ESC-0034ABCD", PrecheckSources.Esp32, "F4:12:FA:00:11:22", string.Empty, string.Empty,
            "AM32 2.18", string.Empty, PrecheckVerdicts.Pass, "[]", T0, string.Empty)
        { Mode = PrecheckModes.Esc };

        Assert.True(PrecheckSync.IsModeConsistent(record));
        Assert.False(PrecheckSync.IsModeConsistent(record with { Gps = true, Compass = true }));
        Assert.True(record.IsEsc);
    }
}
