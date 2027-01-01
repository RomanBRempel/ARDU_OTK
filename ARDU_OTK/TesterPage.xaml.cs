using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Services;
using ARDU_OTK.Services.Fc;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Services.Sync;
using ARDU_OTK.Services.Tester;
using ARDU_OTK.Shared.Precheck;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ARDU_OTK;

/// <summary>
/// Тестеры ESP32: все, что на кабеле и в Wi‑Fi, одним списком. Настройки,
/// приём отметок и прошивка применяются к выбранным в списке тестерам.
/// </summary>
public sealed partial class TesterPage : Page
{
    private const int MaxLogLength = 64 * 1024;

    private readonly AppServices _services = AppServices.Instance;
    private readonly StringBuilder _log = new();
    private readonly ObservableCollection<TesterRow> _rows = [];
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(5) };

    // Такт мигания индикаторов: часто — 120 мс, поэтому чаще вдвое.
    private readonly DispatcherTimer _blink = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private CancellationTokenSource? _work;

    // Справочники для полей настроек и выбор, для которого поля заполнены.
    private IReadOnlyList<CalibrationReference> _references = [];
    private IReadOnlyList<MasterRecord> _masters = [];
    private string _choicesFor = "\0";

    public TesterPage()
    {
        InitializeComponent();
        TesterList.ItemsSource = _rows;
        _clock.Tick += (_, _) => MergeNetworkTesters();
        _blink.Tick += (_, _) =>
        {
            foreach (var row in _rows)
            {
                if (row.LedBlinks)
                {
                    row.TickLed();
                }
            }
        };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _services.Tester.LogLine += OnTesterLog;
        _services.Sync.TestersChanged += OnNetworkTestersChanged;
        _services.Sync.StatusChanged += OnNetworkTestersChanged;
        _services.MastersChanged += OnMastersChanged;
        _services.ServiceBoardsChanged += OnServiceBoardsChanged;
        _clock.Start();
        _blink.Start();

        MergeNetworkTesters();
        UpdateSelection();
        await RefreshPortsAsync();
        await LoadReferencesAsync();
        await LoadMastersAsync();
        await LoadServiceBoardsAsync();
        await CheckFirmwareReleaseAsync();
    }

    /// <summary>Справочник мастеров — в «Сеть», рядом с пользователями: его ведёт администратор.</summary>
    private void OnMastersLinkClick(object sender, RoutedEventArgs e)
    {
        if (_services.Network.CanManageMasters && App.MainWindow is MainWindow window)
        {
            window.ShowNetworkAdmin();
            return;
        }

        ShowInfo(InfoBarSeverity.Informational, "Справочник мастеров ведёт администратор сети: раздел «Сеть», рядом с пользователями.");
    }

        private void OnMastersChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(async () => await LoadMastersAsync());

    /// <summary>Справочник мастеров: в выбор для тестеров — только включённые.</summary>
    private async Task LoadMastersAsync()
    {
        try
        {
            _masters = await _services.LoadMastersAsync();
            FillChoices(force: true);
        }
        catch (Exception ex)
        {
            ShowError("Мастера не прочитаны: " + ex.Message);
        }
    }

    private void OnServiceBoardsChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(async () => await LoadServiceBoardsAsync());

    /// <summary>Список сервисных бортов: только включённые — выведенные из сервиса не показываются.</summary>
    private async Task LoadServiceBoardsAsync()
    {
        try
        {
            var boards = await _services.LoadServiceBoardsAsync();
            var items = boards
                .Where(static b => b.IsActive)
                .Select(static b => new ServiceBoardChoice(b))
                .ToList();
            ServiceList.ItemsSource = items;
            ServiceEmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ServiceList.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            var canEdit = _services.Network.CanManageServiceBoards;
            ServiceAddButton.IsEnabled = canEdit;
            ServiceRemoveButton.IsEnabled = canEdit && items.Count > 0;
        }
        catch (Exception ex)
        {
            ShowError("Сервисные борта не прочитаны: " + ex.Message);
        }
    }

    private async void OnServiceAddClick(object sender, RoutedEventArgs e)
    {
        var uid = ServiceBoardRecord.NormalizeUid(ServiceUidBox.Text);
        if (uid is null)
        {
            ShowError($"UID — hex-знаки, до {ServiceBoardRecord.MaxUidLength}, как его показывает станция у подключённого полётника.");
            return;
        }

        try
        {
            await _services.SaveServiceBoardAsync(uid, ServiceNoteBox.Text, isActive: true);
            ServiceUidBox.Text = string.Empty;
            ServiceNoteBox.Text = string.Empty;
            ShowInfo(InfoBarSeverity.Success, $"Борт {uid} в сервисе: тестеры проверят у него GPS и компас вместо сверки параметров.");
        }
        catch (Exception ex) when (ex is CalibrationStoreException or UnauthorizedAccessException)
        {
            ShowError(ex.Message);
        }
    }

    private async void OnServiceRemoveClick(object sender, RoutedEventArgs e)
    {
        if (ServiceList.SelectedItem is not ServiceBoardChoice choice)
        {
            ShowInfo(InfoBarSeverity.Informational, "Выберите борт в списке сервисных.");
            return;
        }

        try
        {
            await _services.SaveServiceBoardAsync(choice.Board.BoardUid, choice.Board.Note, isActive: false);
            ShowInfo(InfoBarSeverity.Success, $"Борт {choice.Board.BoardUid} выведен из сервиса: дальше он сверяется с эталоном.");
        }
        catch (Exception ex) when (ex is CalibrationStoreException or UnauthorizedAccessException)
        {
            ShowError(ex.Message);
        }
    }

    /// <summary>
    /// Отдельный выпуск прошивки тестера на GitHub: скачивается сам, если новее
    /// той, что есть у станции. Нет сети — работаем с тем, что есть.
    /// </summary>
    private async Task CheckFirmwareReleaseAsync()
    {
        try
        {
            var version = await _services.Tester.CheckFirmwareReleaseAsync();
            if (version is not null)
            {
                ShowInfo(InfoBarSeverity.Informational, $"Скачана прошивка тестера {version} (подпись проверена).");
            }
        }
        catch (TesterException ex)
        {
            ShowInfo(InfoBarSeverity.Warning, ex.Message);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            // Нет сети или GitHub недоступен — остаётся скачанная ранее прошивка, если есть.
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // Каталог скачанных прошивок занят или закрыт правами: прошивка не
            // сохранена, но это не повод гасить страницу — работаем с тем, что есть.
            ShowInfo(InfoBarSeverity.Warning, "Выпуск прошивки тестера не сохранён: " + ex.Message);
        }
        catch (Exception ex)
        {
            // Проверка идёт из обработчика загрузки страницы (async void): любое
            // исключение отсюда погасило бы приложение. Проверка выпуска — фоновая
            // забота, её отказ — предупреждение, а не авария.
            App.LogError("TesterPage.CheckFirmwareRelease", ex);
            ShowInfo(InfoBarSeverity.Warning, "Проверка выпуска прошивки тестера не удалась: " + ex.Message);
        }

        UpdateSelection();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _services.Tester.LogLine -= OnTesterLog;
        _services.Sync.TestersChanged -= OnNetworkTestersChanged;
        _services.Sync.StatusChanged -= OnNetworkTestersChanged;
        _services.MastersChanged -= OnMastersChanged;
        _services.ServiceBoardsChanged -= OnServiceBoardsChanged;
        _clock.Stop();
        _blink.Stop();
        _work?.Cancel();
    }

    private void OnNetworkTestersChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(MergeNetworkTesters);

    /// <summary>
    /// Сводит в список тестеры из сети. Строки обновляются на месте, а не
    /// пересоздаются: иначе каждый сигнал тестера сбрасывал бы выбор оператора.
    /// </summary>
    private void MergeNetworkTesters()
    {
        foreach (var tester in _services.Sync.Testers)
        {
            RowFor(tester.Mac).SetNetwork(tester);
        }

        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NetworkHint.Text = _services.Sync.State switch
        {
            SyncState.Running => "Тестеры в Wi‑Fi появляются в списке сами.",
            SyncState.Disabled => "Тестеры в Wi‑Fi видны, когда включён обмен со станциями: Настройки → Обмен со станциями.",
            SyncState.NoNetwork => "Тестеры в Wi‑Fi видны, когда стенд в сети ОТК.",
            SyncState.Failing => (_services.Sync.LastError ?? "Обмен со станциями дал сбой.") + " Повтор — автоматически.",
            _ => "Порт обмена со станциями занят: тестеров в Wi‑Fi не видно.",
        };

        // Пропавший из сети тестер больше нельзя выбрать для действия по сети.
        UpdateSelection();
    }

    private TesterRow RowFor(string mac)
    {
        var row = _rows.FirstOrDefault(r => string.Equals(r.Mac, mac, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            row = new TesterRow(mac);
            _rows.Add(row);
        }

        return row;
    }

    private IReadOnlyList<TesterRow> Selected => TesterList.SelectedItems.OfType<TesterRow>().ToList();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        FillChoices(force: false);
        UpdateSelection();
    }

    /// <summary>
    /// Поля настроек показывают то, что сейчас на выбранных тестерах. «Не менять»
    /// остаётся только там, где у выбранных значения разные или станция не знает
    /// значения тестера. Заполняется при смене выбора, а не по такту сигналов:
    /// иначе сигнал из сети стирал бы то, что оператор только что выбрал.
    /// </summary>
    private void FillChoices(bool force)
    {
        var selected = Selected;
        var key = string.Join(',', selected.Select(r => r.Mac));
        if (!force && key == _choicesFor)
        {
            return;
        }

        _choicesFor = key;

        // Эталон.
        var references = _references.Select(r => new ReferenceChoice(r.Name, r)).ToList();
        ReferenceChoice? currentReference = null;
        var refIds = selected.Select(r => r.ReferenceId).Distinct(StringComparer.Ordinal).ToList();
        if (refIds.Count == 1)
        {
            currentReference = references.FirstOrDefault(c => StationPrecheck.ReferenceKey(c.Reference!) == refIds[0]);
            if (currentReference is null)
            {
                var name = selected[0].ReferenceName;
                currentReference = new ReferenceChoice(
                    refIds[0].Length == 0 ? "не загружен" : (name.Length > 0 ? name : refIds[0]) + " — такого эталона нет на этой станции",
                    null);
                references.Insert(0, currentReference);
            }
        }
        else
        {
            currentReference = new ReferenceChoice(selected.Count == 0 ? "—" : "у выбранных разные — не менять", null);
            references.Insert(0, currentReference);
        }

        ReferenceBox.ItemsSource = references;
        ReferenceBox.SelectedItem = currentReference;

        // Мастер.
        var masters = new List<MasterChoice> { new("не закреплён", MasterAssignment.None) };
        masters.AddRange(_masters.Where(m => m.IsActive).Select(m => new MasterChoice(m.DisplayName, new MasterAssignment(m))));
        MasterChoice? currentMaster;
        var masterIds = selected.Select(r => r.MasterId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (masterIds.Count == 1)
        {
            currentMaster = masterIds[0].Length == 0
                ? masters[0]
                : masters.FirstOrDefault(c => string.Equals(c.Assignment?.Master?.Id.ToString("D", CultureInfo.InvariantCulture), masterIds[0], StringComparison.OrdinalIgnoreCase));
            if (currentMaster is null)
            {
                currentMaster = new MasterChoice(selected[0].MasterName + " — выключен или нет в справочнике", null);
                masters.Insert(1, currentMaster);
            }
        }
        else
        {
            currentMaster = new MasterChoice(selected.Count == 0 ? "—" : "у выбранных разные — не менять", null);
            masters.Insert(0, currentMaster);
        }

        MasterBox.ItemsSource = masters;
        MasterBox.SelectedItem = currentMaster;

        // Режим: что тестеры сообщили о себе. Выбор меняет режим их мастера.
        var testerModes = new List<ModeChoice>
        {
            new("FC — параметры полётника", TesterModes.Fc),
            new("ESC — регуляторы AM32", TesterModes.Esc),
            new("GPS — GPS и компас (сервис)", TesterModes.Gps),
        };
        var reported = selected.Select(r => r.Mode).Distinct(StringComparer.Ordinal).ToList();
        var currentMode = reported.Count == 1 && reported[0] is { } one
            ? testerModes.FirstOrDefault(c => c.Mode == one)
            : null;
        if (currentMode is null)
        {
            currentMode = new ModeChoice(
                selected.Count == 0 ? "—"
                : reported.Count > 1 ? "у выбранных разные — не менять"
                : "прошивка без режимов — не менять",
                null);
            testerModes.Insert(0, currentMode);
        }

        ModeBox.ItemsSource = testerModes;
        ModeBox.SelectedItem = currentMode;

        // Канал отметок и сеть Wi‑Fi.
        var transports = new List<TransportChoice> { new("USB", "usb"), new("Wi‑Fi", "wifi") };
        var modes = selected.Select(r => r.Transport).Distinct(StringComparer.Ordinal).ToList();
        var currentTransport = modes.Count == 1 ? transports.FirstOrDefault(c => c.Mode == modes[0]) : null;
        if (currentTransport is null)
        {
            currentTransport = new TransportChoice(modes.Count > 1 ? "у выбранных разные — не менять" : "не менять", string.Empty);
            transports.Insert(0, currentTransport);
        }

        TransportBox.ItemsSource = transports;
        TransportBox.SelectedItem = currentTransport;
        var ssids = selected.Select(r => r.Ssid).Distinct(StringComparer.Ordinal).ToList();
        SsidBox.Text = ssids.Count == 1 ? ssids[0] : string.Empty;
        WifiPasswordBox.Password = string.Empty;
        WifiPasswordBox.PlaceholderText = "пусто — не менять";
    }

    private void UpdateSelection()
    {
        var selected = Selected;
        var reachable = selected.Count(r => r.Target is not null);

        SelectionTitle.Text = selected.Count switch
        {
            0 => "Выберите тестер в списке. Несколько — с Ctrl или Shift.",
            1 => $"Тестер «{selected[0].Title}»" + (selected[0].Target is null ? " — сейчас не на связи." : string.Empty),
            _ => string.Create(CultureInfo.CurrentCulture, $"Выбрано тестеров: {selected.Count}, на связи: {reachable}.")
                 + " Имя задаётся только по одному.",
        };

        // Имя — одно на тестер: при выборе нескольких поле недоступно.
        NameBox.IsEnabled = selected.Count == 1;
        if (selected.Count == 1 && _work is null)
        {
            NameBox.Text = selected[0].Name;
        }
        else if (selected.Count != 1)
        {
            NameBox.Text = string.Empty;
        }

        var idle = _work is null && reachable > 0;
        ApplyButton.IsEnabled = idle;
        CollectButton.IsEnabled = idle;
        var firmware = _services.Tester.FindFirmware();
        FirmwareButton.IsEnabled = idle && firmware is not null;
        FirmwareText.Text = firmware is null
            ? "У станции нет прошивки тестера: она скачивается из выпуска на GitHub при открытии экрана, нужен интернет."
            : selected.Count == 0
                ? $"Прошивка для тестеров: {firmware.Version}."
                : string.Create(
                    CultureInfo.CurrentCulture,
                    $"Прошивка для тестеров: {firmware.Version}. Устарела у выбранных: {selected.Count(r => r.Firmware.Length > 0 && r.Firmware != firmware.Version)}.")
                  + (firmware.CanFlashFromScratch ? " Тестер на кабеле без прошивки ARDU_OTK прошивается через загрузчик ESP32." : string.Empty);
    }

    private async Task RefreshPortsAsync()
    {
        var ports = await SerialPortCatalog.ListAsync();

        // Порты полётников в список не попадают: открыть их отсюда посреди
        // приёмки значило бы оборвать связь стенда с бортом.
        var candidates = ports.Where(p => !p.LooksLikeArduPilot).ToList();
        var previous = (PortBox.SelectedItem as SerialPortDescription)?.PortName;
        PortBox.ItemsSource = candidates;
        PortBox.SelectedItem = candidates.FirstOrDefault(p => p.PortName == previous)
            ?? (candidates.Count == 1 ? candidates[0] : null);

        // Тестер, чей порт пропал, больше не на кабеле.
        foreach (var row in _rows.Where(r => r.Port is { } port && candidates.All(c => c.PortName != port)).ToList())
        {
            if (row.IsUnknown)
            {
                _rows.Remove(row);
            }
            else
            {
                row.ClearUsb();
            }
        }
    }

    private async Task LoadReferencesAsync()
    {
        try
        {
            _references = await _services.LoadReferencesAsync();
            FillChoices(force: true);
        }
        catch (Exception ex)
        {
            ShowError("Эталоны не прочитаны: " + ex.Message);
        }
    }

    private async void OnRefreshPortsClick(object sender, RoutedEventArgs e) => await RefreshPortsAsync();

    /// <summary>Опрос по кабелю — так тестер попадает в список впервые.</summary>
    private async void OnInspectClick(object sender, RoutedEventArgs e)
    {
        if (_work is not null)
        {
            return;
        }

        if (PortBox.SelectedItem is not SerialPortDescription port)
        {
            ShowError("Выберите порт тестера.");
            return;
        }

        await RunAsync(async ct =>
        {
            ProgressText.Text = "опрос " + port.PortName + "…";
            TesterInfo info;
            try
            {
                info = await _services.Tester.InspectAsync(TesterTarget.Usb(port.PortName), ct);
            }
            catch (TesterException ex)
            {
                // Новая ESP32 или чужая прошивка на опрос не отвечает, и MAC её
                // станции неизвестен. Без строки в списке её нельзя было выбрать,
                // а значит и прошить: «Обновить прошивку» работает по выбранным.
                foreach (var other in _rows.Where(r => r.Port == port.PortName).ToList())
                {
                    other.ClearUsb();
                }

                var blank = RowFor(TesterRow.UnknownKey(port.PortName));
                blank.SetUsbUnknown(port.PortName);
                blank.SetStatus("Не отвечает как тестер ARDU_OTK (" + ex.Message + "). Если это новая ESP32 — нажмите «Обновить прошивку».", failed: true);
                EmptyText.Visibility = Visibility.Collapsed;
                TesterList.SelectedItems.Clear();
                TesterList.SelectedItem = blank;
                ProgressText.Text = string.Empty;
                return;
            }

            // На одном порту — один тестер: прежний, если там был другой, снят с кабеля.
            foreach (var other in _rows.Where(r => r.Port == port.PortName && r.Mac != info.Mac).ToList())
            {
                other.ClearUsb();
            }

            RemoveUnknown(port.PortName);
            var row = RowFor(info.Mac);
            row.SetUsb(port.PortName, info);
            row.SetStatus(info.KeySet ? string.Empty : "Не зарегистрирован в сети ОТК: нажмите «Применить».", failed: !info.KeySet);
            EmptyText.Visibility = Visibility.Collapsed;
            TesterList.SelectedItems.Clear();
            TesterList.SelectedItem = row;
            ProgressText.Text = string.Empty;
        });
    }

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        var targets = Selected.Where(r => r.Target is not null).ToList();
        var reference = (ReferenceBox.SelectedItem as ReferenceChoice)?.Reference;
        var mode = (TransportBox.SelectedItem as TransportChoice)?.Mode ?? string.Empty;
        var ssid = SsidBox.Text.Trim();
        var password = WifiPasswordBox.Password;
        var master = (MasterBox.SelectedItem as MasterChoice)?.Assignment;

        // Каждому тестеру — только то, что у него отличается от выбранного.
        TesterChanges ChangesFor(TesterRow row)
        {
            var sameReference = reference is not null
                && StationPrecheck.ReferenceKey(reference) == row.ReferenceId
                && row.ReferenceHash == reference.ParamHash;
            TesterTransport? transport = mode switch
            {
                "" => null,
                _ when mode == row.Transport && (mode == "usb" || (ssid == row.Ssid && password.Length == 0)) => null,
                "usb" => TesterTransport.Usb,
                _ => TesterTransport.Wifi(ssid, password),
            };
            var sameMaster = master is null
                || string.Equals(master.Master?.Id.ToString("D", CultureInfo.InvariantCulture) ?? string.Empty, row.MasterId, StringComparison.OrdinalIgnoreCase);
            var name = targets.Count == 1 && NameBox.Text.Trim() != row.Name ? NameBox.Text.Trim() : null;
            return new TesterChanges(sameReference ? null : reference, transport, name, sameMaster ? null : master);
        }

        var planned = targets.ToDictionary(r => r, ChangesFor);
        if (planned.Values.Any(c => c.Transport is { Mode: "wifi", Ssid.Length: 0 }))
        {
            ShowError("Укажите сеть Wi‑Fi.");
            return;
        }

        // Режим выбирается мастеру: тестеры получают режим своего мастера.
        var testerMode = (ModeBox.SelectedItem as ModeChoice)?.Mode;
        string MasterAfter(TesterRow row) =>
            planned[row].Master is { } assignment
                ? assignment.Master?.Id.ToString("D", CultureInfo.InvariantCulture) ?? string.Empty
                : row.MasterId;
        if (testerMode is not null)
        {
            if (targets.Any(r => TesterModeSync.MasterKey(MasterAfter(r)) is null))
            {
                ShowError("Режим выбирается мастеру: закрепите тестер за мастером.");
                return;
            }

            try
            {
                var known = await _services.LoadTesterModesAsync();
                foreach (var group in targets.GroupBy(r => TesterModeSync.MasterKey(MasterAfter(r))!.Value))
                {
                    // Новый выбор — и когда у мастера уже этот режим, а тестер
                    // держит другой, выбранный позже на другой станции.
                    if (!known.TryGetValue(group.Key, out var setting)
                        || setting.Mode != testerMode
                        || group.Any(r => r.Mode != testerMode))
                    {
                        await _services.SaveTesterModeAsync(group.Key, testerMode);
                    }
                }
            }
            catch (CalibrationStoreException ex)
            {
                ShowError(ex.Message);
                return;
            }
        }

        // Тестер, которого по сети перевели бы на USB, из сети пропал бы: прошивка такое не примет.
        if (planned.Any(p => p.Value.Transport?.Mode == "usb" && p.Key.Target!.IsNetwork))
        {
            ShowError("Перевести тестер на USB можно только по кабелю: по сети он после этого стал бы недоступен.");
            return;
        }

        await ForEachAsync(
            targets,
            "настройка",
            async (row, progress, ct) =>
            {
                var changes = planned[row];
                var modeBefore = row.Mode;
                var info = await _services.Tester.ConfigureAsync(row.Target!, changes, progress, ct);
                row.SetInfo(info);
                var modeNote = info.Mode != modeBefore ? "; режим " + TesterModes.Caption(info.Mode) : string.Empty;

                // Настройки AM32 сети заданы, а прошивка тестера их не принимает.
                if (TesterService.EscWarning(await _services.LoadEscSettingsAsync(), info) is { } escWarning)
                {
                    modeNote += "; " + escWarning;
                }

                if (TesterService.ErpNote(info) is { } erpNote)
                {
                    modeNote += "; " + erpNote;
                }
                return changes.Transport?.Mode == "wifi" && row.Target!.IsNetwork
                    ? "применено; тестер переподключается к сети «" + changes.Transport.Ssid + "»" + modeNote
                    : changes == new TesterChanges()
                        ? (modeNote.Length > 0 ? "применено" + modeNote : "без изменений")
                        : "применено" + modeNote;
            });
        FillChoices(force: true);
    }

    private async void OnCollectClick(object sender, RoutedEventArgs e) =>
        await ForEachAsync(
            Selected.Where(r => r.Target is not null).ToList(),
            "приём отметок",
            async (row, progress, ct) =>
            {
                var report = await _services.Tester.CollectAsync(row.Target!, progress, ct);
                if (report.Accepted > 0)
                {
                    _services.NotifyPrecheckChanged();
                }

                var text = string.Create(CultureInfo.CurrentCulture, $"принято {report.Accepted}, уже были {report.Duplicates}");
                return report.Rejected > 0
                    ? throw new TesterException(text + string.Create(
                        CultureInfo.CurrentCulture,
                        $", отклонено {report.Rejected}: тестер подписывает ключом другой сети — зарегистрируйте его заново по кабелю"))
                    : text;
            });

    private async void OnFirmwareClick(object sender, RoutedEventArgs e) =>
        await ForEachAsync(
            Selected.Where(r => r.Target is not null).ToList(),
            "обновление прошивки",
            async (row, progress, ct) =>
            {
                var info = await _services.Tester.UpdateFirmwareAsync(row.Target!, progress, ct);
                if (row.IsUnknown && row.Port is { } port)
                {
                    // Плата стала тестером: теперь у неё есть MAC — своя строка.
                    var tester = RowFor(info.Mac);
                    tester.SetUsb(port, info);
                    tester.SetStatus(
                        "прошивка " + info.Firmware + (info.KeySet ? string.Empty : ". Нажмите «Применить» — тестер получит ключ сети ОТК."),
                        failed: false);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        RemoveUnknown(port);
                        TesterList.SelectedItems.Clear();
                        TesterList.SelectedItem = tester;
                    });
                    return "прошита";
                }

                row.SetInfo(info);
                return "прошивка " + info.Firmware;
            });

    private void RemoveUnknown(string port)
    {
        foreach (var row in _rows.Where(r => r.IsUnknown && r.Port == port || r.Mac == TesterRow.UnknownKey(port)).ToList())
        {
            _rows.Remove(row);
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => _work?.Cancel();

    /// <summary>
    /// Выполняет действие над тестерами по очереди. Отказ одного не останавливает
    /// остальных: итог каждого — в его строке, сводка — сверху.
    /// </summary>
    private async Task ForEachAsync(
        IReadOnlyList<TesterRow> rows,
        string what,
        Func<TesterRow, IProgress<string>, CancellationToken, Task<string>> action)
    {
        if (rows.Count == 0)
        {
            ShowError("Нет выбранных тестеров на связи.");
            return;
        }

        var failed = new List<string>();
        var done = 0;
        await RunAsync(async ct =>
        {
            for (var i = 0; i < rows.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var row = rows[i];
                var prefix = rows.Count == 1
                    ? row.Title + ": "
                    : string.Create(CultureInfo.CurrentCulture, $"{i + 1} из {rows.Count} · {row.Title}: ");
                var progress = new Progress<string>(text => ProgressText.Text = prefix + text);
                ProgressText.Text = prefix + what + "…";
                row.SetStatus(what + "…", failed: false);

                try
                {
                    row.SetStatus(await action(row, progress, ct), failed: false);
                    done++;
                }
                catch (TesterException ex)
                {
                    row.SetStatus(ex.Message, failed: true);
                    failed.Add(row.Title + " — " + ex.Message);
                }
            }
        });

        ProgressText.Text = string.Empty;
        if (failed.Count == 0)
        {
            ShowSuccess(rows.Count == 1
                ? $"{Capitalize(what)}: готово."
                : string.Create(CultureInfo.CurrentCulture, $"{Capitalize(what)}: готово у всех {rows.Count}."));
        }
        else if (done + failed.Count == rows.Count)
        {
            ShowError(string.Create(CultureInfo.CurrentCulture, $"{Capitalize(what)}: готово у {done} из {rows.Count}. ")
                + string.Join("; ", failed));
        }
    }

    /// <summary>Одно действие за раз: тестер на кабеле не выдержит два соединения.</summary>
    private async Task RunAsync(Func<CancellationToken, Task> body)
    {
        if (_work is not null)
        {
            return;
        }

        _work = new CancellationTokenSource();
        PageBar.IsOpen = false;
        InspectButton.IsEnabled = false;
        PortBox.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        UpdateSelection();

        try
        {
            await body(_work.Token);
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = "остановлено";
        }
        catch (TesterException ex)
        {
            ShowError(ex.Message);
            ProgressText.Text = string.Empty;
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            ProgressText.Text = string.Empty;
        }
        finally
        {
            _work.Dispose();
            _work = null;
            InspectButton.IsEnabled = true;
            PortBox.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
            UpdateSelection();
        }
    }

    private void OnTransportChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SsidBox is null)
        {
            return;
        }

        var wifi = (TransportBox.SelectedItem as TransportChoice)?.Mode == "wifi";
        SsidBox.Visibility = wifi ? Visibility.Visible : Visibility.Collapsed;
        WifiPasswordBox.Visibility = wifi ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnTesterLog(object? sender, string line) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            _log.AppendLine(line);
            if (_log.Length > MaxLogLength)
            {
                _log.Remove(0, _log.Length - MaxLogLength / 2);
            }

            LogBox.Text = _log.ToString();
            LogBox.SelectionStart = LogBox.Text.Length;
        });

    private static string Capitalize(string text) =>
        text.Length == 0 ? text : char.ToUpper(text[0], CultureInfo.CurrentCulture) + text[1..];

    private void ShowError(string message)
    {
        PageBar.Severity = InfoBarSeverity.Error;
        PageBar.Message = message;
        PageBar.IsOpen = true;
    }

    private void ShowInfo(InfoBarSeverity severity, string message)
    {
        PageBar.Severity = severity;
        PageBar.Message = message;
        PageBar.IsOpen = true;
    }

    private void ShowSuccess(string message)
    {
        PageBar.Severity = InfoBarSeverity.Success;
        PageBar.Message = message;
        PageBar.IsOpen = true;
    }

    /// <summary>Пункт выбора канала; пустой <see cref="Mode"/> — «не менять».</summary>
    private sealed record TransportChoice(string Caption, string Mode)
    {
        public override string ToString() => Caption;
    }

    /// <summary>Строка списка сервисных бортов.</summary>
    private sealed record ServiceBoardChoice(ServiceBoardRecord Board)
    {
        public string Caption => Board.Note.Length > 0
            ? $"{Board.BoardUid} · {Board.Note}"
            : Board.BoardUid;

        public override string ToString() => Caption;
    }

    /// <summary>Пункт выбора режима; <see cref="Mode"/> = <c>null</c> — «не менять».</summary>
    private sealed record ModeChoice(string Caption, string? Mode)
    {
        public override string ToString() => Caption;
    }

    /// <summary>Пункт выбора мастера; <see cref="Assignment"/> = <c>null</c> — «не менять».</summary>
    private sealed record MasterChoice(string Caption, MasterAssignment? Assignment)
    {
        public override string ToString() => Caption;
    }

    /// <summary>Пункт списка эталонов; <see cref="Reference"/> = <c>null</c> — «не менять».</summary>
    private sealed record ReferenceChoice(string Caption, CalibrationReference? Reference)
    {
        public override string ToString() => Caption;
    }
}
