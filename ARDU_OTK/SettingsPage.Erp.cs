using System;
using System.Globalization;
using System.Threading.Tasks;
using ARDU_OTK.Services;
using ARDU_OTK.Services.Erp;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Erp;
using Microsoft.UI.Xaml;

namespace ARDU_OTK;

/// <summary>Карточка «Выгрузка в ERP».</summary>
public sealed partial class SettingsPage
{
    private ErpExportService ErpService => AppServices.Instance.Erp;

    private async Task LoadErpAsync()
    {
        try
        {
            // SQLite — не из UI-потока (см. AppServices.InitializeAsync).
            var settings = await Task.Run(() => AppServices.Instance.Store.GetErpSettingsAsync());
            ErpToggle.IsOn = settings.Enabled;
            ErpUrlBox.Text = settings.Url;
            ErpTokenBox.Password = settings.Token;
        }
        catch (Exception ex)
        {
            ErpStateText.Text = "Настройка выгрузки не прочитана: " + ex.Message;
            return;
        }

        ErpService.StatusChanged += OnErpStatusChanged;
        RenderErp();
    }

    private void UnloadErp() => ErpService.StatusChanged -= OnErpStatusChanged;

    private void OnErpStatusChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(RenderErp);

    private void RenderErp()
    {
        ErpStateText.Text = ErpService.State switch
        {
            ErpExportState.Disabled => "Выгрузка выключена — станция работает автономно.",
            ErpExportState.Failing => (ErpService.LastError ?? "Выгрузка не удалась.") + " Данные ждут в реестре станции.",
            _ => ErpService.LastSuccessUtc is { } at
                ? "Всё отправлено, последний обмен " + at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture) + "."
                : "Выгрузка включена.",
        };
    }

    private async void OnErpSaveClick(object sender, RoutedEventArgs e)
    {
        var url = ErpUrlBox.Text.Trim();
        if (ErpToggle.IsOn && ErpClient.NormalizeBaseUrl(url) is null)
        {
            ErpStateText.Text = "Адрес ERP должен начинаться с https:// — токен станции нельзя слать открытым текстом.";
            return;
        }

        try
        {
            var settings = new ErpSettings(ErpToggle.IsOn, url, ErpTokenBox.Password.Trim());
            await Task.Run(() => AppServices.Instance.Store.SaveErpSettingsAsync(settings));
            ErpService.Nudge();
            ErpStateText.Text = settings.IsConfigured ? "Сохранено, отправляю…" : "Сохранено. Выгрузка выключена.";
        }
        catch (Exception ex)
        {
            ErpStateText.Text = "Настройка не сохранена: " + ex.Message;
        }
    }
}
