using System.Net.Http;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Services.Erp;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Erp;
using ARDU_OTK.Shared.Esc;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Services.Tester;

/// <summary>Прошивка тестера из проверенного выпуска <c>tester-v*</c> (<see cref="TesterFirmwareFeed"/>).</summary>
/// <param name="Version">Версия прошивки — версия её выпуска, своя, не версия ARDU_OTK.</param>
/// <param name="Path">Файл образа приложения ESP32-S3.</param>
/// <param name="Flash">Полный образ для записи через встроенный загрузчик: адрес → файл.</param>
/// <param name="Esptool">esptool.exe из установки; <c>null</c> — его нет.</param>
public sealed record TesterFirmware(
    string Version,
    string Path,
    IReadOnlyList<(uint Offset, string Path)> Flash,
    string? Esptool)
{
    /// <summary>Можно прошить тестер с нуля, без его участия.</summary>
    public bool CanFlashFromScratch => Esptool is not null && Flash.Count > 0;
}

/// <summary>Где тестер: на COM-порту или в сети.</summary>
public sealed record TesterTarget
{
    private TesterTarget(string? portName, IPEndPoint? endpoint, string? mac)
    {
        PortName = portName;
        Endpoint = endpoint;
        Mac = mac;
    }

    /// <summary>COM-порт; <c>null</c> — тестер в сети.</summary>
    public string? PortName { get; }

    /// <summary>Адрес команд тестера в сети; <c>null</c> — тестер на кабеле.</summary>
    public IPEndPoint? Endpoint { get; }

    /// <summary>MAC тестера в сети: по адресу может оказаться другой.</summary>
    public string? Mac { get; }

    public bool IsNetwork => Endpoint is not null;

    public static TesterTarget Usb(string portName) =>
        new(string.IsNullOrWhiteSpace(portName) ? throw new ArgumentException("Нужен COM-порт.", nameof(portName)) : portName, null, null);

    public static TesterTarget Network(IPEndPoint endpoint, string mac) =>
        new(null, endpoint ?? throw new ArgumentNullException(nameof(endpoint)), mac);

    public override string ToString() => PortName ?? Endpoint!.Address.ToString();
}

/// <summary>Что поменять в тестере. <c>null</c> — оставить как есть.</summary>
/// <param name="Reference">Эталон.</param>
/// <param name="Transport">Канал отметок.</param>
/// <param name="Name">Имя; пустая строка — стереть.</param>
/// <param name="Master">Мастер; <see cref="MasterAssignment.None"/> — открепить.</param>
public sealed record TesterChanges(
    CalibrationReference? Reference = null,
    TesterTransport? Transport = null,
    string? Name = null,
    MasterAssignment? Master = null);

/// <summary>За каким мастером закрепить тестер; <see cref="Master"/> = <c>null</c> — ни за каким.</summary>
public sealed record MasterAssignment(MasterRecord? Master)
{
    public static MasterAssignment None { get; } = new((MasterRecord?)null);
}

/// <summary>Итог приёма отметок с тестера.</summary>
/// <param name="Accepted">Принято новых.</param>
/// <param name="Duplicates">Уже были в реестре (подтверждение прошлой выдачи потерялось).</param>
/// <param name="Rejected">Отброшено: подпись не сошлась или запись не от тестера.</param>
public sealed record TesterCollectReport(int Accepted, int Duplicates, int Rejected);

/// <summary>
/// Работа станции с тестером ESP32: настройка, приём отметок, обновление прошивки.
/// </summary>
/// <remarks>
/// Каждое действие открывает порт и закрывает его по завершении: тестер
/// подключают к станции ненадолго, и держать порт открытым значит мешать
/// монитору порта и прошивальщику, если ими пользуются параллельно.
/// </remarks>
public sealed class TesterService
{
    /// <summary>Каталог esptool внутри установки ARDU_OTK.</summary>
    public const string EsptoolFolder = "Tester";

    public const string FirmwareImage = "esp32-tester.bin";

    public const string FirmwareManifest = "esp32-tester.json";

    private readonly SqliteCalibrationStore _store;
    private readonly string? _dataRoot;
    private readonly HttpClient _erpHttp;

    /// <param name="dataRoot">
    /// Каталог данных станции: туда скачиваются выпуски прошивки тестера.
    /// <c>null</c> — прошивки у станции нет.
    /// </param>
    /// <param name="erpHttp">HTTP для запроса токена тестера у ERP; <c>null</c> — общий клиент выгрузки.</param>
    public TesterService(SqliteCalibrationStore store, string? dataRoot = null, HttpClient? erpHttp = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _dataRoot = dataRoot;
        _erpHttp = erpHttp ?? ErpExportService.Http;
    }

    /// <summary>Прошивка, которую станция ставит тестерам: новейшая из скачанных и проверенных.</summary>
    public TesterFirmware? FindFirmware() =>
        _dataRoot is null
            ? null
            : TesterFirmwareFeed.FindDownloaded(Path.Combine(_dataRoot, TesterFirmwareFeed.DownloadsFolder), FindEsptool());

    /// <summary>
    /// Ищет на GitHub отдельный выпуск прошивки новее той, что есть у станции,
    /// и скачивает его. Возвращает версию скачанной; <c>null</c> — новее нет.
    /// </summary>
    public async Task<string?> CheckFirmwareReleaseAsync(CancellationToken ct = default)
    {
        if (_dataRoot is null)
        {
            return null;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ARDU_OTK");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return await TesterFirmwareFeed.DownloadNewerAsync(
            http,
            Path.Combine(_dataRoot, TesterFirmwareFeed.DownloadsFolder),
            FindFirmware()?.Version,
            ct).ConfigureAwait(false);
    }

    /// <summary>Строка журнала тестера во время любого действия. Приходит из фонового потока.</summary>
    public event EventHandler<string>? LogLine;

    /// <summary>
    /// esptool из этой установки — для прошивки тестера с нуля; <c>null</c> —
    /// сборка без него (локальная, разработческая).
    /// </summary>
    public static string? FindEsptool(string? baseDirectory = null)
    {
        var esptool = Path.Combine(baseDirectory ?? AppContext.BaseDirectory, EsptoolFolder, "esptool", "esptool.exe");
        return File.Exists(esptool) ? esptool : null;
    }

    /// <summary>Прошивка тестера отличается от той, что станция ему ставит.</summary>
    public static bool NeedsUpdate(TesterInfo info, TesterFirmware? firmware) =>
        firmware is not null && !string.Equals(info.Firmware, firmware.Version, StringComparison.Ordinal);

    /// <summary>Что тестер сообщает о себе.</summary>
    public Task<TesterInfo> InspectAsync(TesterTarget target, CancellationToken ct = default) =>
        WithClientAsync(target, (client, c) => HelloAsync(client, c), ct);

    /// <summary>
    /// Меняет в тестере то, что задано в <paramref name="changes"/>, и сверяет часы.
    /// </summary>
    /// <remarks>
    /// По кабелю тестер заодно получает ключ сети — так тестер регистрируется в
    /// сети ОТК. По сети ключ не передаётся: он ушёл бы открытым текстом, а сами
    /// команды по сети тестер принимает, только если они подписаны этим ключом.
    /// </remarks>
    /// <exception cref="TesterException">Стенд не в сети, протокол не совпал или тестер отказал.</exception>
    public async Task<TesterInfo> ConfigureAsync(
        TesterTarget target,
        TesterChanges changes,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(changes);

        var key = await RequireKeyAsync(
            "Стенд не подключён к сети ОТК: ключа, которым тестер подписывает отметки, нет.", ct).ConfigureAwait(false);
        var compact = changes.Reference is null ? null : TesterReference.Build(changes.Reference);

        return await WithClientAsync(
            target,
            async (client, c) =>
            {
                var info = await HelloAsync(client, c).ConfigureAwait(false);
                EnsureProtocol(info);

                progress?.Report("время");
                await client.SyncTimeAsync(c).ConfigureAwait(false);
                if (!target.IsNetwork)
                {
                    await client.SetKeyAsync(key, c).ConfigureAwait(false);
                }

                if (changes.Name is not null)
                {
                    await client.SetNameAsync(changes.Name, c).ConfigureAwait(false);
                }

                if (changes.Master is not null)
                {
                    await client.SetMasterAsync(changes.Master.Master, c).ConfigureAwait(false);
                }

                if (changes.Transport is not null)
                {
                    await client.SetTransportAsync(changes.Transport, c).ConfigureAwait(false);
                }

                if (compact is not null)
                {
                    await client.LoadReferenceAsync(compact, progress, c).ConfigureAwait(false);
                }

                await EnsureServiceListAsync(client, info, progress, c).ConfigureAwait(false);
                await EnsureEscSettingsAsync(client, info, progress, c).ConfigureAwait(false);
                await EnsureErpAsync(client, info, target, progress, c).ConfigureAwait(false);

                // Смена мастера обнуляет время режима в тестере: режим берётся по новому мастеру.
                if (changes.Master is not null)
                {
                    info = await HelloAsync(client, c).ConfigureAwait(false);
                }

                await EnsureModeAsync(client, info, progress, c).ConfigureAwait(false);
                return await HelloAsync(client, c).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Досылает тестеру список сервисных бортов, настройки регуляторов AM32 и режим его мастера, если они
    /// отличаются от того, что знает станция. Для тестера в Wi‑Fi станция делает
    /// это сама, увидев в его сигнале другой отпечаток списка
    /// (<see cref="ARDU_OTK.Services.Sync.NetworkTester.ServiceHash"/>) или режим
    /// (<see cref="ARDU_OTK.Services.Sync.NetworkTester.Mode"/>).
    /// </summary>
    /// <returns><c>true</c> — что-то отправлено; <c>false</c> — у тестера всё как надо.</returns>
    /// <exception cref="TesterException">Стенд не в сети, протокол не совпал или тестер отказал.</exception>
    public Task<bool> SyncSettingsAsync(TesterTarget target, CancellationToken ct = default) =>
        WithClientAsync(
            target,
            async (client, c) =>
            {
                var info = await HelloAsync(client, c).ConfigureAwait(false);
                EnsureProtocol(info);
                var list = await EnsureServiceListAsync(client, info, null, c).ConfigureAwait(false);
                var esc = await EnsureEscSettingsAsync(client, info, null, c).ConfigureAwait(false);
                var erp = await EnsureErpAsync(client, info, target, null, c).ConfigureAwait(false);
                var mode = await EnsureModeAsync(client, info, null, c).ConfigureAwait(false);
                return list || esc || erp || mode;
            },
            ct);

    /// <summary>Тестер ответил на <c>hello</c> — по кабелю или по сети. Для доклада в ERP.</summary>
    public event EventHandler<TesterInfo>? Seen;

    private async Task<TesterInfo> HelloAsync(TesterClient client, CancellationToken ct, int attempts = 3)
    {
        var info = await client.HelloAsync(ct, attempts).ConfigureAwait(false);
        Seen?.Invoke(this, info);
        return info;
    }

    /// <summary>
    /// 🔴 Режим мастера доезжает до тестера при каждом сеансе с ним, как список
    /// сервисных: тестер в старом режиме проверил бы не то, что выбрал слесарь.
    /// Тестер без мастера и прошивка без режимов не переключаются.
    /// </summary>
    private async Task<bool> EnsureModeAsync(
        TesterClient client, TesterInfo info, IProgress<string>? progress, CancellationToken ct)
    {
        if (TesterModeSync.MasterKey(info.MasterId) is not { } master)
        {
            return false;
        }

        var modes = await _store.ListTesterModesAsync(ct).ConfigureAwait(false);
        if (!modes.TryGetValue(master, out var setting)
            || TesterModeSync.ModeToDeliver(setting, info.Mode, info.ModeSetAtUnixMs) is not { } mode)
        {
            return false;
        }

        progress?.Report("режим " + TesterModes.Caption(mode));
        await client.SetModeAsync(mode, setting.SetAtUtc, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Предупреждение оператору: в сети заданы настройки регуляторов AM32, а
    /// прошивка тестера их не принимает (нет признака <c>escset</c>).
    /// <c>null</c> — предупреждать не о чем.
    /// </summary>
    public static string? EscWarning(EscSettingsRecord? settings, TesterInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return settings is { IsCleared: false } && !info.SupportsEsc
            ? "тестер не проверяет регуляторы по настройкам AM32 сети: обновите прошивку тестера"
            : null;
    }

    /// <summary>Что должно стоять на тестерах: ключ редакции настроек AM32 сети, отпечаток и число полей.</summary>
    public async Task<(string Id, string Hash, int Count)> GetEscSettingsForTesterAsync(CancellationToken ct = default) =>
        EscSettingsRecord.ForTester(await _store.GetEscSettingsAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// 🔴 Настройки регуляторов AM32 доезжают до тестера при каждом сеансе с ним,
    /// как список сервисных: тестер со старым набором проверил бы регуляторы не
    /// по тем настройкам, что сейчас действуют в сети.
    /// </summary>
    private async Task<bool> EnsureEscSettingsAsync(
        TesterClient client, TesterInfo info, IProgress<string>? progress, CancellationToken ct)
    {
        var record = await _store.GetEscSettingsAsync(ct).ConfigureAwait(false);
        if (!info.SupportsEsc || info.EscSettings is null)
        {
            if (EscWarning(record, info) is { } warning)
            {
                LogLine?.Invoke(this, "[ARDU_OTK] " + info.DisplayName + ": " + warning);
                progress?.Report(warning);
            }

            return false;
        }

        var (id, hash, count) = EscSettingsRecord.ForTester(record);
        if (info.EscSettings.Id == id && info.EscSettings.Hash == hash && info.EscSettings.Count == count)
        {
            return false;
        }

        progress?.Report("настройки регуляторов AM32");
        await client.LoadEscSettingsAsync(record, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Коротко об отправке в ERP напрямую для итога настройки; <c>null</c> — сказать нечего
    /// (прошивка этого не умеет или ERP тестеру не задан).
    /// </summary>
    public static string? ErpNote(TesterInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.Erp is not { TokenSet: true } erp)
        {
            return null;
        }

        if (erp.Error.Length > 0)
        {
            return "ERP напрямую: " + erp.Error;
        }

        return erp.Active
            ? string.Create(CultureInfo.CurrentCulture, $"станций не слышно, шлёт в ERP сам (не отправлено {erp.Pending})")
            : "токен ERP есть";
    }

    /// <summary>Адрес ERP в том виде, в каком его хранит тестер; <c>null</c> — ERP не настроен или не https.</summary>
    public static string? ErpUrlForTester(ErpSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.IsConfigured || ErpClient.NormalizeBaseUrl(settings.Url) is not { } uri || uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        return uri.AbsoluteUri.TrimEnd('/');
    }

    /// <summary>
    /// Тестер, подключённый по кабелю, получает адрес ERP и свой токен (блок
    /// «Тестеры ОТК» в ERP): без станций в сети он шлёт отметки в ERP сам. Токен
    /// станция просит у ERP, только когда у тестера его нет или адрес ERP другой:
    /// каждый запрос выдаёт новый токен и отменяет прежний.
    /// </summary>
    /// <remarks>
    /// По сети токен не передаётся — ушёл бы открытым текстом, как ключ сети.
    /// Отказ ERP настройку тестера не срывает: отметки по-прежнему идут через станции.
    /// ERP у станции не настроен — тестер не трогается (токен могла дать другая станция).
    /// </remarks>
    private async Task<bool> EnsureErpAsync(
        TesterClient client, TesterInfo info, TesterTarget target, IProgress<string>? progress, CancellationToken ct)
    {
        if (target.IsNetwork || !info.SupportsErp || info.Erp is null)
        {
            return false;
        }

        var settings = await _store.GetErpSettingsAsync(ct).ConfigureAwait(false);
        if (ErpUrlForTester(settings) is not { } url || (info.Erp.TokenSet && info.Erp.Url == url))
        {
            return false;
        }

        progress?.Report("токен ERP");
        var issued = await new ErpClient(_erpHttp, settings.Url, settings.Token)
            .IssueTesterTokenAsync(info.Mac, info.Name.Length > 0 ? info.Name : null, ct).ConfigureAwait(false);
        if (!issued.Ok || string.IsNullOrWhiteSpace(issued.Value?.Token))
        {
            var warning = "тестер не получил токен ERP: " + (issued.Error ?? "ERP не выдал токен");
            LogLine?.Invoke(this, "[ARDU_OTK] " + info.DisplayName + ": " + warning);
            progress?.Report(warning);
            return false;
        }

        await client.SetErpAsync(url, issued.Value!.Token.Trim(), ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Снимает блок настроек с регулятора на линии тестера — образец для настроек AM32 сети.
    /// </summary>
    /// <remarks>
    /// Тестер не в режиме ESC переключается в него на время чтения и
    /// возвращается в прежний режим с прежним временем выбора: снятие образца —
    /// не выбор режима, и правило «новее выбор — побеждает» оно трогать не должно.
    /// Чтение отметок не создаёт и в регулятор не пишет.
    /// </remarks>
    /// <exception cref="TesterException">Прошивка без регуляторов, тестер отказал или регулятора на линии нет.</exception>
    public Task<TesterEscRead> ReadEscAsync(TesterTarget target, IProgress<string>? progress, CancellationToken ct = default) =>
        WithClientAsync(
            target,
            async (client, c) =>
            {
                var info = await HelloAsync(client, c).ConfigureAwait(false);
                EnsureProtocol(info);
                if (!info.SupportsEsc || info.Mode is null)
                {
                    throw new TesterException("Тестер не программирует регуляторы: обновите прошивку тестера.");
                }

                var previous = info.Mode;
                var setAt = DateTimeOffset.FromUnixTimeMilliseconds(info.ModeSetAtUnixMs);
                if (previous != TesterModes.Esc)
                {
                    progress?.Report("переключаем тестер в режим ESC…");
                    await client.SetModeAsync(TesterModes.Esc, setAt, c).ConfigureAwait(false);
                }

                try
                {
                    progress?.Report("читаем регулятор…");
                    return await client.EscReadAsync(c).ConfigureAwait(false);
                }
                finally
                {
                    if (previous != TesterModes.Esc)
                    {
                        // Возврат режима — и при отказе чтения: тестер, оставленный
                        // в ESC, перестал бы проверять полётники слесаря.
                        await client.SetModeAsync(previous, setAt, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            },
            ct);

    /// <summary>Отпечаток списка сервисных бортов, который должен быть у тестеров.</summary>
    public async Task<(IReadOnlyList<string> Uids, string Hash)> GetServiceListAsync(CancellationToken ct = default)
    {
        var uids = ServiceBoardRecord.ActiveUids(await _store.ListServiceBoardsAsync(ct).ConfigureAwait(false));
        return (uids, ServiceBoardRecord.ListHash(uids));
    }

    /// <summary>
    /// 🔴 Список сервисных бортов доезжает до тестера при каждом сеансе с ним, а
    /// не отдельной кнопкой: тестер со старым списком сверил бы сервисный борт с
    /// эталоном (или наоборот), и отметка ушла бы в ERP не того вида.
    /// </summary>
    private async Task<bool> EnsureServiceListAsync(
        TesterClient client, TesterInfo info, IProgress<string>? progress, CancellationToken ct)
    {
        // Прошивка без сервисной проверки списка не понимает.
        if (info.Service is null)
        {
            return false;
        }

        var (uids, hash) = await GetServiceListAsync(ct).ConfigureAwait(false);
        if (info.Service.Hash == hash && info.Service.Count == uids.Count)
        {
            return false;
        }

        progress?.Report("сервисные борта");
        await client.LoadServiceListAsync(uids, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Забирает накопленные тестером отметки в реестр. Каждая подтверждается
    /// тестеру только после того, как легла в реестр.
    /// </summary>
    public async Task<TesterCollectReport> CollectAsync(
        TesterTarget target,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        var network = await _store.GetNetworkStateAsync(ct).ConfigureAwait(false);
        var key = PrecheckSignature.DeriveKey(network.NetworkCode)
            ?? throw new TesterException("Стенд не подключён к сети ОТК: проверить подпись отметок нечем.");

        return await WithClientAsync(
            target,
            async (client, c) =>
            {
                var info = await HelloAsync(client, c).ConfigureAwait(false);
                EnsureProtocol(info);
                await EnsureServiceListAsync(client, info, progress, c).ConfigureAwait(false);
                await EnsureEscSettingsAsync(client, info, progress, c).ConfigureAwait(false);
                await EnsureErpAsync(client, info, target, progress, c).ConfigureAwait(false);
                await EnsureModeAsync(client, info, progress, c).ConfigureAwait(false);

                int accepted = 0, duplicates = 0, rejected = 0;
                while (await client.NextAsync(c).ConfigureAwait(false) is { } record)
                {
                    // 🔴 Отметка с чужой подписью не принимается, но из очереди
                    // тестера всё равно уходит: иначе она навсегда перекрыла бы
                    // все следующие. Тестер с ключом другой сети надо настроить заново.
                    if (record.Source != PrecheckSources.Esp32 || !PrecheckSync.IsAcceptable(record, key))
                    {
                        rejected++;
                    }
                    else if ((await _store.AddPrecheckAsync(record, c).ConfigureAwait(false)).Added)
                    {
                        accepted++;
                    }
                    else
                    {
                        duplicates++;
                    }

                    await client.AckAsync(record.Id, c).ConfigureAwait(false);
                    progress?.Report(string.Create(
                        CultureInfo.CurrentCulture,
                        $"отметок принято: {accepted}, отклонено: {rejected}"));
                }

                return new TesterCollectReport(accepted, duplicates, rejected);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Ставит на тестер прошивку станции и дожидается его с новой версией.
    /// </summary>
    /// <remarks>
    /// Прошитый тестер обновляется сам по протоколу: образ пишется в свободный
    /// раздел, и при сбое остаётся прежняя прошивка. Тестер, который по протоколу
    /// не отвечает (новая плата, чужая или старая прошивка), прошивается целиком
    /// через встроенный загрузчик ESP32 — esptool из установки. Эталон, ключ и
    /// очередь отметок лежат в разделах, которые при этом не стираются.
    /// </remarks>
    public async Task<TesterInfo> UpdateFirmwareAsync(
        TesterTarget target,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        var firmware = FindFirmware()
            ?? throw new TesterException("У станции нет прошивки тестера: она скачивается из выпуска на GitHub при открытии экрана, нужен интернет.");

        TesterInfo? current = null;
        try
        {
            progress?.Report("опрос тестера…");
            current = await WithClientAsync(target, (client, c) => HelloAsync(client, c, attempts: 2), ct).ConfigureAwait(false);
        }
        catch (TesterException) when (firmware.CanFlashFromScratch && !target.IsNetwork)
        {
            // Молчит — прошивка не наша. Пишется целиком ниже.
        }

        if (current is not null)
        {
            var image = await File.ReadAllBytesAsync(firmware.Path, ct).ConfigureAwait(false);
            await WithClientAsync(
                target,
                async (client, c) =>
                {
                    await client.UpdateFirmwareAsync(image, progress, c).ConfigureAwait(false);
                    return 0;
                },
                ct).ConfigureAwait(false);
        }
        else
        {
            await FlashFromScratchAsync(target.PortName!, firmware, progress, ct).ConfigureAwait(false);
        }

        // Тестер перезагружается в новую прошивку: ждём его там же. По сети
        // дольше — после перезагрузки он заново подключается к Wi‑Fi.
        progress?.Report("тестер перезагружается…");
        var attempts = target.IsNetwork ? 15 : 5;
        for (var attempt = 0; ; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(target.IsNetwork ? 4 : 2), ct).ConfigureAwait(false);
            try
            {
                var info = await InspectAsync(target, ct).ConfigureAwait(false);
                if (!string.Equals(info.Firmware, firmware.Version, StringComparison.Ordinal))
                {
                    throw new TesterException(
                        $"Тестер вернулся с прошивкой {info.Firmware}, ожидалась {firmware.Version}.");
                }

                return info;
            }
            catch (TesterException) when (attempt < attempts)
            {
                // Ещё загружается.
            }
        }
    }

    /// <summary>Полная запись через встроенный загрузчик ESP32 (esptool).</summary>
    private async Task FlashFromScratchAsync(
        string portName,
        TesterFirmware firmware,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        // Первая попытка — быстро; мост CH340/CP210x на длинном кабеле
        // скорость 460800 может не держать, тогда — штатная 115200.
        foreach (var baud in new[] { 460800, 115200 })
        {
            progress?.Report("прошивка через загрузчик ESP32…");
            var (exitCode, tail) = await RunEsptoolAsync(firmware, portName, baud, progress, ct).ConfigureAwait(false);
            if (exitCode == 0)
            {
                return;
            }

            LogLine?.Invoke(this, $"[ARDU_OTK] esptool завершился с кодом {exitCode} на {baud} бод");
            if (baud == 115200)
            {
                throw new TesterException(
                    "Тестер не прошит: загрузчик ESP32 не ответил. Проверьте, что тестер подключён разъёмом UART "
                  + "и порт не занят другой программой. Если не помогает — зажмите BOOT, нажмите и отпустите RST, "
                  + "отпустите BOOT и повторите. " + tail);
            }
        }
    }

    private async Task<(int ExitCode, string Tail)> RunEsptoolAsync(
        TesterFirmware firmware,
        string portName,
        int baud,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var start = new ProcessStartInfo(firmware.Esptool!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        // Аргументы списком: путь установки может содержать пробелы и кириллицу.
        foreach (var arg in EsptoolArguments(firmware, portName, baud))
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["PYTHONIOENCODING"] = "utf-8";

        using var process = new Process { StartInfo = start };
        var last = string.Empty;
        void OnLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            last = line.Trim();
            LogLine?.Invoke(this, last);
            if (EsptoolPercent(last) is { } percent)
            {
                progress?.Report(string.Create(CultureInfo.CurrentCulture, $"прошивка через загрузчик: {percent}%"));
            }
        }

        process.OutputDataReceived += (_, e) => OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data);

        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new TesterException("esptool не запустился: " + ex.Message, ex);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Прерванная запись оставит плату без прошивки, но загрузчик в ПЗУ
            // цел: следующая попытка прошьёт её заново.
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, last);
    }

    /// <summary>Аргументы esptool для полной записи тестера.</summary>
    public static IReadOnlyList<string> EsptoolArguments(TesterFirmware firmware, string portName, int baud)
    {
        ArgumentNullException.ThrowIfNull(firmware);

        var args = new List<string>
        {
            "--chip", "esp32s3",
            "--port", portName,
            "--baud", baud.ToString(CultureInfo.InvariantCulture),
            // Сброс в загрузчик линиями DTR/RTS — на DevKit они разведены на EN и GPIO0.
            "--before", "default-reset",
            "--after", "hard-reset",
            "write-flash",
            "-z",
        };

        foreach (var (offset, path) in firmware.Flash.OrderBy(static p => p.Offset))
        {
            args.Add("0x" + offset.ToString("x", CultureInfo.InvariantCulture));
            args.Add(path);
        }

        return args;
    }

    /// <summary>Процент из строки хода записи esptool; <c>null</c> — строка не о ходе.</summary>
    public static int? EsptoolPercent(string line)
    {
        ArgumentNullException.ThrowIfNull(line);

        var percent = line.LastIndexOf('%');
        if (percent <= 0)
        {
            return null;
        }

        var startIndex = percent;
        while (startIndex > 0 && line[startIndex - 1] == ' ')
        {
            startIndex--;
        }

        percent = startIndex;
        while (startIndex > 0 && (char.IsAsciiDigit(line[startIndex - 1]) || line[startIndex - 1] == '.'))
        {
            startIndex--;
        }

        return double.TryParse(line.AsSpan(startIndex, percent - startIndex), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? (int)Math.Clamp(value, 0, 100)
            : null;
    }

    private static void EnsureProtocol(TesterInfo info)
    {
        if (info.Protocol != TesterClient.ProtocolVersion)
        {
            throw new TesterException(string.Create(
                CultureInfo.CurrentCulture,
                $"Тестер говорит на протоколе {info.Protocol}, станция — на {TesterClient.ProtocolVersion}. Обновите прошивку тестера."));
        }
    }

    private async Task<byte[]> RequireKeyAsync(string message, CancellationToken ct)
    {
        var network = await _store.GetNetworkStateAsync(ct).ConfigureAwait(false);
        return PrecheckSignature.DeriveKey(network.NetworkCode) ?? throw new TesterException(message);
    }

    private async Task<T> WithClientAsync<T>(
        TesterTarget target,
        Func<TesterClient, CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        ITesterChannel link = target.Endpoint is { } endpoint
            ? await TesterNetLink.OpenAsync(
                endpoint,
                await RequireKeyAsync("Стенд не подключён к сети ОТК: команды тестеру по сети подписать нечем.", ct).ConfigureAwait(false),
                target.Mac,
                ct).ConfigureAwait(false)
            : await Task.Run(() => TesterLink.Open(target.PortName!), ct).ConfigureAwait(false);
        await using (link.ConfigureAwait(false))
        {
            EventHandler<string> forward = (_, line) => LogLine?.Invoke(this, line);
            link.LogLine += forward;
            try
            {
                return await action(new TesterClient(link), ct).ConfigureAwait(false);
            }
            finally
            {
                link.LogLine -= forward;
            }
        }
    }
}
