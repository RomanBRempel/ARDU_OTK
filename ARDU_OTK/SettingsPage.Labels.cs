using System;
using System.Threading.Tasks;
using ARDU_OTK.Services;
using ARDU_OTK.Services.Labels;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Erp;
using ARDU_OTK.Shared.Labels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ARDU_OTK;

/// <summary>Карточка «Печать этикеток»: портал ЕТ и принтер, привязанный к станции по IP.</summary>
public sealed partial class SettingsPage
{
    private bool _labelLoading;

    private async Task LoadLabelsAsync()
    {
        _labelLoading = true;
        try
        {
            // SQLite — не из UI-потока (см. AppServices.InitializeAsync).
            var settings = await Task.Run(() => AppServices.Instance.Store.GetLabelSettingsAsync());
            LabelPortalUrlBox.Text = settings.PortalUrl;
            LabelPortalTokenBox.Password = settings.PortalToken;
            LabelPrinterHostBox.Text = settings.PrinterHost;
            LabelPrinterProtocolBox.SelectedIndex = settings.PrinterProtocol == LabelPrinterProtocol.Raw ? 1 : 0;
            LabelPrinterPortBox.Value = settings.PrinterPort;
            LabelStateText.Text = settings.HasPortal && settings.HasPrinter
                ? "Печать этикеток настроена."
                : "Печать этикеток не настроена: кнопка на главном экране скажет об этом оператору.";
        }
        catch (Exception ex)
        {
            LabelStateText.Text = "Настройка печати не прочитана: " + ex.Message;
        }
        finally
        {
            _labelLoading = false;
        }
    }

    private LabelPrinterProtocol SelectedLabelProtocol =>
        LabelPrinterProtocolBox.SelectedIndex == 1 ? LabelPrinterProtocol.Raw : LabelPrinterProtocol.Ipp;

    /// <summary>Смена протокола ставит его стандартный порт: 631 и 9100 путают чаще всего.</summary>
    private void OnLabelProtocolChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_labelLoading)
        {
            LabelPrinterPortBox.Value = LabelPrinterAddress.DefaultPort(SelectedLabelProtocol);
        }
    }

    /// <returns><c>null</c> — поля неверны, причина уже показана.</returns>
    private LabelPrinterAddress? ReadLabelPrinter()
    {
        int? port = double.IsNaN(LabelPrinterPortBox.Value) ? null : (int)LabelPrinterPortBox.Value;
        var printer = LabelPrinterAddress.Parse(LabelPrinterHostBox.Text, port, SelectedLabelProtocol, out var error);
        if (printer is null)
        {
            LabelStateText.Text = error;
        }

        return printer;
    }

    private async void OnLabelSaveClick(object sender, RoutedEventArgs e)
    {
        var url = LabelPortalUrlBox.Text.Trim();
        if (url.Length > 0 && ErpClient.NormalizeBaseUrl(url) is null)
        {
            LabelStateText.Text = "Адрес портала должен начинаться с https:// — токен станции нельзя слать открытым текстом.";
            return;
        }

        var host = LabelPrinterHostBox.Text.Trim();
        var printer = host.Length == 0 ? null : ReadLabelPrinter();
        if (host.Length > 0 && printer is null)
        {
            return;
        }

        try
        {
            var protocol = SelectedLabelProtocol;
            var settings = new LabelSettings(
                url,
                LabelPortalTokenBox.Password.Trim(),
                printer?.Host ?? string.Empty,
                printer?.Port ?? LabelPrinterAddress.DefaultPort(protocol),
                protocol);
            await Task.Run(() => AppServices.Instance.Store.SaveLabelSettingsAsync(settings));
            LabelStateText.Text = settings.HasPortal && settings.HasPrinter
                ? $"Сохранено: принтер {printer} привязан к станции."
                : "Сохранено, но печать не настроена: нужны адрес портала, токен и IP принтера.";
        }
        catch (Exception ex)
        {
            LabelStateText.Text = "Настройка не сохранена: " + ex.Message;
        }
    }

    private async void OnLabelProbeClick(object sender, RoutedEventArgs e)
    {
        if (ReadLabelPrinter() is not { } printer)
        {
            return;
        }

        var button = (Button)sender;
        button.IsEnabled = false;
        LabelStateText.Text = $"Проверяю принтер {printer}…";
        try
        {
            LabelStateText.Text = await Task.Run(() => LabelPrintService.ProbeAsync(printer));
        }
        finally
        {
            button.IsEnabled = true;
        }
    }
}
