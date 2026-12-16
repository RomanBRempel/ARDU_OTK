using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Erp;

namespace ARDU_OTK.Services.Erp;

public enum ErpExportState
{
    /// <summary>Выгрузка выключена или не настроена — станция работает автономно, как всегда.</summary>
    Disabled,

    /// <summary>Всё отправлено.</summary>
    UpToDate,

    /// <summary>Последняя попытка не удалась; данные ждут в реестре станции.</summary>
    Failing,
}

/// <summary>
/// Фоновая выгрузка прогонов и отметок предпроверки в Strigon ERP
/// (журнал и статистика ОТК).
/// </summary>
/// <remarks>
/// <para>
/// 🔴 Выгрузка не имеет права влиять на работу станции. Поэтому она: только
/// читает реестр (и пишет свои курсоры), работает в своём потоке, не держит
/// ни COM-порт, ни прогон, глотает и показывает любую свою ошибку, а без
/// настройки ничего не делает. Нет сети или ERP — данные остаются в реестре и
/// уходят позже: очередь — это сам реестр (см. <see cref="SqliteCalibrationStore"/>, ERP).
/// </para>
/// <para>
/// Повтор отправки безопасен: ERP узнаёт прогон по паре (станция, номер),
/// отметку — по GUID. Поэтому курсор двигается только после ответа ERP, и
/// обрыв между отправкой и ответом даёт повтор, а не потерю.
/// </para>
/// </remarks>
public sealed class ErpExportService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);

    internal static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private readonly SqliteCalibrationStore _store;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _stop = new();
    private Task? _main;

    public ErpExportService(SqliteCalibrationStore store)
    {
        _store = store;
    }

    public event EventHandler? StatusChanged;

    public ErpExportState State { get; private set; } = ErpExportState.Disabled;

    public string? LastError { get; private set; }

    public DateTimeOffset? LastSuccessUtc { get; private set; }

    public void Start() => _main ??= Task.Run(() => RunAsync(_stop.Token));

    /// <summary>Новый прогон, отметка или настройка: отправить сейчас, не дожидаясь такта.</summary>
    public void Nudge() => _wake.Release();

    public void Stop() => _stop.Cancel();

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var wait = Interval;
            try
            {
                if (!await ExportOnceAsync(ct).ConfigureAwait(false))
                {
                    wait = RetryAfterFailure;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Любая неожиданность — в статус, а не наверх: станция работает дальше.
                SetStatus(ErpExportState.Failing, "Выгрузка в ERP: " + ex.Message);
                wait = RetryAfterFailure;
            }

            try
            {
                await _wake.WaitAsync(wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <returns><c>false</c> — попытка не удалась, повторить позже.</returns>
    private async Task<bool> ExportOnceAsync(CancellationToken ct)
    {
        var settings = await _store.GetErpSettingsAsync(ct).ConfigureAwait(false);
        if (!settings.IsConfigured || ErpClient.NormalizeBaseUrl(settings.Url) is null)
        {
            SetStatus(ErpExportState.Disabled, null);
            return true;
        }

        var client = new ErpClient(Http, settings.Url, settings.Token);

        while (true)
        {
            var (runs, lastId) = await _store.ListRunsForErpAsync(ErpProtocol.BatchSize, ct).ConfigureAwait(false);
            if (runs.Count == 0)
            {
                break;
            }

            var sent = await client.SendRunsAsync(runs, ct).ConfigureAwait(false);
            if (!sent.Ok)
            {
                SetStatus(ErpExportState.Failing, "Прогоны не отправлены: " + sent.Error);
                return false;
            }

            await _store.SetErpRunCursorAsync(lastId, ct).ConfigureAwait(false);
        }

        while (true)
        {
            var (prechecks, lastRowId) = await _store.ListPrechecksForErpAsync(ErpProtocol.BatchSize, ct).ConfigureAwait(false);
            if (prechecks.Count == 0)
            {
                break;
            }

            var sent = await client.SendPrechecksAsync(prechecks, ct).ConfigureAwait(false);
            if (!sent.Ok)
            {
                SetStatus(ErpExportState.Failing, "Отметки предпроверки не отправлены: " + sent.Error);
                return false;
            }

            await _store.SetErpPrecheckCursorAsync(lastRowId, ct).ConfigureAwait(false);
        }

        LastSuccessUtc = DateTimeOffset.UtcNow;
        SetStatus(ErpExportState.UpToDate, null);
        return true;
    }

    private void SetStatus(ErpExportState state, string? error)
    {
        State = state;
        LastError = error;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}
