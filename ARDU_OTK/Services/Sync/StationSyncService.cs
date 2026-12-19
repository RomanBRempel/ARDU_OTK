using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Esc;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Services.Sync;

/// <summary>Соседняя станция, какой её видит эта.</summary>
public sealed record SyncPeer(
    string Node,
    IPEndPoint Endpoint,
    DateTimeOffset LastSeenUtc,
    DateTimeOffset? LastSyncUtc,
    string? LastError);

/// <summary>
/// Тестер в Wi‑Fi, каким он сам себя описал в последнем сигнале. Сведения не
/// подписаны и служат только списку: всё, что станция делает с тестером, идёт
/// по <see cref="ARDU_OTK.Services.Tester.TesterNetLink"/> с подписью.
/// </summary>
public sealed record NetworkTester(
    string Mac,
    string Name,
    string Firmware,
    IPEndPoint Control,
    int Queue,
    string? ReferenceId,
    string? ReferenceName,
    DateTimeOffset LastSeenUtc,
    ARDU_OTK.Services.Tester.TesterCheck? Check = null,
    string MasterId = "",
    string MasterName = "",
    string? ServiceHash = null,
    int? ServiceCount = null,
    string? Mode = null,
    long ModeSetAtUnixMs = 0,
    string? EscId = null)
{
    // Mode: режим тестера (TesterModes); null — прошивка без режимов.
    // EscId: ключ редакции настроек AM32 на тестере ("" — набора нет); null —
    // прошивка набора не знает, станция его не шлёт.
    /// <summary>Тестер пропал из сети: не слышно втрое дольше такта его сигналов.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(35);

    public bool Online => DateTimeOffset.UtcNow - LastSeenUtc < Lifetime;

    public string DisplayName => Name.Length > 0 ? Name : Mac;
}

/// <summary>Состояние обмена для экрана настроек.</summary>
public enum SyncState
{
    /// <summary>Обмен выключен в настройках.</summary>
    Disabled,

    /// <summary>Стенд не в сети ОТК: подписать и проверить отметки нечем.</summary>
    NoNetwork,

    /// <summary>Порт обмена занят другой программой или вторым экземпляром.</summary>
    PortBusy,

    /// <summary>Работает.</summary>
    Running,

    /// <summary>
    /// Такт обмена упал на неожиданной ошибке (<see cref="StationSyncService.LastError"/>);
    /// служба жива и повторит попытку.
    /// </summary>
    Failing,
}

/// <summary>
/// Обмен отметками предпроверки со станциями в локальной сети и приём
/// отметок от тестеров по Wi‑Fi. Ведущего нет (см. <see cref="PrecheckSync"/>).
/// </summary>
/// <remarks>
/// Служба запускается один раз при старте приложения и сама следит за
/// настройкой «обмен включён» и за ключом сети: включить обмен или войти в
/// сеть можно на ходу, без перезапуска.
/// </remarks>
public sealed class StationSyncService : IAsyncDisposable
{
    private static readonly TimeSpan BeaconInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ConfigInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PeerLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinSyncGap = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PeriodicSync = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(30);

    private readonly SqliteCalibrationStore _store;
    private readonly Action _recordsAdded;
    private readonly int _beaconPort;
    private readonly int _syncPort;
    private readonly ConcurrentDictionary<string, PeerState> _peers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, NetworkTester> _testers = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _stop = new();
    private Task? _main;

    private string _node = string.Empty;
    private Session? _session;
    private volatile SyncState _state = SyncState.Disabled;
    private volatile string _digest = string.Empty;

    /// <param name="recordsAdded">В реестр легли отметки от соседей или от тестера по Wi‑Fi.</param>
    /// <param name="beaconPort">UDP-порт маяков. Не штатный — только в тестах, рядом с рабочей станцией.</param>
    /// <param name="syncPort">TCP-порт обмена.</param>
    public StationSyncService(
        SqliteCalibrationStore store,
        Action recordsAdded,
        int beaconPort = PrecheckSync.BeaconPort,
        int syncPort = PrecheckSync.SyncPort)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _recordsAdded = recordsAdded ?? throw new ArgumentNullException(nameof(recordsAdded));
        _beaconPort = beaconPort;
        _syncPort = syncPort;
    }

    /// <summary>Состояние или соседи изменились. Приходит из фонового потока.</summary>
    /// <summary>Справочник мастеров пополнился с соседней станции. Приходит из фонового потока.</summary>
    public event EventHandler? MastersChanged;

    /// <summary>Справочник сервисных бортов пополнился с соседней станции. Приходит из фонового потока.</summary>
    public event EventHandler? ServiceBoardsChanged;

    /// <summary>От соседа пришла более новая редакция настроек регуляторов AM32.</summary>
    public event EventHandler? EscSettingsChanged;

    public event EventHandler? StatusChanged;

    public SyncState State => _state;

    /// <summary>Причина состояния <see cref="SyncState.Failing"/>; иначе <c>null</c>.</summary>
    public string? LastError => _lastError;

    private volatile string? _lastError;

    public IReadOnlyList<SyncPeer> Peers =>
        _peers.Values
            .Where(p => DateTimeOffset.UtcNow - p.LastSeenUtc < PeerLifetime)
            .Select(p => new SyncPeer(p.Node, p.Endpoint, p.LastSeenUtc, p.LastSyncUtc, p.LastError))
            .OrderBy(p => p.Endpoint.ToString(), StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Тестеры, которых станция слышала с запуска, — и пропавшие тоже: их
    /// показывают как «не в сети», чтобы было видно, что тестер замолчал.
    /// </summary>
    public IReadOnlyList<NetworkTester> Testers =>
        _testers.Values.OrderBy(t => t.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>Тестер появился или его сведения изменились. Приходит из фонового потока.</summary>
    public event EventHandler? TestersChanged;

    public void Start() => _main ??= Task.Run(() => RunAsync(_stop.Token));

    /// <summary>
    /// В реестре что-то изменилось (своя отметка, настройка): разослать маяк
    /// и перечитать настройки сейчас, не дожидаясь очередного такта.
    /// </summary>
    public void Nudge() => _wake.Release();

    /// <remarks>
    /// 🔴 Цикл не имеет права умереть. Он крутится в фоне, и исключение,
    /// вылетевшее из него, никто не наблюдает: обмен молча останавливался до
    /// перезапуска, а экран настроек продолжал показывать «Обмен работает».
    /// Неожиданная ошибка — в состояние <see cref="SyncState.Failing"/> и
    /// повтор через паузу; выход — только по остановке службы.
    /// </remarks>
    private async Task RunAsync(CancellationToken ct)
    {
        var configCheckedUtc = DateTimeOffset.MinValue;

        while (!ct.IsCancellationRequested)
        {
            var wait = BeaconInterval;
            try
            {
                // Узел — внутри такта: реестр, недоступный при запуске, не должен
                // убивать службу навсегда.
                if (_node.Length == 0)
                {
                    _node = await _store.GetNodeIdAsync(ct).ConfigureAwait(false);
                }

                if (DateTimeOffset.UtcNow - configCheckedUtc >= ConfigInterval || _session is null)
                {
                    configCheckedUtc = DateTimeOffset.UtcNow;
                    await ApplyConfigAsync(ct).ConfigureAwait(false);
                }

                if (_session is { } session)
                {
                    _digest = PrecheckSync.Digest(
                        await _store.GetPrecheckVectorAsync(ct).ConfigureAwait(false),
                        await _store.ListMastersAsync(ct).ConfigureAwait(false),
                        (await _store.ListServiceBoardsAsync(ct).ConfigureAwait(false)).Where(static b => b.IsSigned),
                        await _store.GetEscSettingsAsync(ct).ConfigureAwait(false));
                    await SendBeaconAsync(session, null, reply: false).ConfigureAwait(false);
                    ScheduleSyncs(session);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or IOException or CalibrationStoreException)
            {
                // Сеть или реестр временно недоступны: следующий такт попробует снова.
            }
            catch (Exception ex)
            {
                // Любая неожиданность — в статус, а не наверх: служба живёт дальше.
                // Настройка перечитывается заново: сессия могла остаться в
                // состоянии, о котором цикл больше ничего не знает.
                _lastError = "Обмен отметками: " + ex.Message;
                SetState(SyncState.Failing, force: true);
                configCheckedUtc = DateTimeOffset.MinValue;
                wait = RetryAfterFailure;
            }

            try
            {
                if (await _wake.WaitAsync(wait, ct).ConfigureAwait(false))
                {
                    configCheckedUtc = DateTimeOffset.MinValue;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await StopSessionAsync().ConfigureAwait(false);
    }

    private async Task ApplyConfigAsync(CancellationToken ct)
    {
        var enabled = await _store.GetSyncEnabledAsync(ct).ConfigureAwait(false);
        var network = await _store.GetNetworkStateAsync(ct).ConfigureAwait(false);
        var key = enabled ? PrecheckSignature.DeriveKey(network.NetworkCode) : null;

        var wanted = !enabled ? SyncState.Disabled : key is null ? SyncState.NoNetwork : SyncState.Running;
        if (wanted != SyncState.Running)
        {
            await StopSessionAsync().ConfigureAwait(false);
            SetState(wanted);
            return;
        }

        var tag = PrecheckSync.NetworkTag(key!);
        if (_session is { } current && current.Tag == tag)
        {
            // Сессия цела — после сбоя такта обмен снова объявляется работающим.
            SetState(SyncState.Running);
            return;
        }

        // Сменился код сети: прежние соседи из другой сети.
        await StopSessionAsync().ConfigureAwait(false);
        _peers.Clear();

        try
        {
            _session = Session.Open(key!, tag, _beaconPort, _syncPort);
        }
        catch (SocketException)
        {
            SetState(SyncState.PortBusy);
            return;
        }

        _ = Task.Run(() => ReceiveBeaconsAsync(_session, _session.Cancel.Token));
        _ = Task.Run(() => AcceptAsync(_session, _session.Cancel.Token));
        SetState(SyncState.Running);
    }

    private async Task StopSessionAsync()
    {
        if (_session is not { } session)
        {
            return;
        }

        _session = null;
        await session.DisposeAsync().ConfigureAwait(false);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetState(SyncState state, bool force = false)
    {
        if (state != SyncState.Failing)
        {
            _lastError = null;
        }

        if (_state != state || force)
        {
            _state = state;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // --- Маяки --------------------------------------------------------------

    private async Task SendBeaconAsync(Session session, IPEndPoint? to, bool reply)
    {
        var beacon = PrecheckSync.Beacon(session.Tag, _node, _syncPort, _digest);
        if (reply)
        {
            beacon["reply"] = true;
        }

        var bytes = Encoding.UTF8.GetBytes(beacon.ToJsonString());
        var targets = to is null ? BroadcastTargets(_beaconPort) : [to];
        foreach (var target in targets)
        {
            try
            {
                await session.Udp.SendAsync(bytes, target).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                // Интерфейс пропал или широковещание на нём запрещено.
            }
        }
    }

    /// <summary>
    /// Широковещательные адреса всех поднятых IPv4-интерфейсов. Одного
    /// 255.255.255.255 мало: Windows отправляет его только через интерфейс
    /// маршрута по умолчанию, и станция с двумя сетевыми картами не видела бы
    /// цеховую сеть.
    /// </summary>
    private static List<IPEndPoint> BroadcastTargets(int beaconPort)
    {
        var targets = new List<IPEndPoint> { new(IPAddress.Broadcast, beaconPort) };
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null)
                {
                    continue;
                }

                var address = unicast.Address.GetAddressBytes();
                var mask = unicast.IPv4Mask.GetAddressBytes();
                var broadcast = new byte[4];
                for (var i = 0; i < 4; i++)
                {
                    broadcast[i] = (byte)(address[i] | ~mask[i]);
                }

                var endpoint = new IPEndPoint(new IPAddress(broadcast), beaconPort);
                if (!targets.Contains(endpoint))
                {
                    targets.Add(endpoint);
                }
            }
        }

        return targets;
    }

    private async Task ReceiveBeaconsAsync(Session session, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try
            {
                packet = await session.Udp.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                // ICMP «порт недоступен» на прошлую отправку: на приём не влияет.
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                await HandleBeaconAsync(session, packet).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                // Чужой пакет на нашем порту.
            }
        }
    }

    private async Task HandleBeaconAsync(Session session, UdpReceiveResult packet)
    {
        if (packet.Buffer.Length > 2048 || JsonNode.Parse(packet.Buffer) is not JsonObject message)
        {
            return;
        }

        if (Str(message, "tag") != session.Tag)
        {
            return;
        }

        switch (Str(message, "op"))
        {
            case "probe":
                // Тестер ищет станцию и заодно сообщает о себе: ответ ему лично.
                RememberTester(message, packet.RemoteEndPoint.Address);
                await SendBeaconAsync(session, packet.RemoteEndPoint, reply: true).ConfigureAwait(false);
                return;

            case "beacon":
                break;

            default:
                return;
        }

        var node = Str(message, "node");
        if (node.Length == 0 || node == _node)
        {
            return;
        }

        var port = message["port"] is JsonValue p && p.TryGetValue<int>(out var value) && value is > 0 and < 65536
            ? value
            : PrecheckSync.SyncPort;
        var endpoint = new IPEndPoint(packet.RemoteEndPoint.Address, port);
        var isNew = !_peers.ContainsKey(node);
        var peer = _peers.AddOrUpdate(
            node,
            _ => new PeerState(node, endpoint),
            (_, existing) => existing.Endpoint.Equals(endpoint) ? existing : new PeerState(node, endpoint));
        peer.LastSeenUtc = DateTimeOffset.UtcNow;
        peer.Digest = Str(message, "digest");

        // Ответ на широковещательный маяк — лично отправителю. Станция без
        // правила брандмауэра чужих широковещательных маяков не слышит, но
        // ответ на свой собственный Windows ей пропускает: так она узнаёт
        // соседей и сама звонит им.
        if (message["reply"] is null && DateTimeOffset.UtcNow - peer.LastReplyUtc >= BeaconInterval)
        {
            peer.LastReplyUtc = DateTimeOffset.UtcNow;
            await SendBeaconAsync(session, packet.RemoteEndPoint, reply: true).ConfigureAwait(false);
        }

        if (isNew)
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        if (peer.Digest != _digest)
        {
            ScheduleSync(session, peer);
        }
    }

    // --- Обмен записями -----------------------------------------------------

    private void RememberTester(JsonObject message, IPAddress address)
    {
        var mac = Str(message, "mac");
        // Прошивка 0.18 о себе не сообщала: такой тестер в список не попадает,
        // и управлять им по сети нельзя, пока его не обновят по кабелю.
        if (mac.Length == 0
            || message["ctl"] is not JsonValue ctl
            || !ctl.TryGetValue<int>(out var port)
            || port is <= 0 or >= 65536)
        {
            return;
        }

        var tester = new NetworkTester(
            mac,
            Str(message, "name"),
            Str(message, "fw"),
            new IPEndPoint(address, port),
            message["queue"] is JsonValue q && q.TryGetValue<int>(out var queue) ? queue : 0,
            Str(message, "refId") is { Length: > 0 } refId ? refId : null,
            Str(message, "refName") is { Length: > 0 } refName ? refName : null,
            DateTimeOffset.UtcNow,
            ARDU_OTK.Services.Tester.TesterCheck.Parse(message["check"]),
            Str(message, "masterId"),
            Str(message, "masterName"),
            // Прошивка без сервисной проверки поля не шлёт: null — список ей не нужен.
            message["svc"] is JsonValue svc && svc.TryGetValue<string>(out var svcHash) ? svcHash : null,
            message["svcCount"] is JsonValue svcCount && svcCount.TryGetValue<int>(out var serviceCount) ? serviceCount : null,
            // Режим тестера: нет поля — прошивка без режимов, станция её не переключает.
            Str(message, "mode") is { Length: > 0 } testerMode ? testerMode : null,
            message["modeAt"] is JsonValue modeAt && modeAt.TryGetValue<long>(out var modeSetAt) ? modeSetAt : 0,
            message["escId"] is JsonValue escId && escId.TryGetValue<string>(out var escSettingsId) ? escSettingsId : null);

        var changed = true;
        _testers.AddOrUpdate(
            mac,
            tester,
            (_, old) =>
            {
                changed = old with { LastSeenUtc = tester.LastSeenUtc } != tester || !old.Online;
                return tester;
            });

        if (changed)
        {
            TestersChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ScheduleSyncs(Session session)
    {
        foreach (var peer in _peers.Values)
        {
            if (DateTimeOffset.UtcNow - peer.LastSeenUtc >= PeerLifetime)
            {
                _peers.TryRemove(peer.Node, out _);
                StatusChanged?.Invoke(this, EventArgs.Empty);
                continue;
            }

            if (peer.Digest != _digest || DateTimeOffset.UtcNow - (peer.LastSyncUtc ?? DateTimeOffset.MinValue) >= PeriodicSync)
            {
                ScheduleSync(session, peer);
            }
        }
    }

    private void ScheduleSync(Session session, PeerState peer)
    {
        if (DateTimeOffset.UtcNow - peer.LastAttemptUtc < MinSyncGap || Interlocked.Exchange(ref peer.Busy, 1) == 1)
        {
            return;
        }

        peer.LastAttemptUtc = DateTimeOffset.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                var more = await SyncWithAsync(session, peer).ConfigureAwait(false);
                peer.LastSyncUtc = DateTimeOffset.UtcNow;
                peer.LastError = null;
                if (more)
                {
                    peer.LastAttemptUtc = DateTimeOffset.MinValue;
                    Nudge();
                }
            }
            catch (Exception ex) when (ex is SocketException or IOException or JsonException or OperationCanceledException or InvalidDataException)
            {
                peer.LastError = ex is OperationCanceledException ? "нет ответа" : ex.Message;
            }
            finally
            {
                Interlocked.Exchange(ref peer.Busy, 0);
                StatusChanged?.Invoke(this, EventArgs.Empty);
            }
        });
    }

    /// <summary>
    /// Справочник мастеров для соседа — целиком: он маленький, а сравнить
    /// редакции по одной дешевле, чем вести для него свой вектор.
    /// </summary>
    private async Task<JsonArray> MastersJsonAsync(CancellationToken ct)
    {
        var array = new JsonArray();
        foreach (var master in await _store.ListMastersAsync(ct).ConfigureAwait(false))
        {
            if (master.IsSigned)
            {
                array.Add(master.ToJson());
            }
        }

        return array;
    }

    /// <summary>Справочник сервисных бортов для соседа — целиком, как мастера.</summary>
    private async Task<JsonArray> ServiceBoardsJsonAsync(CancellationToken ct)
    {
        var array = new JsonArray();
        foreach (var board in await _store.ListServiceBoardsAsync(ct).ConfigureAwait(false))
        {
            if (board.IsSigned)
            {
                array.Add(board.ToJson());
            }
        }

        return array;
    }

    /// <summary>
    /// Принимает редакции сервисных бортов соседа: подписанные сетью и более
    /// новые. Станция прежнего выпуска поля не шлёт — принимать нечего.
    /// </summary>
    private async Task AcceptServiceBoardsAsync(Session session, JsonArray? boards, CancellationToken ct)
    {
        if (boards is null || boards.Count == 0)
        {
            return;
        }

        var incoming = boards.Select(ServiceBoardRecord.FromJson).OfType<ServiceBoardRecord>().ToList();
        if (await _store.MergeServiceBoardsAsync(incoming, session.Key, ct).ConfigureAwait(false) > 0)
        {
            ServiceBoardsChanged?.Invoke(this, EventArgs.Empty);
            Nudge();
        }
    }

    /// <summary>Действующие настройки регуляторов AM32 для соседа; нет или не подписаны — <c>null</c>.</summary>
    private async Task<JsonNode?> EscSettingsJsonAsync(CancellationToken ct) =>
        await _store.GetEscSettingsAsync(ct).ConfigureAwait(false) is { IsSigned: true } record ? record.ToJson() : null;

    /// <summary>
    /// Принимает настройки регуляторов AM32 соседа: подписанные сетью и более
    /// новые. Станция прежнего выпуска поля не шлёт — принимать нечего.
    /// </summary>
    private async Task AcceptEscSettingsAsync(Session session, JsonNode? node, CancellationToken ct)
    {
        if (EscSettingsRecord.FromJson(node) is not { } incoming)
        {
            return;
        }

        if (await _store.MergeEscSettingsAsync(incoming, session.Key, ct).ConfigureAwait(false))
        {
            EscSettingsChanged?.Invoke(this, EventArgs.Empty);
            Nudge();
        }
    }

    /// <summary>Принимает редакции мастеров соседа: подписанные сетью и более новые.</summary>
    private async Task AcceptMastersAsync(Session session, JsonArray? masters, CancellationToken ct)
    {
        if (masters is null || masters.Count == 0)
        {
            return;
        }

        var incoming = masters.Select(MasterRecord.FromJson).OfType<MasterRecord>().ToList();
        if (await _store.MergeMastersAsync(incoming, session.Key, ct).ConfigureAwait(false) > 0)
        {
            MastersChanged?.Invoke(this, EventArgs.Empty);
            Nudge();
        }
    }

    /// <summary>Один двусторонний обмен с соседом. <c>true</c> — остались записи на следующий раз.</summary>
    private async Task<bool> SyncWithAsync(Session session, PeerState peer)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Cancel.Token);
        timeout.CancelAfter(IoTimeout * 3);
        var ct = timeout.Token;

        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(peer.Endpoint, ct).ConfigureAwait(false);
        await using var stream = client.GetStream();
        var line = new LineChannel(stream);

        var mine = await _store.GetPrecheckVectorAsync(ct).ConfigureAwait(false);
        await line.WriteAsync(new JsonObject
        {
            ["op"] = "sync",
            ["tag"] = session.Tag,
            ["node"] = _node,
            ["vector"] = PrecheckSync.ToJson(mine),
            ["masters"] = await MastersJsonAsync(ct).ConfigureAwait(false),
            ["serviceBoards"] = await ServiceBoardsJsonAsync(ct).ConfigureAwait(false),
            ["escSettings"] = await EscSettingsJsonAsync(ct).ConfigureAwait(false),
        }, ct).ConfigureAwait(false);

        var answer = await line.ReadAsync(ct).ConfigureAwait(false);
        await AcceptMastersAsync(session, answer["masters"] as JsonArray, ct).ConfigureAwait(false);
        await AcceptServiceBoardsAsync(session, answer["serviceBoards"] as JsonArray, ct).ConfigureAwait(false);
        await AcceptEscSettingsAsync(session, answer["escSettings"], ct).ConfigureAwait(false);
        var theirs = PrecheckSync.ReadVector(answer["vector"]);
        var added = await AcceptReplicatedAsync(session, answer["records"] as JsonArray, ct).ConfigureAwait(false);
        var moreFromThem = answer["more"]?.GetValue<bool>() == true;

        var (records, moreFromUs) = await CollectMissingAsync(mine, theirs, ct).ConfigureAwait(false);
        await line.WriteAsync(new JsonObject { ["op"] = "records", ["records"] = records }, ct).ConfigureAwait(false);
        await line.ReadAsync(ct).ConfigureAwait(false);

        if (added > 0)
        {
            _recordsAdded();
        }

        return moreFromThem || moreFromUs;
    }

    private async Task AcceptAsync(Session session, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await session.Listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        await ServeAsync(session, client, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is SocketException or IOException or JsonException or OperationCanceledException or InvalidDataException or InvalidOperationException)
                    {
                        // Сосед оборвал обмен — он повторит его сам.
                    }
                }
            });
        }
    }

    private async Task ServeAsync(Session session, TcpClient client, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(IoTimeout * 3);
        ct = timeout.Token;

        await using var stream = client.GetStream();
        var line = new LineChannel(stream);
        var request = await line.ReadAsync(ct).ConfigureAwait(false);

        if (Str(request, "tag") != session.Tag)
        {
            await line.WriteAsync(new JsonObject { ["ok"] = false, ["error"] = "чужая сеть" }, ct).ConfigureAwait(false);
            return;
        }

        switch (Str(request, "op"))
        {
            case "sync":
            {
                var theirs = PrecheckSync.ReadVector(request["vector"]);
                await AcceptMastersAsync(session, request["masters"] as JsonArray, ct).ConfigureAwait(false);
                await AcceptServiceBoardsAsync(session, request["serviceBoards"] as JsonArray, ct).ConfigureAwait(false);
                await AcceptEscSettingsAsync(session, request["escSettings"], ct).ConfigureAwait(false);
                var mine = await _store.GetPrecheckVectorAsync(ct).ConfigureAwait(false);
                var (records, more) = await CollectMissingAsync(mine, theirs, ct).ConfigureAwait(false);
                await line.WriteAsync(new JsonObject
                {
                    ["op"] = "sync",
                    ["node"] = _node,
                    ["vector"] = PrecheckSync.ToJson(mine),
                    ["records"] = records,
                    ["more"] = more,
                    ["masters"] = await MastersJsonAsync(ct).ConfigureAwait(false),
                    ["serviceBoards"] = await ServiceBoardsJsonAsync(ct).ConfigureAwait(false),
                    ["escSettings"] = await EscSettingsJsonAsync(ct).ConfigureAwait(false),
                }, ct).ConfigureAwait(false);

                var incoming = await line.ReadAsync(ct).ConfigureAwait(false);
                var added = await AcceptReplicatedAsync(session, incoming["records"] as JsonArray, ct).ConfigureAwait(false);
                await line.WriteAsync(new JsonObject { ["ok"] = true, ["added"] = added }, ct).ConfigureAwait(false);
                if (added > 0)
                {
                    _recordsAdded();
                    Nudge();
                }

                return;
            }

            case "push":
            {
                // Отметка тестера по Wi‑Fi: станция становится её источником.
                var record = PrecheckSync.ReadRecord(request["record"]);
                if (record is null || record.Source != PrecheckSources.Esp32 || !PrecheckSync.IsAcceptable(record, session.Key))
                {
                    await line.WriteAsync(new JsonObject { ["ok"] = false, ["error"] = "подпись не сошлась" }, ct).ConfigureAwait(false);
                    return;
                }

                var (_, added) = await _store.AddPrecheckAsync(record with { OriginNode = string.Empty, OriginSeq = 0 }, ct).ConfigureAwait(false);

                // Подтверждается и повтор: тестер вычёркивает отметку, только
                // получив «принято», и без ответа слал бы её бесконечно.
                await line.WriteAsync(new JsonObject { ["ok"] = true, ["unixMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, ct).ConfigureAwait(false);
                if (added)
                {
                    _recordsAdded();
                    Nudge();
                }

                return;
            }

            default:
                await line.WriteAsync(new JsonObject { ["ok"] = false, ["error"] = "неизвестная операция" }, ct).ConfigureAwait(false);
                return;
        }
    }

    private async Task<(JsonArray Records, bool More)> CollectMissingAsync(
        IReadOnlyDictionary<string, long> mine,
        IReadOnlyDictionary<string, long> theirs,
        CancellationToken ct)
    {
        var records = new JsonArray();
        var budget = PrecheckSync.BatchSize;
        var more = false;

        foreach (var (origin, after) in PrecheckSync.Missing(mine, theirs))
        {
            if (budget == 0)
            {
                more = true;
                break;
            }

            var batch = await _store.ListPrechecksAfterAsync(origin, after, budget + 1, ct).ConfigureAwait(false);
            if (batch.Count > budget)
            {
                more = true;
            }

            foreach (var record in batch.Take(budget))
            {
                records.Add(PrecheckSync.ToJson(record, withOrigin: true));
                budget--;
            }
        }

        return (records, more);
    }

    private async Task<int> AcceptReplicatedAsync(Session session, JsonArray? records, CancellationToken ct)
    {
        if (records is null)
        {
            return 0;
        }

        var added = 0;
        foreach (var node in records)
        {
            // 🔴 Подпись проверяется у каждой записи, откуда бы она ни пришла:
            // сосед — лишь посредник, и отметку «борт годен» может прислать
            // кто угодно в сети цеха.
            if (PrecheckSync.ReadRecord(node) is { OriginNode.Length: > 0, OriginSeq: > 0 } record
                && PrecheckSync.IsAcceptable(record, session.Key)
                && await _store.AddReplicatedPrecheckAsync(record, ct).ConfigureAwait(false))
            {
                added++;
            }
        }

        return added;
    }

    private static string Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _wake.Release();
        if (_main is not null)
        {
            try
            {
                await _main.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Остановка при выходе: исход не важен.
            }
        }

        _stop.Dispose();
        _wake.Dispose();
    }

    private sealed class PeerState(string node, IPEndPoint endpoint)
    {
        public int Busy;

        public string Node { get; } = node;

        public IPEndPoint Endpoint { get; } = endpoint;

        public DateTimeOffset LastSeenUtc { get; set; }

        public DateTimeOffset LastReplyUtc { get; set; } = DateTimeOffset.MinValue;

        public DateTimeOffset LastAttemptUtc { get; set; } = DateTimeOffset.MinValue;

        public DateTimeOffset? LastSyncUtc { get; set; }

        public string? LastError { get; set; }

        public string Digest { get; set; } = string.Empty;
    }

    /// <summary>Сокеты обмена для одного ключа сети.</summary>
    private sealed class Session : IAsyncDisposable
    {
        private Session(byte[] key, string tag, UdpClient udp, TcpListener listener)
        {
            Key = key;
            Tag = tag;
            Udp = udp;
            Listener = listener;
        }

        public byte[] Key { get; }

        public string Tag { get; }

        public UdpClient Udp { get; }

        public TcpListener Listener { get; }

        public CancellationTokenSource Cancel { get; } = new();

        /// <exception cref="SocketException">Порт занят.</exception>
        public static Session Open(byte[] key, string tag, int beaconPort, int syncPort)
        {
            var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
            try
            {
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, beaconPort));

                var listener = new TcpListener(IPAddress.Any, syncPort);
                listener.Start();
                return new Session(key, tag, udp, listener);
            }
            catch
            {
                udp.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Cancel.CancelAsync().ConfigureAwait(false);
            Listener.Stop();
            Udp.Dispose();
            Cancel.Dispose();
        }
    }
}

/// <summary>Строки JSON по TCP, UTF-8, по одной на сообщение.</summary>
internal sealed class LineChannel(Stream stream)
{
    private readonly Stream _stream = stream;
    private readonly byte[] _buffer = new byte[64 * 1024];
    private readonly MemoryStream _pending = new();
    private int _start;
    private int _end;

    public async Task WriteAsync(JsonObject message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
        await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <exception cref="InvalidDataException">Строка слишком длинная или не объект JSON.</exception>
    public async Task<JsonObject> ReadAsync(CancellationToken ct)
    {
        _pending.SetLength(0);
        while (true)
        {
            if (_start == _end)
            {
                _start = 0;
                _end = await _stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                if (_end == 0)
                {
                    throw new IOException("Соединение закрыто.");
                }
            }

            var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            var stop = newline < 0 ? _end : newline;
            _pending.Write(_buffer, _start, stop - _start);
            _start = newline < 0 ? _end : newline + 1;

            if (_pending.Length > PrecheckSync.MaxLineBytes)
            {
                throw new InvalidDataException("Слишком длинное сообщение обмена.");
            }

            if (newline >= 0)
            {
                return JsonNode.Parse(_pending.GetBuffer().AsSpan(0, (int)_pending.Length)) as JsonObject
                    ?? throw new InvalidDataException("Сообщение обмена — не объект.");
            }
        }
    }
}
