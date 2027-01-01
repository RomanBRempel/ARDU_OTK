using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Erp;

namespace ARDU_OTK.Services.Erp;

/// <summary>Прогон, этикетку борта которого просит станция.</summary>
public sealed record LabelRun(long RunId, string UnitId);

/// <summary>Итог нажатия «Печать этикетки».</summary>
/// <param name="Accepted">Strigon ERP поставила этикетку в очередь принтера.</param>
/// <param name="Message">Что сказать оператору.</param>
public sealed record LabelOutcome(bool Accepted, string Message);

/// <summary>
/// Кнопка «Печать этикетки»: просит Strigon ERP напечатать ещё одну этикетку борта
/// текущего прогона. Печатает принтер этикеток ОТК, станция о нём не знает.
/// </summary>
/// <remarks>
/// Адрес и токен — те же, что у выгрузки в ERP. ERP узнаёт борт по прогону станции, а
/// прогон уходит отдельной фоновой выгрузкой и сразу после вердикта может ещё не дойти:
/// тогда ERP отвечает 409, служба подталкивает выгрузку и недолго повторяет запрос.
/// </remarks>
public sealed class ErpLabelService
{
    private const int Attempts = 6;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private readonly SqliteCalibrationStore _store;
    private readonly ErpExportService _export;

    public ErpLabelService(SqliteCalibrationStore store, ErpExportService export)
    {
        _store = store;
        _export = export;
    }

    public async Task<LabelOutcome> PrintAsync(LabelRun run, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        try
        {
            var settings = await _store.GetErpSettingsAsync(ct).ConfigureAwait(false);
            if (!settings.IsConfigured || ErpClient.NormalizeBaseUrl(settings.Url) is null)
            {
                return new LabelOutcome(false, "Этикетку печатает Strigon ERP, а связь с ней не настроена: «Настройки → Выгрузка в ERP».");
            }

            var client = new ErpClient(ErpExportService.Http, settings.Url, settings.Token);
            for (var attempt = 1; ; attempt++)
            {
                var asked = await client.RequestLabelAsync(run.RunId, ct).ConfigureAwait(false);
                if (asked.Ok)
                {
                    return new LabelOutcome(true, asked.Value!.PrinterOnline
                        ? $"Этикетка борта {run.UnitId} отправлена на принтер ОТК."
                        : $"Этикетка борта {run.UnitId} в очереди, но принтер ОТК не на связи: напечатается, если он включится в ближайшие 12 часов.");
                }

                if (asked.Status == HttpStatusCode.Conflict && attempt < Attempts)
                {
                    _export.Nudge();
                    await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
                    continue;
                }

                return new LabelOutcome(false, $"Этикетка борта {run.UnitId} не напечатана. " + asked.Status switch
                {
                    HttpStatusCode.Conflict => "Прогон ещё не дошёл до Strigon ERP, повторите через минуту.",
                    HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => "Strigon ERP ещё не обновлена и не принимает печать со станции.",
                    _ => asked.Error,
                });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new LabelOutcome(false, "Этикетка не напечатана: " + ex.Message);
        }
    }
}
