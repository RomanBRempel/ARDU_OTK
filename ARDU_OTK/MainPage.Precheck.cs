using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ARDU_OTK.Services.Fc;
using ARDU_OTK.Shared.Precheck;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ARDU_OTK;

/// <summary>Отметка предпроверки подключённого борта на карточке порта.</summary>
public sealed partial class MainPage
{
    // UID, для которого загружена отметка. Сменился — отметка устарела: на
    // стапеле уже другая плата, и чужая «✓» на ней — ложь.
    private string? _precheckUid;

    private PrecheckRecord? _precheck;

    private bool _precheckLoaded;

    private bool _precheckRunning;

    /// <summary>
    /// Перерисовывает строку отметки и, если UID сменился, перечитывает отметку из реестра.
    /// </summary>
    /// <remarks>
    /// Вызывается и из <see cref="RenderAll"/>, и с часов индикатора: UID приходит
    /// отдельным сообщением уже после того, как связь объявлена.
    /// </remarks>
    private void RenderPrecheck()
    {
        var connected = _services.IsLinkConnected;
        var uid = connected ? _services.ConnectedBoardUid : null;

        if (!string.Equals(uid, _precheckUid, StringComparison.Ordinal))
        {
            _precheckUid = uid;
            _precheck = null;
            _precheckLoaded = false;
            if (uid is not null)
            {
                _ = LoadPrecheckAsync(uid);
            }
        }

        PrecheckRow.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        if (!connected)
        {
            return;
        }

        PrecheckButton.IsEnabled = uid is not null
            && _selectedReference is not null
            && !_busy
            && !_precheckRunning
            && !_services.IsAcceptanceRunning;

        ToolTipService.SetToolTip(
            PrecheckButton,
            _selectedReference is null
                ? "Выберите эталон: сверять не с чем."
                : "Сверить параметры и прошивку борта с эталоном на этой станции.");

        if (_precheckRunning)
        {
            return;
        }

        if (uid is null)
        {
            SetPrecheckText("Предпроверка: ждём UID платы", "TextFillColorSecondaryBrush", null);
            return;
        }

        if (!_precheckLoaded)
        {
            SetPrecheckText("Предпроверка: …", "TextFillColorSecondaryBrush", null);
            return;
        }

        if (_precheck is not { } record)
        {
            SetPrecheckText("Предпроверка: не проводилась", "TextFillColorSecondaryBrush", "UID платы: " + uid);
            return;
        }

        var when = record.CheckedUtc.ToLocalTime().ToString("dd.MM HH:mm", CultureInfo.CurrentCulture);
        var who = record.Source == PrecheckSources.Esp32
            ? (record.MasterName.Length > 0 ? "тестер · " + record.MasterName : "тестер")
            : "станция";
        // Сервисная проверка параметры не сверяла: ни «годен», ни эталон к ней
        // не относятся — только итог по GPS и компасу.
        if (record.IsService)
        {
            SetPrecheckText(
                $"Сервис {(record.IsPass ? "✓" : "✗")} · {DescribeSensors(record)} · {when} · {who}",
                record.IsPass ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush",
                DescribePrecheck(record, uid));
            return;
        }

        // Регуляторы AM32: эталон полётника к ним не относится.
        if (record.IsEsc)
        {
            SetPrecheckText(
                $"{StationPrecheck.DescribeEsc(record)} · {when} · {who}",
                record.IsPass ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush",
                DescribePrecheck(record, uid));
            return;
        }

        var sameReference = _selectedReference is { } reference
            && string.Equals(record.ReferenceHash, reference.Fingerprint, StringComparison.Ordinal);

        // Отметка по другому эталону не говорит ничего о годности под выбранный:
        // показывается, но без цвета вердикта.
        var text = sameReference
            ? $"Предпроверка {(record.IsPass ? "✓" : "✗")} {when} · {who}"
            : $"Предпроверка по другому эталону · {when}";
        var brush = !sameReference
            ? "TextFillColorSecondaryBrush"
            : record.IsPass ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush";

        SetPrecheckText(text, brush, DescribePrecheck(record, uid));
    }

    private void SetPrecheckText(string text, string brushKey, string? tooltip)
    {
        PrecheckText.Text = text;
        if (Application.Current.Resources.TryGetValue(brushKey, out var brush) && brush is Brush b)
        {
            PrecheckText.Foreground = b;
        }

        ToolTipService.SetToolTip(PrecheckText, tooltip);
    }

    private static string DescribePrecheck(PrecheckRecord record, string uid)
    {
        var sb = new StringBuilder();
        if (record.IsService)
        {
            sb.Append("Сервисная проверка · ").Append(DescribeSensors(record))
                .Append(" · параметры не сверялись");
        }
        else if (record.IsEsc)
        {
            sb.Append(StationPrecheck.DescribeEsc(record));
        }
        else
        {
            sb.Append(record.IsPass ? "Годен" : "Не годен");
        }

        sb.Append(" · ").Append(record.CheckedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
        sb.AppendLine();
        sb.Append(record.Source == PrecheckSources.Esp32 ? "Тестер " : "Станция ").AppendLine(record.DeviceId);
        if (record.MasterName.Length > 0)
        {
            sb.Append("Мастер: ").AppendLine(record.MasterName);
        }
        if (record.Firmware.Length > 0)
        {
            sb.Append("Прошивка: ").AppendLine(record.Firmware);
        }

        sb.Append("UID платы: ").Append(uid);
        if (!record.IsSigned)
        {
            sb.AppendLine().Append("Без подписи сети: отметка местная.");
        }

        // Пометки тестера (kind "note") — не расхождения: «@more» несёт число
        // не поместившихся в отметку, «@time» — что время проверки неизвестно.
        var all = StationPrecheck.ReadDetail(record);
        var mismatches = all.Where(m => m.Kind is not ("note" or "fixed")).ToList();
        var fixedByTester = all.Where(m => m.Kind == "fixed").ToList();
        var notes = all.Where(m => m.Kind == "note").ToList();
        var beyond = notes.Where(n => n.Name == "@more")
            .Sum(n => int.TryParse(n.Actual, NumberStyles.Integer, CultureInfo.InvariantCulture, out var k) ? k : 0);

        foreach (var note in notes.Where(n => n.Name != "@more"))
        {
            sb.AppendLine().Append(note.Actual);
        }

        if (fixedByTester.Count > 0)
        {
            sb.AppendLine().AppendLine().Append("Тестер записал из эталона (").Append(fixedByTester.Count).Append("):");
            foreach (var m in fixedByTester.Take(12))
            {
                sb.AppendLine().Append("• ").Append(m.Name).Append(": было ").Append(m.Actual).Append(", стало ").Append(m.Expected);
            }
        }

        if (mismatches.Count > 0)
        {
            sb.AppendLine().AppendLine().Append("Расхождения (").Append(mismatches.Count + beyond).Append("):");
            foreach (var m in mismatches.Take(12))
            {
                sb.AppendLine().Append("• ").Append(DescribeMismatch(m));
            }

            if (mismatches.Count + beyond > 12)
            {
                sb.AppendLine().Append("… и ещё ").Append(mismatches.Count + beyond - 12);
            }
        }

        return sb.ToString();
    }

    /// <summary>«GPS ✓ · компас ✗» — итог сервисной проверки.</summary>
    private static string DescribeSensors(PrecheckRecord record) =>
        $"GPS {Mark(record.Gps)} · компас {Mark(record.Compass)}";

    private static string Mark(bool? value) => value switch
    {
        true => "✓",
        false => "✗",
        null => "?",
    };

    private static string DescribeMismatch(PrecheckMismatch m) => m.Kind switch
    {
        "firmware" => $"прошивка: {m.Actual ?? "не получена"}, ожидалась {m.Expected}",
        "missing" => $"{m.Name}: нет на борту",
        "extra" => $"{m.Name}: нет в эталоне",
        _ => $"{m.Name}: {m.Actual} вместо {m.Expected}",
    };

    private async Task LoadPrecheckAsync(string uid)
    {
        PrecheckRecord? record = null;
        try
        {
            record = await _services.GetLatestPrecheckAsync(uid).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppendLog(MavSeverity.Error, "Не удалось прочитать отметку предпроверки: " + ex.Message);
        }

        // Пока читали, на стапеле могла смениться плата.
        if (!string.Equals(uid, _precheckUid, StringComparison.Ordinal))
        {
            return;
        }

        _precheck = record;
        _precheckLoaded = true;
        RenderPrecheck();
    }

    private void OnPrecheckChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_precheckUid is { } uid)
        {
            _ = LoadPrecheckAsync(uid);
        }
    });

    private async void OnPrecheckClick(object sender, RoutedEventArgs e)
    {
        if (_selectedReference is not { } reference || _busy || _precheckRunning)
        {
            return;
        }

        _precheckRunning = true;
        SetBusy(true);
        RenderAll();
        SetPrecheckText("Предпроверка: читаем параметры…", "TextFillColorSecondaryBrush", null);

        try
        {
            var progress = new Progress<string>(text => PrecheckText.Text = "Предпроверка: " + text);
            var record = await _services.RunStationPrecheckAsync(reference, progress).ConfigureAwait(true);

            var count = StationPrecheck.ReadDetail(record).Count;
            AppendLog(
                record.IsPass ? MavSeverity.Info : MavSeverity.Warning,
                record.IsPass
                    ? $"Предпроверка: борт {record.BoardUid} совпал с эталоном «{reference.Name}»."
                    : $"Предпроверка: борт {record.BoardUid} не совпал с эталоном «{reference.Name}», расхождений: {count}.");

            if (_precheckUid == record.BoardUid)
            {
                _precheck = record;
                _precheckLoaded = true;
            }
        }
        catch (Exception ex)
        {
            AppendLog(MavSeverity.Error, "Предпроверка не выполнена: " + ex.Message);
        }
        finally
        {
            _precheckRunning = false;
            SetBusy(false);
            RenderAll();
        }
    }
}
