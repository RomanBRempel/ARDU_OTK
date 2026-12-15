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
        _clock.Start();
        _blink.Start();

        MergeNetworkTesters();
        UpdateSelection();
        await RefreshPortsAsync();
        await LoadReferencesAsync();
        await LoadMastersAsync();
        await CheckFirmwareReleaseAsync();
    }

    private void OnMastersChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(async () => await LoadMastersAsync());

    /// <summary>Справочник мастеров: в выбор для тестеров — только включённые.</summary>
    private async Task LoadMastersAsync()
    {
        try
        {
            var masters = await _services.LoadMastersAsync();
            var keepMaster = (MasterBox.SelectedItem as MasterChoice)?.Assignment?.Master?.Id;
            var choices = new List<MasterChoice>
            {
                new("не менять", null),
                new("— не закреплять —", MasterAssignment.None),
            };
            choices.AddRange(masters.Where(m => m.IsActive).Select(m => new MasterChoice(m.DisplayName, new MasterAssignment(m))));
            MasterBox.ItemsSource = choices;
            MasterBox.SelectedItem = choices.FirstOrDefault(c => keepMaster is not null && c.Assignment?.Master?.Id == keepMaster) ?? choices[0];

            var keepRow = (MastersList.SelectedItem as MasterRow)?.Master.Id;
            var rows = masters.Select(m => new MasterRow(m)).ToList();
            MastersList.ItemsSource = rows;
            MastersList.SelectedItem = rows.FirstOrDefault(r => r.Master.Id == keepRow);

            var canManage = _services.Network.CanManageMasters;
            MasterAddButton.IsEnabled = canManage;
            MasterNameBox.IsEnabled = canManage;
            MasterCodeBox.IsEnabled = canManage;
            if (!canManage)
            {
                MastersHint.Text = "Справочник ведут администратор и контролёр. Мастер не удаляется, а выключается: на него ссылаются отметки.";
            }

            UpdateMasterButtons();
        }
        catch (Exception ex)
        {
            ShowError("Мастера не прочитаны: " + ex.Message);
        }
    }

    private void OnMasterSelected(object sender, SelectionChangedEventArgs e)
    {
        if (MastersList.SelectedItem is MasterRow row)
        {
            MasterNameBox.Text = row.Master.Name;
            MasterCodeBox.Text = row.Master.Code;
        }

        UpdateMasterButtons();
    }

    private void UpdateMasterButtons()
    {
        var row = MastersList.SelectedItem as MasterRow;
        var canManage = _services.Network.CanManageMasters;
        MasterSaveButton.IsEnabled = canManage && row is not null;
        MasterToggleButton.IsEnabled = canManage && row is not null;
        MasterToggleButton.Content = row?.Master.IsActive == false ? "Включить" : "Выключить";
    }

    private async void OnMasterAddClick(object sender, RoutedEventArgs e)
    {
        await SaveMasterAsync(Guid.Empty, MasterCodeBox.Text, MasterNameBox.Text, isActive: true, "Мастер добавлен");
    }

    private async void OnMasterSaveClick(object sender, RoutedEventArgs e)
    {
        if (MastersList.SelectedItem is MasterRow row)
        {
            await SaveMasterAsync(row.Master.Id, MasterCodeBox.Text, MasterNameBox.Text, row.Master.IsActive, "Мастер сохранён");
        }
    }

    private async void OnMasterToggleClick(object sender, RoutedEventArgs e)
    {
        if (MastersList.SelectedItem is MasterRow row)
        {
            var m = row.Master;
            await SaveMasterAsync(m.Id, m.Code, m.Name, !m.IsActive, m.IsActive ? "Мастер выключен" : "Мастер включён");
        }
    }

    private async Task SaveMasterAsync(Guid id, string code, string name, bool isActive, string done)
    {
        try
        {
            var saved = await _services.SaveMasterAsync(id, code, name, isActive);
            await LoadMastersAsync();
            ShowSuccess(saved.IsSigned
                ? $"{done}: {saved.DisplayName}. Справочник разойдётся по станциям сети."
                : $"{done}: {saved.DisplayName}. Станция не в сети ОТК — мастер останется только здесь.");
        }
        catch (Exception ex) when (ex is CalibrationStoreException or InvalidOperationException)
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
                ShowInfo(InfoBarSeverity.Informational, $"Скачана прошивка тестера {version} (отдельный выпуск, подпись проверена).");
            }
        }
        catch (TesterException ex)
        {
            ShowInfo(InfoBarSeverity.Warning, ex.Message);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or System.IO.IOException)
        {
            // Нет сети или GitHub недоступен — прошивка из установки остаётся.
        }

        UpdateSelection();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _services.Tester.LogLine -= OnTesterLog;
        _services.Sync.TestersChanged -= OnNetworkTestersChanged;
        _services.Sync.StatusChanged -= OnNetworkTestersChanged;
        _services.MastersChanged -= OnMastersChanged;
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

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelection();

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
        var bundled = _services.Tester.FindFirmware();
        FirmwareButton.IsEnabled = idle && bundled is not null;
        FirmwareText.Text = bundled is null
            ? "У станции нет прошивки тестера: ни в установке, ни скачанной."
            : selected.Count == 0
                ? $"Прошивка для тестеров: {bundled.Version} ({bundled.Origin})."
                : string.Create(
                    CultureInfo.CurrentCulture,
                    $"Прошивка для тестеров: {bundled.Version} ({bundled.Origin}). Устарела у выбранных: {selected.Count(r => r.Firmware.Length > 0 && r.Firmware != bundled.Version)}.")
                  + (bundled.CanFlashFromScratch ? " Тестер на кабеле без прошивки ARDU_OTK прошивается через загрузчик ESP32." : string.Empty);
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
            row.ClearUsb();
        }
    }

    private async Task LoadReferencesAsync()
    {
        try
        {
            var references = await _services.LoadReferencesAsync();
            var choices = new List<ReferenceChoice> { new("не менять", null) };
            choices.AddRange(references.Select(r => new ReferenceChoice(r.Name, r)));
            ReferenceBox.ItemsSource = choices;
            ReferenceBox.SelectedIndex = 0;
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
            var info = await _services.Tester.InspectAsync(TesterTarget.Usb(port.PortName), ct);

            // На одном порту — один тестер: прежний, если там был другой, снят с кабеля.
            foreach (var other in _rows.Where(r => r.Port == port.PortName && r.Mac != info.Mac).ToList())
            {
                other.ClearUsb();
            }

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
        var mode = (TransportBox.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;

        TesterTransport? transport = mode switch
        {
            "usb" => TesterTransport.Usb,
            "wifi" => TesterTransport.Wifi(SsidBox.Text.Trim(), WifiPasswordBox.Password),
            _ => null,
        };

        if (transport is { Mode: "wifi", Ssid.Length: 0 })
        {
            ShowError("Укажите сеть Wi‑Fi.");
            return;
        }

        // Тестер, которого по сети перевели бы на USB, из сети пропал бы: прошивка такое не примет.
        if (transport?.Mode == "usb" && targets.Any(r => r.Target!.IsNetwork))
        {
            ShowError("Перевести тестер на USB можно только по кабелю: по сети он после этого стал бы недоступен.");
            return;
        }

        string? name = null;
        if (targets.Count == 1 && NameBox.Text.Trim() != targets[0].Name)
        {
            name = NameBox.Text.Trim();
        }

        var master = (MasterBox.SelectedItem as MasterChoice)?.Assignment;
        var changes = new TesterChanges(reference, transport, name, master);
        await ForEachAsync(
            targets,
            "настройка",
            async (row, progress, ct) =>
            {
                var info = await _services.Tester.ConfigureAsync(row.Target!, changes, progress, ct);
                row.SetInfo(info);
                return transport?.Mode == "wifi" && row.Target!.IsNetwork
                    ? "применено; тестер переподключается к сети «" + transport.Ssid + "»"
                    : "применено";
            });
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
                row.SetInfo(info);
                return "прошивка " + info.Firmware;
            });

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

        var wifi = (TransportBox.SelectedItem as ComboBoxItem)?.Tag as string == "wifi";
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

    /// <summary>Пункт выбора мастера; <see cref="Assignment"/> = <c>null</c> — «не менять».</summary>
    private sealed record MasterChoice(string Caption, MasterAssignment? Assignment)
    {
        public override string ToString() => Caption;
    }

    /// <summary>Строка справочника мастеров.</summary>
    private sealed record MasterRow(MasterRecord Master)
    {
        public override string ToString() => Master.IsActive ? Master.DisplayName : Master.DisplayName + " — выключен";
    }

    /// <summary>Пункт списка эталонов; <see cref="Reference"/> = <c>null</c> — «не менять».</summary>
    private sealed record ReferenceChoice(string Caption, CalibrationReference? Reference)
    {
        public override string ToString() => Caption;
    }
}
