using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ARDU_OTK.Services;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Services.Sync;
using ARDU_OTK.Services.Tester;
using ARDU_OTK.Shared.Network;
using ARDU_OTK.Shared.Precheck;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.App.Tests;

/// <summary>Тестер в сети: подписанные команды, список тестеров, причина цвета индикатора.</summary>
public sealed class TesterNetworkTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "otk-tester-net-" + Guid.NewGuid().ToString("N"));
    private SqliteCalibrationStore? _store;

    public TesterNetworkTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _store?.Dispose();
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

    /// <summary>
    /// Подпись фиксирована дословно: прошивка (otk_remote.cpp) считает её так же —
    /// HMAC(ключ, nonce + "\n" + json) для команды и nonce + "\nr\n" + json для ответа.
    /// </summary>
    [Fact]
    public void Signature_matches_firmware_form()
    {
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var command = TesterNetLink.Sign(key, "00112233445566778899AABBCCDDEEFF", reply: false, """{"cmd":"hello","seq":1}""");
        var reply = TesterNetLink.Sign(key, "00112233445566778899AABBCCDDEEFF", reply: true, """{"cmd":"hello","seq":1}""");

        var expected = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
            key, Encoding.UTF8.GetBytes("00112233445566778899AABBCCDDEEFF\n{\"cmd\":\"hello\",\"seq\":1}")));
        Assert.Equal(expected, command);
        Assert.NotEqual(command, reply);
        Assert.Equal(64, reply.Length);
    }

    [Fact]
    public async Task Signed_command_reaches_tester_and_signed_reply_is_accepted()
    {
        var key = RandomKey();
        await using var tester = FakeTester.Start(key, "AA:BB:CC:DD:EE:01");

        await using var link = await TesterNetLink.OpenAsync(tester.Endpoint, key, "AA:BB:CC:DD:EE:01", CancellationToken.None);
        var info = await new TesterClient(link).HelloAsync();

        Assert.Equal("AA:BB:CC:DD:EE:01", info.Mac);
        Assert.Equal("Склад 1", info.Name);
        Assert.Equal("Склад 1", info.DisplayName);
        Assert.Equal("пурпурный", info.Check?.Led);
        Assert.True(info.Check?.Bad);
        Assert.Equal(1, tester.Accepted);
    }

    [Fact]
    public async Task Station_with_other_network_key_is_cut_off()
    {
        await using var tester = FakeTester.Start(RandomKey(), "AA:BB:CC:DD:EE:02");
        await using var link = await TesterNetLink.OpenAsync(tester.Endpoint, RandomKey(), null, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<TesterException>(() => new TesterClient(link).HelloAsync());
        Assert.Contains("ключ сети", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, tester.Accepted);
    }

    [Fact]
    public async Task Other_tester_at_same_address_is_refused()
    {
        var key = RandomKey();
        await using var tester = FakeTester.Start(key, "AA:BB:CC:DD:EE:03");

        var ex = await Assert.ThrowsAsync<TesterException>(
            () => TesterNetLink.OpenAsync(tester.Endpoint, key, "AA:BB:CC:DD:EE:99", CancellationToken.None));
        Assert.Contains("другой тестер", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"fc":"WAIT_USB","phase":"idle","led":"red_slow"}""", "красный, мигает медленно", true)]
    [InlineData("""{"fc":"ERR_NO_MAVLINK","phase":"idle","led":"red"}""", "красный", true)]
    [InlineData("""{"fc":"ERR_NOT_CDC","phase":"idle","led":"white"}""", "белый", true)]
    [InlineData("""{"fc":"ARDUPILOT_OK","phase":"fail","mismatches":3,"led":"magenta"}""", "пурпурный", true)]
    [InlineData("""{"fc":"ARDUPILOT_OK","phase":"error","message":"no UID","led":"orange"}""", "оранжевый", true)]
    [InlineData("""{"fc":"ARDUPILOT_OK","phase":"no_reference","led":"blue"}""", "синий", false)]
    [InlineData("""{"fc":"ARDUPILOT_OK","phase":"pass","led":"green"}""", "зелёный", false)]
    public void Check_state_names_colour_and_cause(string json, string led, bool bad)
    {
        var check = TesterCheck.Parse(JsonNode.Parse(json))!;
        Assert.Equal(led, check.Led);
        Assert.Equal(bad, check.Bad);
        Assert.NotEmpty(check.Text);
    }

    /// <summary>Однозначность: у каждого сигнала прошивки своё название — двух одинаковых нет.</summary>
    [Fact]
    public void Every_led_signal_has_its_own_name()
    {
        string[] codes = ["red_slow", "red", "red_fast", "white", "white_slow", "yellow_slow", "blue", "cyan_slow", "cyan_fast", "magenta", "orange", "green"];
        var names = codes.Select(TesterCheck.LedName).ToList();
        Assert.DoesNotContain(string.Empty, names);
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>
    /// Индикатор на станции рисуется по копии таблицы ledSignal из прошивки —
    /// тест читает таблицу из исходника прошивки, чтобы копии не разошлись.
    /// </summary>
    [Fact]
    public void Station_led_matches_firmware_signal_table()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "firmware", "esp32-tester", "src", "precheck.cpp")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var source = File.ReadAllText(Path.Combine(dir!.FullName, "firmware", "esp32-tester", "src", "precheck.cpp"));
        var matches = System.Text.RegularExpressions.Regex.Matches(
            source, """\{"(\w+)",\s*(\d),\s*(\d),\s*(\d),\s*LedBlink::(\w+)\}""");

        Assert.NotEmpty(matches);
        foreach (System.Text.RegularExpressions.Match m in matches)
        {
            var look = TesterCheck.Look(m.Groups[1].Value);
            Assert.NotNull(look);
            Assert.Equal(byte.Parse(m.Groups[2].Value), look!.R);
            Assert.Equal(byte.Parse(m.Groups[3].Value), look.G);
            Assert.Equal(byte.Parse(m.Groups[4].Value), look.B);
            var blink = m.Groups[5].Value switch { "SLOW" => LedBlink.Slow, "FAST" => LedBlink.Fast, _ => LedBlink.Steady };
            Assert.Equal(blink, look.Blink);
        }

        Assert.True(TesterCheck.Look("red_slow")!.IsOn(100));
        Assert.False(TesterCheck.Look("red_slow")!.IsOn(600));
        Assert.False(TesterCheck.Look("red_fast")!.IsOn(130));
        Assert.True(TesterCheck.Look("green")!.IsOn(600));
    }

    [Fact]
    public void Check_text_carries_the_cause()
    {
        Assert.Contains("3", TesterCheck.Parse(JsonNode.Parse("""{"fc":"ARDUPILOT_OK","phase":"fail","mismatches":3}"""))!.Text, StringComparison.Ordinal);
        Assert.Contains("no UID", TesterCheck.Parse(JsonNode.Parse("""{"fc":"ARDUPILOT_OK","phase":"error","message":"no UID"}"""))!.Text, StringComparison.Ordinal);
        Assert.Null(TesterCheck.Parse(null));

        var lost = TesterCheck.Parse(JsonNode.Parse("""{"fc":"ARDUPILOT_OK","phase":"error","message":"FC link lost","usbDropped":5120,"usbTxDropped":7,"retries":3,"led":"orange"}"""))!.Text;
        Assert.Contains("5120", lost, StringComparison.Ordinal);
        Assert.Contains("повторена", lost, StringComparison.Ordinal);
        Assert.Contains("не отправлено полётнику: 7", lost, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Station_lists_tester_from_its_announcement()
    {
        _store = new SqliteCalibrationStore(AppPaths.ForInstallState(isInstalled: false, _root), "test");
        await _store.InitializeAsync();
        var code = NetworkSeal.GenerateCode();
        var key = PrecheckSignature.DeriveKey(code)!;
        await _store.SetNetworkCodeAsync(code);
        await _store.SetSyncEnabledAsync(true);

        var (beaconPort, syncPort) = FreePorts();
        await using var service = new StationSyncService(_store, () => { }, beaconPort, syncPort);
        var changed = new TaskCompletionSource();
        service.TestersChanged += (_, _) => changed.TrySetResult();
        service.Start();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (service.State != SyncState.Running && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        var probe = new JsonObject
        {
            ["v"] = 1,
            ["op"] = "probe",
            ["tag"] = PrecheckSync.NetworkTag(key),
            ["mac"] = "AA:BB:CC:DD:EE:04",
            ["name"] = "Склад 2",
            ["fw"] = "0.19.0",
            ["ctl"] = TesterNetLink.ControlPort,
            ["queue"] = 2,
            ["refName"] = "PA",
            ["check"] = new JsonObject { ["fc"] = "WAIT_USB", ["phase"] = "idle", ["led"] = "red_slow" },
        };
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var bytes = Encoding.UTF8.GetBytes(probe.ToJsonString());
        await udp.SendAsync(bytes, new IPEndPoint(IPAddress.Loopback, beaconPort));
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var tester = Assert.Single(service.Testers);
        Assert.Equal("Склад 2", tester.DisplayName);
        Assert.Equal(TesterNetLink.ControlPort, tester.Control.Port);
        Assert.Equal(2, tester.Queue);
        Assert.True(tester.Online);
        Assert.Equal("красный, мигает медленно", tester.Check?.Led);
        Assert.Equal("red_slow", tester.Check?.LedCode);

        // Сигнал тестера чужой сети в список не попадает.
        probe["tag"] = "0000000000000000";
        probe["mac"] = "AA:BB:CC:DD:EE:05";
        await udp.SendAsync(Encoding.UTF8.GetBytes(probe.ToJsonString()), new IPEndPoint(IPAddress.Loopback, beaconPort));
        await Task.Delay(500);
        Assert.Single(service.Testers);
    }

    private static byte[] RandomKey() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    private static (int Beacon, int Sync) FreePorts()
    {
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var syncPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return (((IPEndPoint)udp.Client.LocalEndPoint!).Port, syncPort);
    }

    /// <summary>Тестер в сети так, как его ведёт otk_remote.cpp: число соединения, подписи, обрыв на чужой подписи.</summary>
    private sealed class FakeTester : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _loop;
        private readonly byte[] _key;
        private readonly string _mac;
        private int _accepted;

        private FakeTester(byte[] key, string mac)
        {
            _key = key;
            _mac = mac;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        public IPEndPoint Endpoint => (IPEndPoint)_listener.LocalEndpoint;

        public int Accepted => _accepted;

        public static FakeTester Start(byte[] key, string mac) => new(key, mac);

        private async Task ServeAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, new UTF8Encoding(false));
                var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
                await Write(stream, new JsonObject { ["nonce"] = nonce, ["mac"] = _mac }.ToJsonString());

                while (await reader.ReadLineAsync() is { } line)
                {
                    var star = line.LastIndexOf('*');
                    var json = line[..star];
                    if (!string.Equals(line[(star + 1)..], TesterNetLink.Sign(_key, nonce, reply: false, json), StringComparison.OrdinalIgnoreCase))
                    {
                        return; // Как прошивка: чужая подпись — разговор окончен.
                    }

                    Interlocked.Increment(ref _accepted);
                    var request = JsonNode.Parse(json)!.AsObject();
                    var response = new JsonObject
                    {
                        ["seq"] = request["seq"]!.GetValue<long>(),
                        ["ok"] = true,
                        ["proto"] = TesterClient.ProtocolVersion,
                        ["chip"] = "ESP32-S3",
                        ["mac"] = _mac,
                        ["name"] = "Склад 1",
                        ["fw"] = "0.19.0",
                        ["keySet"] = true,
                        ["transport"] = "wifi",
                        ["queue"] = 0,
                        ["reference"] = null,
                        ["check"] = new JsonObject { ["fc"] = "ARDUPILOT_OK", ["phase"] = "fail", ["mismatches"] = 4, ["led"] = "magenta" },
                    };
                    var text = response.ToJsonString();
                    await Write(stream, text + "*" + TesterNetLink.Sign(_key, nonce, reply: true, text));
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // Станция закрыла соединение.
            }
        }

        private static Task Write(NetworkStream stream, string line) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n")).AsTask();

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Остановлен.
            }
        }
    }
}
