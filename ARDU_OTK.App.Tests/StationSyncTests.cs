using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Services.Sync;
using ARDU_OTK.Shared.Network;
using ARDU_OTK.Shared.Precheck;
using Microsoft.Data.Sqlite;

namespace ARDU_OTK.App.Tests;

/// <summary>Обмен отметками между станциями: формат, реестр и служба.</summary>
public sealed class StationSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "otk-sync-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<SqliteCalibrationStore> _stores = [];

    public StationSyncTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var store in _stores)
        {
            store.Dispose();
        }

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

    private async Task<SqliteCalibrationStore> StoreAsync(string name)
    {
        var store = new SqliteCalibrationStore(
            AppPaths.ForInstallState(isInstalled: false, Path.Combine(_root, name)), "test");
        await store.InitializeAsync();
        _stores.Add(store);
        return store;
    }

    private static PrecheckRecord Signed(byte[] key, string source = PrecheckSources.Esp32, string uid = "3A0029000E51333437363834") =>
        PrecheckSignature.Sign(
            new PrecheckRecord(
                Guid.NewGuid(), uid, source, "F4:12:FA:00:11:22", "local:3", "hash", "ArduCopter V4.5.7",
                "0x00000032", PrecheckVerdicts.Pass, "[]",
                new DateTimeOffset(2026, 12, 14, 10, 30, 15, 123, TimeSpan.Zero), string.Empty),
            key);

    // --- Формат --------------------------------------------------------------

    [Fact]
    public void Network_tag_depends_only_on_key()
    {
        var code = NetworkSeal.GenerateCode();
        var a = PrecheckSync.NetworkTag(PrecheckSignature.DeriveKey(code)!);
        var b = PrecheckSync.NetworkTag(PrecheckSignature.DeriveKey(code)!);
        var other = PrecheckSync.NetworkTag(PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!);

        Assert.Equal(a, b);
        Assert.NotEqual(a, other);
        Assert.Matches("^[0-9A-F]{16}$", a);
    }

    [Fact]
    public void Network_tag_matches_firmware_definition()
    {
        // otk::networkTag: HMAC-SHA256(ключ, "ardu-otk/beacon/v1"), первые 8 байт, верхний регистр.
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var expected = Convert.ToHexString(
            System.Security.Cryptography.HMACSHA256.HashData(key, Encoding.ASCII.GetBytes("ardu-otk/beacon/v1")), 0, 8);

        Assert.Equal(expected, PrecheckSync.NetworkTag(key));
    }

    [Fact]
    public void Digest_ignores_order_and_sees_any_change()
    {
        var a = new Dictionary<string, long> { ["n1"] = 3, ["n2"] = 7 };
        var b = new Dictionary<string, long> { ["n2"] = 7, ["n1"] = 3 };
        var c = new Dictionary<string, long> { ["n1"] = 3, ["n2"] = 8 };

        Assert.Equal(PrecheckSync.Digest(a), PrecheckSync.Digest(b));
        Assert.NotEqual(PrecheckSync.Digest(a), PrecheckSync.Digest(c));
    }

    [Fact]
    public void Missing_lists_only_what_peer_lacks()
    {
        var mine = new Dictionary<string, long> { ["a"] = 5, ["b"] = 2, ["c"] = 1 };
        var theirs = new Dictionary<string, long> { ["a"] = 5, ["b"] = 1, ["d"] = 9 };

        Assert.Equal([("b", 1L), ("c", 0L)], PrecheckSync.Missing(mine, theirs));
    }

    [Fact]
    public void Record_survives_the_wire_with_signature()
    {
        var key = PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!;
        var record = Signed(key) with { OriginNode = "node-a", OriginSeq = 4 };

        var parsed = PrecheckSync.ReadRecord(JsonNode.Parse(PrecheckSync.ToJson(record, withOrigin: true).ToJsonString()));

        Assert.NotNull(parsed);
        Assert.Equal("node-a", parsed.OriginNode);
        Assert.Equal(4, parsed.OriginSeq);
        Assert.True(PrecheckSync.IsAcceptable(parsed, key));
    }

    [Fact]
    public void Tampered_or_foreign_records_are_not_acceptable()
    {
        var key = PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!;
        var record = Signed(key);

        Assert.False(PrecheckSync.IsAcceptable(record with { Verdict = PrecheckVerdicts.Fail }, key));
        Assert.False(PrecheckSync.IsAcceptable(record, PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!));
        Assert.False(PrecheckSync.IsAcceptable(record with { Firmware = "a\nb" }, key));
        Assert.False(PrecheckSync.IsAcceptable(record with { Signature = string.Empty }, key));
    }

    // --- Реестр --------------------------------------------------------------

    [Fact]
    public async Task Vector_counts_only_signed_records()
    {
        var store = await StoreAsync("vector");
        var key = PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!;
        var node = await store.GetNodeIdAsync();

        await store.AddLocalPrecheckAsync(Signed(key));
        await store.AddLocalPrecheckAsync(Signed(key) with { Signature = string.Empty });

        var vector = await store.GetPrecheckVectorAsync();
        Assert.Equal(1, vector[node]);
        Assert.Single(await store.ListPrechecksAfterAsync(node, 0, 10));
    }

    [Fact]
    public async Task Replicated_records_keep_origin_and_are_not_duplicated()
    {
        var source = await StoreAsync("source");
        var target = await StoreAsync("target");
        var key = PrecheckSignature.DeriveKey(NetworkSeal.GenerateCode())!;

        var first = await source.AddLocalPrecheckAsync(Signed(key));
        var second = await source.AddLocalPrecheckAsync(Signed(key));

        foreach (var record in await source.ListPrechecksAfterAsync(first.OriginNode, 0, 10))
        {
            Assert.True(await target.AddReplicatedPrecheckAsync(record));
            Assert.False(await target.AddReplicatedPrecheckAsync(record));
        }

        var vector = await target.GetPrecheckVectorAsync();
        Assert.Equal(2, vector[first.OriginNode]);
        Assert.Empty(PrecheckSync.Missing(await source.GetPrecheckVectorAsync(), vector));

        var latest = await target.GetLatestPrecheckAsync(second.BoardUid);
        Assert.Equal(first.OriginNode, latest?.OriginNode);
        Assert.True(latest!.IsSigned);
    }

    [Fact]
    public async Task Sync_setting_is_off_by_default()
    {
        var store = await StoreAsync("setting");

        Assert.False(await store.GetSyncEnabledAsync());
        await store.SetSyncEnabledAsync(true);
        Assert.True(await store.GetSyncEnabledAsync());
    }

    // --- Служба на петле -----------------------------------------------------

    [Fact]
    public async Task Service_accepts_tester_push_and_serves_it_to_peer()
    {
        var store = await StoreAsync("service");
        var code = NetworkSeal.GenerateCode();
        var key = PrecheckSignature.DeriveKey(code)!;
        var tag = PrecheckSync.NetworkTag(key);
        await store.SetNetworkCodeAsync(code);
        await store.SetSyncEnabledAsync(true);

        var added = 0;
        var (beaconPort, syncPort) = FreePorts();
        await using var service = new StationSyncService(store, () => Interlocked.Increment(ref added), beaconPort, syncPort);
        service.Start();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (service.State != SyncState.Running && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Equal(SyncState.Running, service.State);

        // Тестер по Wi‑Fi: отметка без источника, станция становится им.
        var record = Signed(key);
        var push = await ExchangeAsync(syncPort, new JsonObject
        {
            ["op"] = "push",
            ["tag"] = tag,
            ["record"] = PrecheckSync.ToJson(record, withOrigin: false),
        });
        Assert.True(push["ok"]!.GetValue<bool>());

        // Повтор (подтверждение потерялось) — тоже «принято», но без дубля.
        var again = await ExchangeAsync(syncPort, new JsonObject
        {
            ["op"] = "push",
            ["tag"] = tag,
            ["record"] = PrecheckSync.ToJson(record, withOrigin: false),
        });
        Assert.True(again["ok"]!.GetValue<bool>());
        Assert.Single(await store.ListPrechecksAsync(record.BoardUid));
        Assert.Equal(1, added);

        // Поддельная отметка не принимается.
        var forged = await ExchangeAsync(syncPort, new JsonObject
        {
            ["op"] = "push",
            ["tag"] = tag,
            ["record"] = PrecheckSync.ToJson(record with { Id = Guid.NewGuid() }, withOrigin: false),
        });
        Assert.False(forged["ok"]!.GetValue<bool>());

        // Сосед с пустым вектором получает отметку с источником-станцией.
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", syncPort);
        await using var stream = client.GetStream();
        var line = new LineChannelForTests(stream);
        await line.WriteAsync(new JsonObject { ["op"] = "sync", ["tag"] = tag, ["node"] = "peer", ["vector"] = new JsonObject() });
        var answer = await line.ReadAsync();
        var served = Assert.Single(answer["records"]!.AsArray());
        var parsed = PrecheckSync.ReadRecord(served)!;
        Assert.Equal(await store.GetNodeIdAsync(), parsed.OriginNode);
        Assert.Equal(1, parsed.OriginSeq);
        await line.WriteAsync(new JsonObject { ["op"] = "records", ["records"] = new JsonArray() });
        Assert.True((await line.ReadAsync())["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Service_calls_peer_it_heard_and_exchanges_both_ways()
    {
        var store = await StoreAsync("caller");
        var code = NetworkSeal.GenerateCode();
        var key = PrecheckSignature.DeriveKey(code)!;
        var tag = PrecheckSync.NetworkTag(key);
        await store.SetNetworkCodeAsync(code);
        await store.SetSyncEnabledAsync(true);
        var own = await store.AddLocalPrecheckAsync(Signed(key, uid: "AA01"));

        var (beaconPort, syncPort) = FreePorts();
        await using var service = new StationSyncService(store, () => { }, beaconPort, syncPort);
        service.Start();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (service.State != SyncState.Running && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        // Сосед: TCP на свободном порту, отметка от своего источника.
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var theirs = Signed(key, uid: "BB02") with { OriginNode = "peer-node", OriginSeq = 1 };

        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var line = new LineChannelForTests(stream);
            var request = await line.ReadAsync();
            await line.WriteAsync(new JsonObject
            {
                ["op"] = "sync",
                ["node"] = "peer-node",
                ["vector"] = new JsonObject { ["peer-node"] = 1 },
                ["records"] = new JsonArray(PrecheckSync.ToJson(theirs, withOrigin: true)),
                ["more"] = false,
            });
            var incoming = await line.ReadAsync();
            await line.WriteAsync(new JsonObject { ["ok"] = true });
            return (request, incoming);
        });

        // Маяк соседа на порт маяков станции.
        using (var udp = new UdpClient())
        {
            var beacon = PrecheckSync.Beacon(tag, "peer-node", port, "DIFFERENT");
            var bytes = Encoding.UTF8.GetBytes(beacon.ToJsonString());
            await udp.SendAsync(bytes, new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, beaconPort));
        }

        var (request, incoming) = await server.WaitAsync(TimeSpan.FromSeconds(15));
        listener.Stop();

        Assert.Equal("sync", request["op"]!.GetValue<string>());
        var sent = Assert.Single(incoming["records"]!.AsArray());
        Assert.Equal(own.Id, PrecheckSync.ReadRecord(sent)!.Id);

        deadline = DateTime.UtcNow.AddSeconds(5);
        PrecheckRecord? received = null;
        while (received is null && DateTime.UtcNow < deadline)
        {
            received = await store.GetLatestPrecheckAsync("BB02");
            await Task.Delay(50);
        }

        Assert.Equal("peer-node", received?.OriginNode);
    }

    [Fact]
    public async Task Service_exchanges_masters_directory_with_peer()
    {
        var store = await StoreAsync("masters");
        var code = NetworkSeal.GenerateCode();
        var key = PrecheckSignature.DeriveKey(code)!;
        var tag = PrecheckSync.NetworkTag(key);
        await store.SetNetworkCodeAsync(code);
        await store.SetSyncEnabledAsync(true);
        var own = await store.SaveMasterAsync(Guid.Empty, "1", "Иванов", true, key);
        var theirs = new MasterRecord(Guid.NewGuid(), "2", "Петров", true, DateTimeOffset.UtcNow, "peer-node", string.Empty).Sign(key);
        var forged = new MasterRecord(Guid.NewGuid(), "3", "Чужой", true, DateTimeOffset.UtcNow, "peer-node", "AAAA");

        var (beaconPort, syncPort) = FreePorts();
        var changed = 0;
        await using var service = new StationSyncService(store, () => { }, beaconPort, syncPort);
        service.MastersChanged += (_, _) => Interlocked.Increment(ref changed);
        service.Start();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (service.State != SyncState.Running && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var line = new LineChannelForTests(stream);
            var request = await line.ReadAsync();
            await line.WriteAsync(new JsonObject
            {
                ["op"] = "sync",
                ["node"] = "peer-node",
                ["vector"] = new JsonObject(),
                ["records"] = new JsonArray(),
                ["more"] = false,
                ["masters"] = new JsonArray(theirs.ToJson(), forged.ToJson()),
            });
            await line.ReadAsync();
            await line.WriteAsync(new JsonObject { ["ok"] = true });
            return request;
        });

        using (var udp = new UdpClient())
        {
            var bytes = Encoding.UTF8.GetBytes(PrecheckSync.Beacon(tag, "peer-node", port, "DIFFERENT").ToJsonString());
            await udp.SendAsync(bytes, new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, beaconPort));
        }

        var request = await server.WaitAsync(TimeSpan.FromSeconds(15));
        listener.Stop();

        var sent = Assert.Single(request["masters"]!.AsArray());
        Assert.Equal(own.Id, MasterRecord.FromJson(sent)!.Id);

        deadline = DateTime.UtcNow.AddSeconds(5);
        IReadOnlyList<MasterRecord> masters = [];
        while (masters.Count < 2 && DateTime.UtcNow < deadline)
        {
            masters = await store.ListMastersAsync();
            await Task.Delay(50);
        }

        Assert.Equal(["Иванов", "Петров"], masters.Select(m => m.Name).ToArray());
        Assert.True(changed > 0);
    }

    /// <summary>
    /// Свободные порты: штатные 47820/47821 может держать ARDU_OTK, запущенный
    /// на той же машине с включённым обменом.
    /// </summary>
    [Fact]
    public async Task Service_survives_unexpected_failure_and_reports_it()
    {
        // Реестр, закрытый под службой, бросает ObjectDisposedException — не
        // сетевую ошибку и не ошибку реестра. Раньше такой отказ молча убивал
        // фоновый цикл, а состояние оставалось прежним.
        var store = new SqliteCalibrationStore(
            AppPaths.ForInstallState(isInstalled: false, Path.Combine(_root, "disposed")), "test");
        await store.InitializeAsync();
        store.Dispose();

        var (beaconPort, syncPort) = FreePorts();
        var service = new StationSyncService(store, () => { }, beaconPort, syncPort);
        service.Start();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (service.State != SyncState.Failing && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Equal(SyncState.Failing, service.State);
        Assert.False(string.IsNullOrEmpty(service.LastError));

        // Остановка при выходе не ждёт паузы до повтора и не теряет отмену.
        var stop = service.DisposeAsync().AsTask();
        Assert.Same(stop, await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(5))));
    }

    private static (int Beacon, int Sync) FreePorts()
    {
        var tcp = new TcpListener(System.Net.IPAddress.Loopback, 0);
        tcp.Start();
        var syncPort = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();

        using var udp = new UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var beaconPort = ((System.Net.IPEndPoint)udp.Client.LocalEndPoint!).Port;
        return (beaconPort, syncPort);
    }

    private static async Task<JsonObject> ExchangeAsync(int port, JsonObject request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);
        await using var stream = client.GetStream();
        var line = new LineChannelForTests(stream);
        await line.WriteAsync(request);
        return await line.ReadAsync();
    }

    private sealed class LineChannelForTests(Stream stream)
    {
        private readonly StreamReader _reader = new(stream, new UTF8Encoding(false), false, 4096, leaveOpen: true);

        public async Task WriteAsync(JsonObject message)
        {
            var bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
            await stream.WriteAsync(bytes);
            await stream.FlushAsync();
        }

        public async Task<JsonObject> ReadAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var text = await _reader.ReadLineAsync(timeout.Token) ?? throw new IOException("закрыто");
            return (JsonObject)JsonNode.Parse(text)!;
        }
    }
}
