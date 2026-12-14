using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Services;
using ARDU_OTK.Services.Fc;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Services.Tester;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ARDU_OTK;

/// <summary>
/// Тестер ESP32: опрос, загрузка эталона и ключа сети, приём отметок,
/// обновление прошивки из этой установки.
/// </summary>
public sealed partial class TesterPage : Page
{
    private const int MaxLogLength = 64 * 1024;

    private readonly AppServices _services = AppServices.Instance;
    private readonly StringBuilder _log = new();
    private CancellationTokenSource? _work;

    public TesterPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _services.Tester.LogLine += OnTesterLog;
        await RefreshPortsAsync();
        await LoadReferencesAsync();
        ShowBundledFirmware(null);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _services.Tester.LogLine -= OnTesterLog;
        _work?.Cancel();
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
    }

    private async Task LoadReferencesAsync()
    {
        try
        {
            var references = await _services.LoadReferencesAsync();
            ReferenceBox.ItemsSource = references;
            if (references.Count == 1)
            {
                ReferenceBox.SelectedIndex = 0;
            }
        }
        catch (Exception ex)
        {
            ShowError("Эталоны не прочитаны: " + ex.Message);
        }
    }

    private void ShowBundledFirmware(TesterInfo? info)
    {
        var bundled = TesterService.FindBundledFirmware();
        if (bundled is null)
        {
            FirmwareText.Text = "В этой установке нет прошивки тестера (сборка без неё).";
            FirmwareButton.IsEnabled = false;
            return;
        }

        FirmwareButton.IsEnabled = _work is null;
        FirmwareText.Text = info is null
            ? $"Прошивка в установке: {bundled.Version}."
              + (bundled.CanFlashFromScratch ? " Тестер без прошивки ARDU_OTK прошивается через загрузчик ESP32." : string.Empty)
            : TesterService.NeedsUpdate(info, bundled)
                ? $"Прошивка тестера {info.Firmware}, в установке {bundled.Version} — обновите."
                : $"Прошивка тестера актуальна ({info.Firmware}).";
    }

    private void ShowInfo(TesterInfo info)
    {
        InfoText.Text = string.Create(
            CultureInfo.CurrentCulture,
            $"{info.Chip} · {info.Mac} · ключ сети {(info.KeySet ? "задан" : "не задан")} · канал {(info.Transport == "wifi" ? "Wi‑Fi «" + info.Ssid + "»" : "USB")} · неотданных отметок {info.Queue}");
        ReferenceText.Text = info.Reference is { } r
            ? string.Create(CultureInfo.CurrentCulture, $"Эталон: {r.Name} · {r.Params} параметров · прошивка {(r.Firmware.Length == 0 ? "любая" : r.Firmware)}")
            : "Эталон не загружен.";
        ShowBundledFirmware(info);
    }

    private async Task RunAsync(string what, Func<string, IProgress<string>, CancellationToken, Task> action)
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

        _work = new CancellationTokenSource();
        SetBusy(true);
        PageBar.IsOpen = false;
        ProgressText.Text = what + "…";
        var progress = new Progress<string>(text => ProgressText.Text = text);

        try
        {
            await action(port.PortName, progress, _work.Token);
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = "отменено";
        }
        catch (TesterException ex)
        {
            ShowError(ex.Message);
            ProgressText.Text = string.Empty;
        }
        catch (Exception ex)
        {
            ShowError($"{what}: {ex.Message}");
            ProgressText.Text = string.Empty;
        }
        finally
        {
            _work.Dispose();
            _work = null;
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        InspectButton.IsEnabled = !busy;
        ConfigureButton.IsEnabled = !busy;
        CollectButton.IsEnabled = !busy;
        FirmwareButton.IsEnabled = !busy && TesterService.FindBundledFirmware() is not null;
        PortBox.IsEnabled = !busy;
    }

    private async void OnRefreshPortsClick(object sender, RoutedEventArgs e) => await RefreshPortsAsync();

    private async void OnInspectClick(object sender, RoutedEventArgs e) =>
        await RunAsync("опрос", async (port, _, ct) =>
        {
            ShowInfo(await _services.Tester.InspectAsync(port, ct));
            ProgressText.Text = string.Empty;
        });

    private async void OnConfigureClick(object sender, RoutedEventArgs e)
    {
        if (ReferenceBox.SelectedItem is not CalibrationReference reference)
        {
            ShowError("Выберите эталон, который загрузить в тестер.");
            return;
        }

        var transport = (TransportBox.SelectedItem as ComboBoxItem)?.Tag as string == "wifi"
            ? TesterTransport.Wifi(SsidBox.Text.Trim(), WifiPasswordBox.Password)
            : TesterTransport.Usb;
        if (transport.Mode == "wifi" && transport.Ssid.Length == 0)
        {
            ShowError("Укажите сеть Wi‑Fi, через которую тестер будет отдавать отметки.");
            return;
        }

        await RunAsync("загрузка эталона", async (port, progress, ct) =>
        {
            var info = await _services.Tester.ConfigureAsync(port, reference, transport, progress, ct);
            ShowInfo(info);
            ProgressText.Text = "эталон загружен";
            ShowSuccess($"Эталон «{reference.Name}» загружен в тестер.");
        });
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

    private async void OnCollectClick(object sender, RoutedEventArgs e) =>
        await RunAsync("приём отметок", async (port, progress, ct) =>
        {
            var report = await _services.Tester.CollectAsync(port, progress, ct);
            ProgressText.Text = string.Empty;

            var text = string.Create(
                CultureInfo.CurrentCulture,
                $"Принято отметок: {report.Accepted}. Уже были: {report.Duplicates}.");
            if (report.Rejected > 0)
            {
                ShowError(text + string.Create(
                    CultureInfo.CurrentCulture,
                    $" Отклонено {report.Rejected}: подпись не сошлась — тестер настроен на другую сеть, загрузите эталон заново."));
            }
            else
            {
                ShowSuccess(text);
            }

            if (report.Accepted > 0)
            {
                _services.NotifyPrecheckChanged();
            }
        });

    private async void OnFirmwareClick(object sender, RoutedEventArgs e) =>
        await RunAsync("обновление прошивки", async (port, progress, ct) =>
        {
            var info = await _services.Tester.UpdateFirmwareAsync(port, progress, ct);
            ShowInfo(info);
            ProgressText.Text = string.Empty;
            ShowSuccess($"Прошивка тестера обновлена до {info.Firmware}.");
        });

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

    private void ShowError(string message)
    {
        PageBar.Severity = InfoBarSeverity.Error;
        PageBar.Message = message;
        PageBar.IsOpen = true;
    }

    private void ShowSuccess(string message)
    {
        PageBar.Severity = InfoBarSeverity.Success;
        PageBar.Message = message;
        PageBar.IsOpen = true;
    }
}
