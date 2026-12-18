using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using ARDU_OTK.Services.Fc;
using ARDU_OTK.Services.Tester;
using ARDU_OTK.Shared.Esc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ARDU_OTK;

/// <summary>Раздел эталона «Регулятор AM32».</summary>
/// <remarks>
/// Раздел — часть содержимого эталона, как параметры и скрипты: задаётся при
/// заведении и клонировании, у записанного эталона только показывается. Другие
/// настройки регулятора — другой эталон: по отпечатку эталона станция узнаёт,
/// чем проверяли регулятор.
/// </remarks>
public sealed partial class ReferenceEditorPage
{
    /// <summary>Поля регулятора в таблице раздела.</summary>
    public ObservableCollection<EscFieldRow> EscFields { get; } = new();

    private bool _readingEsc;

    /// <summary>Раздел можно менять: эталон ещё не записан в реестр и ничего не идёт.</summary>
    private bool EscEditable => _editing is null && !_saving && !_snapshotting && !_readingEsc;

    /// <summary>Тестер в списке выбора: подпись и куда обращаться.</summary>
    private sealed record EscTesterChoice(string Caption, TesterTarget Target);

    /// <summary>Показывает раздел эталона (правка, клон) либо пустой (новый эталон).</summary>
    private void LoadEsc(EscReferenceSection? section, bool editable)
    {
        EscFields.Clear();
        if (section is not null)
        {
            foreach (var field in section.Fields)
            {
                EscFields.Add(new EscFieldRow(field.Offset, field.Value, controlled: true, canEdit: editable));
            }
        }

        EscFirmwareBox.Text = section?.MinFirmware ?? string.Empty;
        RenderEsc();
    }

    private void RenderEsc()
    {
        var editable = EscEditable;
        EscTesterBox.IsEnabled = editable;
        EscReadButton.IsEnabled = editable && _services is not null;
        EscClearButton.IsEnabled = editable && EscFields.Count > 0;
        EscFirmwareBox.IsReadOnly = _editing is not null;
        EscFirmwareBox.IsEnabled = !_saving && !_readingEsc;

        var controlled = EscFields.Count(static f => f.IsControlled);
        EscSummaryText.Text = EscFields.Count == 0
            ? "Раздела нет: тестер регуляторы по этому эталону не проверяет."
            : _editing is not null
                ? string.Create(CultureInfo.CurrentCulture, $"Контролируется полей: {controlled}. Раздел неизменяем: другие настройки регулятора — другой эталон.")
                : string.Create(CultureInfo.CurrentCulture, $"Полей в таблице: {EscFields.Count}, отмечено для контроля: {controlled}. Отметки читаются при сохранении.");
    }

    /// <summary>Список тестеров обновляется при каждом раскрытии: кабель и Wi‑Fi меняются на ходу.</summary>
    private async void OnEscTesterDropDownOpened(object? sender, object e)
    {
        if (_services is null)
        {
            return;
        }

        try
        {
            var previous = (EscTesterBox.SelectedItem as EscTesterChoice)?.Caption;
            var choices = new List<EscTesterChoice>();

            // Порты полётников в список не попадают: открыть их отсюда значило бы
            // оборвать связь стенда с бортом.
            foreach (var port in (await SerialPortCatalog.ListAsync().ConfigureAwait(true))
                         .Where(p => !p.LooksLikeArduPilot && p.PortName != _services.ConnectedPort))
            {
                choices.Add(new EscTesterChoice("кабель · " + port.Caption, TesterTarget.Usb(port.PortName)));
            }

            foreach (var tester in _services.Sync.Testers.Where(static t => t.Online))
            {
                choices.Add(new EscTesterChoice("Wi‑Fi · " + tester.DisplayName, TesterTarget.Network(tester.Control, tester.Mac)));
            }

            EscTesterBox.ItemsSource = choices;
            EscTesterBox.SelectedItem = choices.FirstOrDefault(c => c.Caption == previous)
                ?? (choices.Count == 1 ? choices[0] : null);
        }
        catch (Exception ex)
        {
            ShowError("Список тестеров не получен", ex);
        }
    }

    /// <summary>
    /// «Снять с регулятора»: тестер читает блок настроек, таблица показывает поля
    /// 5–47, отмечены — контролируемые по умолчанию.
    /// </summary>
    private async void OnEscReadClick(object sender, RoutedEventArgs e)
    {
        if (_services is null || !EscEditable)
        {
            return;
        }

        if (EscTesterBox.SelectedItem is not EscTesterChoice choice)
        {
            ShowEscBar(InfoBarSeverity.Warning, "Выберите тестер, к которому подключён образцовый регулятор.");
            return;
        }

        SetReadingEsc(true);
        try
        {
            var progress = new Progress<string>(text => EscProgressText.Text = text);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var read = await _services.Tester.ReadEscAsync(choice.Target, progress, cts.Token).ConfigureAwait(true);

            // Прежние отметки технолога сохраняются, если он снимает повторно.
            var kept = EscFields.Count > 0
                ? EscFields.Where(static f => f.IsControlled).Select(static f => f.Offset).ToHashSet()
                : Am32Eeprom.DefaultControlled.ToHashSet();

            EscFields.Clear();
            for (var offset = Am32Eeprom.FirstSetting; offset <= Am32Eeprom.LastSetting; offset++)
            {
                EscFields.Add(new EscFieldRow(offset, read.Image[offset], kept.Contains(offset), canEdit: true));
            }

            EscFirmwareBox.Text = read.Firmware;
            ShowEscBar(
                InfoBarSeverity.Success,
                string.Create(
                    CultureInfo.CurrentCulture,
                    $"Снято: AM32 {read.Firmware}, ревизия EEPROM {read.EepromVersion}, регулятор {read.DevInfo}, "
                  + $"{(read.Via == "direct" ? "прямое подключение" : "через полётник")}. Отметьте поля, которые тестер должен контролировать."));
        }
        catch (OperationCanceledException)
        {
            ShowEscBar(InfoBarSeverity.Error, "Тестер не ответил за минуту.");
        }
        catch (Exception ex)
        {
            ShowEscBar(InfoBarSeverity.Error, "Регулятор не прочитан: " + ex.Message);
        }
        finally
        {
            SetReadingEsc(false);
        }
    }

    private void OnEscClearClick(object sender, RoutedEventArgs e)
    {
        if (!EscEditable)
        {
            return;
        }

        EscFields.Clear();
        EscFirmwareBox.Text = string.Empty;
        EscBar.IsOpen = false;
        RenderEsc();
        UpdateGate();
    }

    private void SetReadingEsc(bool reading)
    {
        _readingEsc = reading;
        EscProgressPanel.Visibility = reading ? Visibility.Visible : Visibility.Collapsed;
        EscRing.IsActive = reading;
        if (!reading)
        {
            EscProgressText.Text = string.Empty;
        }

        RenderEsc();
        UpdateGate();
    }

    private void ShowEscBar(InfoBarSeverity severity, string message)
    {
        EscBar.Severity = severity;
        EscBar.Message = message;
        EscBar.IsOpen = true;
    }

    /// <summary>Раздел из формы; <c>null</c> — раздела нет (ни одного отмеченного поля).</summary>
    /// <exception cref="ArgumentException">Версия не разбирается.</exception>
    private EscReferenceSection? BuildEscSection() =>
        EscReferenceSection.Create(
            EscFirmwareBox.Text,
            EscFields.Where(static f => f.IsControlled).Select(static f => new EscField(f.Offset, f.Value)));

    /// <summary>Претензии раздела к сохранению — для плашки готовности.</summary>
    private void AddEscProblems(List<string> problems)
    {
        if (_readingEsc)
        {
            problems.Add("идёт чтение регулятора");
        }

        if (EscFirmwareBox.Text.Trim().Length > 0 && Am32Eeprom.ParseVersion(EscFirmwareBox.Text) is null)
        {
            problems.Add("минимальная версия AM32 — в виде 2.18");
        }
    }
}
