using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Erp;
using ARDU_OTK.Shared.Labels;

namespace ARDU_OTK.Services.Labels;

/// <summary>Прогон, этикетку борта которого печатает станция.</summary>
public sealed record LabelRun(long RunId, string UnitId, string? BoardUid, string Operator);

/// <summary>Итог нажатия «Печать этикетки».</summary>
/// <param name="Printed">Принтер принял этикетку.</param>
/// <param name="Message">Что сказать оператору.</param>
public sealed record LabelPrintOutcome(bool Printed, string Message);

/// <summary>
/// Повторная печать ЕТ борта текущего прогона: дубликат из портала → принтер станции.
/// </summary>
/// <remarks>
/// <para>
/// Каждое обращение к порталу выпускает дубликат в его журнале. Если PDF получен,
/// а принтер его не напечатал, PDF остаётся у службы: следующее нажатие для того же
/// прогона повторяет печать без нового дубликата. Иначе каждая попытка «дожать»
/// капризный принтер оставляла бы в журнале портала лишний документ.
/// </para>
/// <para>После успешной печати новое нажатие — новая физическая этикетка, значит и новый дубликат.</para>
/// </remarks>
public sealed class LabelPrintService
{
    internal static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private readonly SqliteCalibrationStore _store;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private (long RunId, LabelReprint Label)? _unprinted;

    public LabelPrintService(SqliteCalibrationStore store) => _store = store;

    public async Task<LabelPrintOutcome> PrintAsync(LabelRun run, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (!await _busy.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return new LabelPrintOutcome(false, "Этикетка уже печатается.");
        }

        try
        {
            var settings = await _store.GetLabelSettingsAsync(ct).ConfigureAwait(false);
            if (!settings.HasPortal || ErpClient.NormalizeBaseUrl(settings.PortalUrl) is null)
            {
                return new LabelPrintOutcome(false, "Печать этикеток не настроена: «Настройки → Печать этикеток», адрес портала и токен станции.");
            }

            var printer = LabelPrinterAddress.Parse(settings.PrinterHost, settings.PrinterPort, settings.PrinterProtocol, out var printerError);
            if (printer is null)
            {
                return new LabelPrintOutcome(false, "Принтер этикеток не привязан к станции: " + printerError);
            }

            LabelReprint label;
            var retry = _unprinted is { } pending && pending.RunId == run.RunId;
            if (retry)
            {
                label = _unprinted!.Value.Label;
            }
            else
            {
                var portal = new LabelPortalClient(Http, settings.PortalUrl, settings.PortalToken);
                var reprint = await portal.ReprintAsync(
                    new LabelReprintRequest(run.UnitId, Environment.MachineName, run.Operator, run.RunId, run.BoardUid), ct)
                    .ConfigureAwait(false);
                if (!reprint.Ok)
                {
                    return new LabelPrintOutcome(false, $"Этикетка борта {run.UnitId} не получена: {reprint.Error}");
                }

                label = reprint.Value!;
                _unprinted = (run.RunId, label);
            }

            var printed = await new LabelPrinter(Http)
                .PrintPdfAsync(printer, label.Pdf, $"ET {run.UnitId}", run.Operator, ct)
                .ConfigureAwait(false);
            if (!printed.Ok)
            {
                return new LabelPrintOutcome(false,
                    $"{printed.Error} Дубликат в портале уже выпущен — нажмите ещё раз, когда принтер будет готов: напечатается он же.");
            }

            _unprinted = null;
            var doc = label.DocumentId is null ? string.Empty : $" (дубликат № {label.DocumentId} в портале)";
            return new LabelPrintOutcome(true, $"Этикетка борта {run.UnitId} отправлена на принтер {printer}{doc}.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new LabelPrintOutcome(false, "Этикетка не напечатана: " + ex.Message);
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>Проверка принтера из настроек: связь, модель, понимает ли PDF.</summary>
    public static async Task<string> ProbeAsync(LabelPrinterAddress printer, CancellationToken ct = default)
    {
        var probe = await new LabelPrinter(Http).ProbeAsync(printer, ct).ConfigureAwait(false);
        if (!probe.Ok)
        {
            return probe.Error!;
        }

        var info = probe.Value!;
        if (printer.Protocol == LabelPrinterProtocol.Raw)
        {
            return $"Принтер {printer} отвечает. По RAW станция не узнает, понимает ли он PDF: проверьте первой печатью.";
        }

        var model = info.MakeAndModel is null ? string.Empty : $" — {info.MakeAndModel}";
        var state = info.State is null ? string.Empty : $", {info.State}";
        return info.AcceptsPdf switch
        {
            true => $"Принтер {printer}{model}{state}. PDF принимает — этикетки печатать можно.",
            false => $"Принтер {printer}{model}{state} НЕ принимает PDF: этикетки из портала он не напечатает.",
            null => $"Принтер {printer}{model}{state}. Список форматов не сообщил — проверьте первой печатью.",
        };
    }
}
