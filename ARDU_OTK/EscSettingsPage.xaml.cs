using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using ARDU_OTK.Services;
using ARDU_OTK.Services.Fc;
using ARDU_OTK.Services.Tester;
using ARDU_OTK.Shared.Esc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ARDU_OTK;

/// <summary>
/// «Регуляторы AM32»: действующие настройки регуляторов сети
/// (<see cref="EscSettingsRecord"/>) — снять с образцового регулятора, отметить
/// контролируемые поля и сделать набор действующим.
/// </summary>
/// <remarks>
/// 🔴 Набор — не часть эталона борта (решение 2026-12-18): один на всю сеть,
/// расходится по станциям и доезжает до тестеров сам. Ведёт вошедший
/// пользователь сети — редакция подписывается ключом сети.
/// </remarks>
public sealed partial class EscSettingsPage : Page
{
    private readonly AppServices _services = AppServices.Instance;
    private EscSettingsRecord? _current;
    private bool _busy;

    public EscSettingsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>Поля регулятора в таблице набора.</summary>
    public ObservableCollection<EscFieldRow> Fields { get; } = new();

    /// <summary>Тестер в списке выбора: подпись и куда обращаться.</summary>
    private sealed record TesterChoice(string Caption, TesterTarget Target);

    private bool CanManage => _services.Network.CanManageServiceBoards;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _services.EscSettingsChanged += OnEscSettingsChanged;
        await LoadCurrentAsync(fillForm: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        _services.EscSettingsChanged -= OnEscSettingsChanged;

    // Набор пришёл с соседней станции: показать его, форму не трогать — в ней может быть правка.
    private void OnEscSettingsChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(async () => await LoadCurrentAsync(fillForm: false));

    private async System.Threading.Tasks.Task LoadCurrentAsync(bool fillForm)
    {
        try
        {
            _current = await _services.LoadEscSettingsAsync();
        }
        catch (Exception ex)
        {
            ShowBar(InfoBarSeverity.Error, "Настройки регуляторов не прочитаны: " + ex.Message);
            return;
        }

        var settings = SafeSettings(_current);
        if (_current is null || settings is null)
        {
            CurrentText.Text = "Набора нет: тестеры регуляторы не проверяют.";
            CurrentDetailText.Text = _current is null
                ? string.Empty
                : $"Очищен {_current.ChangedUtc.ToLocalTime():dd.MM.yyyy HH:mm} · станция {_current.ChangedBy}";
        }
        else
        {
            CurrentText.Text = string.Create(
                CultureInfo.CurrentCulture,
                $"{(_current.Note.Length > 0 ? _current.Note + " · " : string.Empty)}полей {settings.Fields.Count}"
              + $"{(settings.MinFirmware.Length > 0 ? " · AM32 не ниже " + settings.MinFirmware : " · версия AM32 не проверяется")}");
            CurrentDetailText.Text = string.Create(
                CultureInfo.CurrentCulture,
                $"Задан {_current.ChangedUtc.ToLocalTime():dd.MM.yyyy HH:mm} · станция {_current.ChangedBy} · отпечаток {settings.Hash[..12]}"
              + $"{(_current.IsSigned ? string.Empty : " · не подписан: станция не в сети, другим станциям не уходит")}");
        }

        if (fillForm)
        {
            Fields.Clear();
            if (settings is not null)
            {
                foreach (var field in settings.Fields)
                {
                    Fields.Add(new EscFieldRow(field.Offset, field.Value, controlled: true, canEdit: true));
                }
            }

            FirmwareBox.Text = settings?.MinFirmware ?? string.Empty;
            NoteBox.Text = _current?.Note ?? string.Empty;
        }

        Render();
    }

    private static EscSettings? SafeSettings(EscSettingsRecord? record)
    {
        try
        {
            return record?.Settings;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private void Render()
    {
        var manage = CanManage;
        TesterBox.IsEnabled = !_busy;
        ReadButton.IsEnabled = !_busy;
        FirmwareBox.IsEnabled = !_busy;
        NoteBox.IsEnabled = !_busy;

        var controlled = Fields.Count(static f => f.IsControlled);
        var versionOk = FirmwareBox.Text.Trim().Length == 0 || Am32Eeprom.ParseVersion(FirmwareBox.Text) is not null;
        SaveButton.IsEnabled = manage && !_busy && controlled > 0 && versionOk;
        ClearButton.IsEnabled = manage && !_busy && _current is { IsCleared: false };

        SummaryText.Text = !manage
            ? "Менять настройки сети может только вошедший пользователь сети ОТК."
            : !versionOk
                ? "Минимальная версия AM32 — в виде 2.18."
                : Fields.Count == 0
                    ? "Снимите настройки с образцового регулятора."
                    : string.Create(CultureInfo.CurrentCulture, $"Полей в таблице: {Fields.Count}, отмечено для контроля: {controlled}.");
    }

    private void OnFormChanged(object sender, TextChangedEventArgs e) => Render();

    /// <summary>Список тестеров обновляется при каждом раскрытии: кабель и Wi‑Fi меняются на ходу.</summary>
    private async void OnTesterDropDownOpened(object? sender, object e)
    {
        try
        {
            var previous = (TesterBox.SelectedItem as TesterChoice)?.Caption;
            var choices = new List<TesterChoice>();

            // Порты полётников в список не попадают: открыть их отсюда значило бы
            // оборвать связь стенда с бортом.
            foreach (var port in (await SerialPortCatalog.ListAsync().ConfigureAwait(true))
                         .Where(p => !p.LooksLikeArduPilot && p.PortName != _services.ConnectedPort))
            {
                choices.Add(new TesterChoice("кабель · " + port.Caption, TesterTarget.Usb(port.PortName)));
            }

            foreach (var tester in _services.Sync.Testers.Where(static t => t.Online))
            {
                choices.Add(new TesterChoice("Wi‑Fi · " + tester.DisplayName, TesterTarget.Network(tester.Control, tester.Mac)));
            }

            TesterBox.ItemsSource = choices;
            TesterBox.SelectedItem = choices.FirstOrDefault(c => c.Caption == previous)
                ?? (choices.Count == 1 ? choices[0] : null);
        }
        catch (Exception ex)
        {
            ShowBar(InfoBarSeverity.Error, "Список тестеров не получен: " + ex.Message);
        }
    }

    /// <summary>
    /// «Снять с регулятора»: тестер читает блок настроек, таблица показывает поля
    /// 5–47, отмечены — контролируемые по умолчанию (или прежние отметки).
    /// </summary>
    private async void OnReadClick(object sender, RoutedEventArgs e)
    {
        if (TesterBox.SelectedItem is not TesterChoice choice)
        {
            ShowBar(InfoBarSeverity.Warning, "Выберите тестер, к которому подключён образцовый регулятор.");
            return;
        }

        SetBusy(true, "читаем регулятор…");
        try
        {
            var progress = new Progress<string>(text => ProgressText.Text = text);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var read = await _services.Tester.ReadEscAsync(choice.Target, progress, cts.Token).ConfigureAwait(true);

            var kept = Fields.Count > 0
                ? Fields.Where(static f => f.IsControlled).Select(static f => f.Offset).ToHashSet()
                : Am32Eeprom.DefaultControlled.ToHashSet();

            Fields.Clear();
            for (var offset = Am32Eeprom.FirstSetting; offset <= Am32Eeprom.LastSetting; offset++)
            {
                Fields.Add(new EscFieldRow(offset, read.Image[offset], kept.Contains(offset), canEdit: true));
            }

            FirmwareBox.Text = read.Firmware;
            ShowBar(
                InfoBarSeverity.Success,
                string.Create(
                    CultureInfo.CurrentCulture,
                    $"Снято: AM32 {read.Firmware}, ревизия EEPROM {read.EepromVersion}, регулятор {read.DevInfo}, "
                  + $"{(read.Via == "direct" ? "прямое подключение" : "через полётник")}. Отметьте поля и сделайте набор действующим."));
        }
        catch (OperationCanceledException)
        {
            ShowBar(InfoBarSeverity.Error, "Тестер не ответил за минуту.");
        }
        catch (Exception ex)
        {
            ShowBar(InfoBarSeverity.Error, "Регулятор не прочитан: " + ex.Message);
        }
        finally
        {
            SetBusy(false, string.Empty);
        }
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        EscSettings? settings;
        try
        {
            settings = EscSettings.Create(
                FirmwareBox.Text,
                Fields.Where(static f => f.IsControlled).Select(static f => new EscField(f.Offset, f.Value)));
        }
        catch (ArgumentException ex)
        {
            ShowBar(InfoBarSeverity.Warning, ex.Message);
            return;
        }

        if (settings is null)
        {
            ShowBar(InfoBarSeverity.Warning, "Отметьте хотя бы одно поле.");
            return;
        }

        await SaveAsync(settings, "Набор действует в сети: станции и тестеры получат его при ближайшем обмене.");
    }

    private async void OnClearClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Очистить настройки регуляторов?",
            Content = "Тестеры всей сети перестанут проверять регуляторы, пока не будет задан новый набор.",
            PrimaryButtonText = "Очистить",
            CloseButtonText = "Отмена",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        await SaveAsync(null, "Набор очищен: тестеры регуляторы не проверяют.");
    }

    private async System.Threading.Tasks.Task SaveAsync(EscSettings? settings, string done)
    {
        SetBusy(true, "сохраняем…");
        try
        {
            await _services.SaveEscSettingsAsync(settings, NoteBox.Text);
            ShowBar(InfoBarSeverity.Success, done);
        }
        catch (Exception ex)
        {
            ShowBar(InfoBarSeverity.Error, "Не сохранено: " + ex.Message);
        }
        finally
        {
            SetBusy(false, string.Empty);
        }

        await LoadCurrentAsync(fillForm: settings is null);
    }

    private void SetBusy(bool busy, string text)
    {
        _busy = busy;
        ProgressPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Ring.IsActive = busy;
        ProgressText.Text = text;
        Render();
    }

    private void ShowBar(InfoBarSeverity severity, string message)
    {
        PageBar.Severity = severity;
        PageBar.Message = message;
        PageBar.IsOpen = true;
    }
}
