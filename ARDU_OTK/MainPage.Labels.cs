using System;
using ARDU_OTK.Services.Fc;
using ARDU_OTK.Services.Labels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ARDU_OTK;

/// <summary>Кнопка «Печать этикетки»: повторная печать ЕТ борта текущего прогона.</summary>
public sealed partial class MainPage
{
    /// <summary>Номер борта, с которым открыт текущий прогон.</summary>
    private string _runUnitId = string.Empty;

    /// <summary>
    /// Прогон, этикетку которого печатает кнопка: последний закрытый с вердиктом ГОДЕН.
    /// <c>null</c> — печатать нечего.
    /// </summary>
    /// <remarks>
    /// Оператор не выбирает, что печатать: печатается текущий прогон. Новый прогон,
    /// отказ или смена номера борта сбрасывают его — иначе кнопка напечатала бы
    /// этикетку предыдущего борта на следующий.
    /// </remarks>
    private LabelRun? _labelRun;

    private bool _labelPrinting;

    private void ForgetLabelRun()
    {
        _labelRun = null;
        RenderLabelButton();
    }

    private void RememberLabelRun(long runId, bool passed)
    {
        _labelRun = passed && runId != 0 && _runUnitId.Length > 0
            ? new LabelRun(runId, _runUnitId, _services.ConnectedBoardUid, _settings.DefaultOperator)
            : null;
        RenderLabelButton();
    }

    /// <summary>Номер борта в поле сменился — этикетка прежнего борта больше не «текущая».</summary>
    private void ForgetLabelRunIfUnitChanged()
    {
        if (_labelRun is { } run && !string.Equals(run.UnitId, UnitIdBox.Text.Trim(), StringComparison.Ordinal))
        {
            ForgetLabelRun();
        }
    }

    private void RenderLabelButton()
    {
        PrintLabelButton.IsEnabled = _labelRun is not null && !_labelPrinting;
        ToolTipService.SetToolTip(PrintLabelButton, _labelRun is { } run
            ? $"Повторно напечатать этикетку (ЕТ) борта {run.UnitId} на принтере станции."
            : "Этикетка печатается для борта текущего прогона после вердикта ГОДЕН.");
    }

    private async void OnPrintLabelClick(object sender, RoutedEventArgs e)
    {
        if (_labelRun is not { } run || _labelPrinting)
        {
            return;
        }

        _labelPrinting = true;
        RenderLabelButton();
        LabelBar.Severity = InfoBarSeverity.Informational;
        LabelBar.Message = $"Печатаю этикетку борта {run.UnitId}…";
        LabelBar.IsOpen = true;
        try
        {
            var outcome = await _services.Labels.PrintAsync(run).ConfigureAwait(true);
            LabelBar.Severity = outcome.Printed ? InfoBarSeverity.Success : InfoBarSeverity.Error;
            LabelBar.Message = outcome.Message;
            AppendLog(outcome.Printed ? MavSeverity.Info : MavSeverity.Warning, outcome.Message);
        }
        finally
        {
            _labelPrinting = false;
            RenderLabelButton();
        }
    }
}
