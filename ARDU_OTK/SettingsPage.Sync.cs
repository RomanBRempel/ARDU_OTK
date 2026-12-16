using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using ARDU_OTK.Services;
using ARDU_OTK.Services.Sync;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ARDU_OTK;

/// <summary>Карточка «Обмен со станциями».</summary>
public sealed partial class SettingsPage
{
    private bool _syncLoading;

    private StationSyncService SyncService => AppServices.Instance.Sync;

    private async Task LoadSyncAsync()
    {
        _syncLoading = true;
        try
        {
            SyncToggle.IsOn = await AppServices.Instance.Store.GetSyncEnabledAsync();
        }
        catch (Exception ex)
        {
            SyncStateText.Text = "Настройка обмена не прочитана: " + ex.Message;
        }
        finally
        {
            _syncLoading = false;
        }

        SyncService.StatusChanged += OnSyncStatusChanged;
        RenderSync();
        await RenderFirewallAsync();
    }

    private void UnloadSync() => SyncService.StatusChanged -= OnSyncStatusChanged;

    private void OnSyncStatusChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(RenderSync);

    private void RenderSync()
    {
        SyncStateText.Text = SyncService.State switch
        {
            SyncState.Disabled => "Обмен выключен.",
            SyncState.NoNetwork => "Стенд не подключён к сети ОТК: отметки нечем подписать и проверить.",
            SyncState.PortBusy => "Порт обмена занят: на этом ПК уже запущен ARDU_OTK или другая программа.",
            SyncState.Failing => (SyncService.LastError ?? "Обмен отметками дал сбой.") + " Повтор — автоматически.",
            _ => "Обмен работает.",
        };

        var peers = SyncService.Peers;
        SyncPeersText.Text = SyncService.State != SyncState.Running
            ? string.Empty
            : peers.Count == 0
                ? "Соседние станции пока не найдены."
                : "Соседи: " + string.Join("; ", peers.Select(p =>
                    p.Endpoint.Address
                    + (p.LastError is { } error
                        ? " — ошибка: " + error
                        : p.LastSyncUtc is { } synced
                            ? " — обмен " + synced.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture)
                            : " — ещё не обменивались")));
    }

    private async Task RenderFirewallAsync()
    {
        var status = await FirewallRule.GetStatusAsync();
        FirewallBar.IsOpen = true;
        FirewallButton.IsEnabled = true;
        (FirewallBar.Severity, FirewallBar.Message) = status switch
        {
            FirewallStatus.Allowed => (InfoBarSeverity.Success, "Входящие соединения к ARDU_OTK разрешены."),
            FirewallStatus.Blocked => (InfoBarSeverity.Error, "Брандмауэр запрещает ARDU_OTK входящие соединения (обычно после отказа в окне Windows)."),
            FirewallStatus.NotAllowed => (InfoBarSeverity.Warning, "Разрешения нет: соседи и тестер по Wi‑Fi до этой станции не дозвонятся."),
            _ => (InfoBarSeverity.Informational, "Состояние брандмауэра узнать не удалось."),
        };
        FirewallButton.Visibility = status == FirewallStatus.Allowed ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnSyncToggled(object sender, RoutedEventArgs e)
    {
        if (_syncLoading)
        {
            return;
        }

        try
        {
            await AppServices.Instance.Store.SetSyncEnabledAsync(SyncToggle.IsOn);
            SyncService.Nudge();
        }
        catch (Exception ex)
        {
            SyncStateText.Text = "Настройка не сохранена: " + ex.Message;
        }
    }

    private async void OnFirewallClick(object sender, RoutedEventArgs e)
    {
        FirewallButton.IsEnabled = false;
        try
        {
            if (!await FirewallRule.AllowAsync())
            {
                FirewallBar.Severity = InfoBarSeverity.Warning;
                FirewallBar.Message = "Разрешение не выдано: в окне Windows нажата «Нет». Права администратора нужны один раз.";
                FirewallButton.IsEnabled = true;
                return;
            }
        }
        catch (Exception ex)
        {
            FirewallBar.Severity = InfoBarSeverity.Error;
            FirewallBar.Message = "Правило не поставлено: " + ex.Message;
            FirewallButton.IsEnabled = true;
            return;
        }

        await RenderFirewallAsync();
    }
}
