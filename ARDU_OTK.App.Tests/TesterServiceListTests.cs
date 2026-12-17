using System.Text.Json.Nodes;
using ARDU_OTK.Services.Tester;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.App.Tests;

/// <summary>Список сервисных бортов на тестере и сервисная отметка от тестера.</summary>
public sealed class TesterServiceListTests
{
    /// <summary>Тестер со стороны протокола — как обработчики svc_* в otk_protocol.cpp.</summary>
    private sealed class FakeTester : ITesterChannel
    {
        public List<JsonObject> Requests { get; } = [];
        public List<string> Uids { get; private set; } = [];
        public string Hash { get; private set; } = string.Empty;
        private List<string>? _upload;
        private int _expected;

        public event EventHandler<string>? LogLine { add { } remove { } }

        public string Where => "fake";

        public Task<JsonObject> RequestAsync(JsonObject request, TimeSpan? timeout = null, int attempts = 3, CancellationToken ct = default)
        {
            Requests.Add(request);
            var response = new JsonObject { ["ok"] = true };
            switch (request["cmd"]!.GetValue<string>())
            {
                case "hello":
                    response["proto"] = TesterClient.ProtocolVersion;
                    response["service"] = new JsonObject { ["hash"] = Hash, ["count"] = Uids.Count };
                    break;
                case "svc_begin":
                    _upload = [];
                    _expected = request["count"]!.GetValue<int>();
                    Hash = request["hash"]!.GetValue<string>();
                    break;
                case "svc_items":
                    Assert.True(request["items"]!.AsArray().Count <= 32);
                    _upload!.AddRange(request["items"]!.AsArray().Select(n => n!.GetValue<string>()));
                    break;
                case "svc_end":
                    Assert.Equal(_expected, _upload!.Count);
                    Uids = _upload;
                    response["count"] = Uids.Count;
                    break;
            }

            return Task.FromResult(response);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task List_is_sent_in_frames_and_hello_reports_its_hash()
    {
        var tester = new FakeTester();
        var client = new TesterClient(tester);
        var uids = Enumerable.Range(0, 70).Select(i => i.ToString("X4")).Order(StringComparer.Ordinal).ToList();

        await client.LoadServiceListAsync(uids);

        Assert.Equal(uids, tester.Uids);
        Assert.Equal(3, tester.Requests.Count(r => r["cmd"]!.GetValue<string>() == "svc_items"));
        var info = await client.HelloAsync();
        Assert.Equal(new TesterServiceList(ServiceBoardRecord.ListHash(uids), 70), info.Service);
    }

    [Fact]
    public async Task Hello_without_service_field_means_firmware_without_service_check()
    {
        var channel = new HelloOnly();
        var info = await new TesterClient(channel).HelloAsync();
        Assert.Null(info.Service);
    }

    private sealed class HelloOnly : ITesterChannel
    {
        public event EventHandler<string>? LogLine { add { } remove { } }

        public string Where => "fake";

        public Task<JsonObject> RequestAsync(JsonObject request, TimeSpan? timeout = null, int attempts = 3, CancellationToken ct = default) =>
            Task.FromResult(new JsonObject { ["ok"] = true, ["proto"] = TesterClient.ProtocolVersion });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void Service_record_from_tester_is_parsed_with_mode_and_sensors()
    {
        var record = TesterClient.ParseRecord(new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString("D"),
            ["boardUid"] = "ab01",
            ["source"] = "esp32",
            ["deviceId"] = "AA:BB:CC:DD:EE:FF",
            ["referenceId"] = "",
            ["referenceHash"] = "",
            ["firmware"] = "ArduCopter V4.5.7",
            ["boardType"] = "0x00000032",
            ["verdict"] = "fail",
            ["detail"] = "[]",
            ["checkedUtc"] = "2026-12-17T09:00:00.000Z",
            ["signature"] = "x",
            ["mode"] = "service",
            ["gps"] = true,
            ["compass"] = false,
        });

        Assert.Equal("AB01", record.BoardUid);
        Assert.True(record.IsService);
        Assert.True(record.Gps);
        Assert.False(record.Compass);
    }
}
