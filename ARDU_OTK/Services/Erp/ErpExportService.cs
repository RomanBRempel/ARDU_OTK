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
    private readonly ErpTesterSightings _sightings;
    private readonly Action? _observeTesters;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _stop = new();
    private Task? _main;

    /// <param name="sightings">Тестеры, услышанные с прошлого доклада.</param>
    /// <param name="observeTesters">Перед докладом: отметить в <paramref name="sightings"/> тестеры, слышимые в сети.</param>
    public ErpExportService(SqliteCalibrationStore store, ErpTesterSightings? sightings = null, Action? observeTesters = null)
    {
        _store = store;
        _sightings = sightings ?? new ErpTesterSightings();
        _observeTesters = observeTesters;
    }

    public event EventHandler? StatusChanged;

    /// <summary>Из ERP пришёл новый выбор режима тестеров: станция доставляет его тестерам.</summary>
    public event EventHandler? TesterModesChanged;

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

        // Режимы тестеров, выбранные слесарями в боте. ERP недоступен — режимы
        // остаются как были: тестеры работают в прежнем.
        var modes = await client.GetTesterModesAsync(ct).ConfigureAwait(false);
        if (!modes.Ok)
        {
            SetStatus(ErpExportState.Failing, "Режимы тестеров не получены: " + modes.Error);
            return false;
        }

        if (await _store.MergeErpTesterModesAsync(modes.Value!, ct).ConfigureAwait(false) > 0)
        {
            TesterModesChanged?.Invoke(this, EventArgs.Empty);
        }

        // Что стоит на тестерах: бот пишет слесарю, дошёл ли его выбор.
        _observeTesters?.Invoke();
        while (_sightings.Take(ErpProtocol.BatchSize) is { Count: > 0 } testers)
        {
            var sent = await client.SendTestersAsync(testers, ct).ConfigureAwait(false);
            if (!sent.Ok)
            {
                SetStatus(ErpExportState.Failing, "Доклад о тестерах не отправлен: " + sent.Error);
                return false;
            }

            _sightings.MarkReported(testers);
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
