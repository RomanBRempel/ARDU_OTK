using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Services.Erp;
using ARDU_OTK.Services.Labels;
using ARDU_OTK.Services.Fc;
using ARDU_OTK.Services.Fc.Mavlink;
using ARDU_OTK.Services.Network;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Esc;
using ARDU_OTK.Shared.Erp;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Services;

/// <summary>
/// Корень композиции приложения: пути к данным, реестр прогонов, обновления
/// и запуск процедур работы с полётным контроллером.
/// </summary>
/// <remarks>
/// Здесь же замыкается блокировка обновления. <see cref="UpdateService.IsBusy"/>
/// по умолчанию всегда возвращает «свободен», поэтому без этой связки Velopack
/// имеет право подменить файлы и перезапустить процесс посреди записи в плату.
/// Перезапуск между <c>PARAM_SET</c> и его проверочным чтением оставляет борт
/// частично записанным, и оператор не может узнать, что успело примениться.
/// </remarks>
public sealed class AppServices
{
    private static AppServices? _instance;

    private volatile bool _procedureRunning;

    private AppServices()
    {
        Updates = new UpdateService();

        // Путь к данным выбирается по факту установки, а не по символу сборки:
        // Release, запущенный из bin, обязан работать с отладочным хранилищем.
        var isInstalled = Updates.State != UpdateState.NotInstalled;

        Paths = AppPaths.ForInstallState(isInstalled);
        Paths.EnsureCreated();

        Store = new SqliteCalibrationStore(Paths, Updates.CurrentVersion ?? "0.0.0-dev");
        Network = new NetworkService(Store);
        Tester = new Tester.TesterService(Store, Paths.DataRoot);
        Sync = new Sync.StationSyncService(Store, () => PrecheckChanged?.Invoke(this, EventArgs.Empty));
        Sync.MastersChanged += (_, _) => MastersChanged?.Invoke(this, EventArgs.Empty);
        Sync.ServiceBoardsChanged += (_, _) => ServiceBoardsChanged?.Invoke(this, EventArgs.Empty);
        Sync.EscSettingsChanged += (_, _) => EscSettingsChanged?.Invoke(this, EventArgs.Empty);

        // Список сервисных бортов, настройки регуляторов AM32 и режим мастера
        // доезжают до тестеров в Wi‑Fi сами: при их смене и когда тестер в
        // сигнале о себе называет другой отпечаток, набор или режим.
        ServiceBoardsChanged += (_, _) => PushTesterSettingsSoon();
        EscSettingsChanged += (_, _) => PushTesterSettingsSoon();
        TesterModesChanged += (_, _) => PushTesterSettingsSoon();
        Sync.TestersChanged += (_, _) => PushTesterSettingsSoon();

        // Доклад в ERP: какие тестеры станция слышала и что на них стоит.
        Tester.Seen += (_, info) => TesterSightings.Observe(new ErpTesterReport(
            info.Mac, DateTimeOffset.UtcNow, info.Name, info.MasterId, info.Mode, info.Firmware));
        Erp = new ErpExportService(Store, TesterSightings, ObserveNetworkTesters);
        Erp.TesterModesChanged += (_, _) => TesterModesChanged?.Invoke(this, EventArgs.Empty);
        Labels = new LabelPrintService(Store);

        // Своя новая отметка — повод сразу разослать маяк, а не ждать такта.
        PrecheckChanged += (_, _) => Sync.Nudge();
        PrecheckChanged += (_, _) => Erp.Nudge();

        Updates.IsBusy = () =>
        {
            try
            {
                return _procedureRunning || Store.HasOpenRun;
            }
            catch
            {
                // Не смогли определить состояние — считаем стенд занятым.
                // Ошибиться в эту сторону безопасно, в обратную — нет.
                return true;
            }
        };
    }

    public static AppServices Instance => _instance ??= new AppServices();

    public UpdateService Updates { get; }

    public AppPaths Paths { get; }

    public SqliteCalibrationStore Store { get; }

    /// <summary>Сеть ОТК: пакет администратора, вход пользователя.</summary>
    public NetworkService Network { get; }

    /// <summary>Тестер ESP32: настройка, отметки, прошивка.</summary>
    public Tester.TesterService Tester { get; }

    /// <summary>Обмен отметками со станциями в локальной сети и приём от тестеров по Wi‑Fi.</summary>
    public Sync.StationSyncService Sync { get; }

    /// <summary>Выгрузка в Strigon ERP (журнал ОТК). Без настройки ничего не делает.</summary>
    public ErpExportService Erp { get; }

    /// <summary>Повторная печать ЕТ из портала на принтер, привязанный к станции.</summary>
    public LabelPrintService Labels { get; }

    /// <summary>
    /// Идёт процедура либо открыт прогон: стенд нельзя ни обновлять, ни
    /// передавать другому пользователю.
    /// </summary>
    public bool IsBusy => _procedureRunning || Store.HasOpenRun;

    /// <summary>
    /// Готовит хранилище и закрывает прогоны, брошенные предыдущим запуском
    /// процесса, — в том числе прерванные обновлением.
    /// </summary>
    /// <remarks>
    /// 🔴 Работа с SQLite вынесена в пул потоков намеренно. Первое обращение к
    /// нативной части SQLite из UI-потока WinUI (STA) убивает процесс с
    /// 0xC000027B: управляемого исключения не возникает, обработчики
    /// <see cref="Application.UnhandledException"/> и try/catch не срабатывают,
    /// в журнале Windows остаётся только stowed exception. Проверено бисекцией:
    /// тот же код через <see cref="Task.Run(Func{Task})"/> отрабатывает штатно.
    /// Не «упрощать», убирая обёртку.
    /// <para>
    /// Выполняется один раз за процесс: хранилище нужно и экрану входа, и
    /// рабочему экрану, а уборка брошенных прогонов при повторе закрыла бы
    /// прогон, начатый уже в этом запуске.
    /// </para>
    /// </remarks>
    public Task InitializeAsync(CancellationToken ct = default) => _initialization ??= Task.Run(
        async () =>
        {
            await Store.InitializeAsync(ct).ConfigureAwait(false);
            await Store.SweepAbandonedRunsAsync(ct).ConfigureAwait(false);

            // Обмен со станциями — только после миграций: служба сразу читает реестр.
            Sync.Start();
            Erp.Start();
        },
        ct);

    private Task? _initialization;

    /// <summary>Выполняет серийную калибровку компаса на подключённом борту.</summary>
    public async Task<CalibrationRunResult> RunCompassCalibrationAsync(
        CalibrationRequest request,
        ICalibrationProgress progress,
        CancellationToken ct)
    {
        _procedureRunning = true;
        try
        {
            // Порт открывается монопольно: наблюдательное соединение нужно
            // закрыть, иначе процедура не откроет тот же COM-порт.
            await DisconnectAsync().ConfigureAwait(false);

            // Как и InitializeAsync — только не в UI-потоке: процедура пишет в
            // SQLite и работает с портом, а первое обращение к нативной части
            // SQLite из STA-потока WinUI роняет процесс без исключения.
            return await Task.Run(
                async () =>
                {
                    var link = new SerialVehicleLink();
                    await using (link.ConfigureAwait(false))
                    {
                        var job = new SerialCompassCalibrationJob(
                            link, Store, progress, new CalibrationTolerances());
                        return await job.RunAsync(request, ct).ConfigureAwait(false);
                    }
                },
                ct).ConfigureAwait(false);
        }
        finally
        {
            _procedureRunning = false;
            Erp.Nudge();
        }
    }

    /// <summary>
    /// Повторно записывает на борт эталонные значения параметров, не прошедших
    /// проверку.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 🔴 Вердикт прогона это действие <b>не меняет</b>. Прогон, на котором борт
    /// не принял значение, остаётся проваленным: изделие сдаётся повторным
    /// прогоном целиком, а не подкруткой отдельных параметров задним числом.
    /// Иначе в реестре появилась бы плата, «прошедшая» проверку, которую она не
    /// проходила.
    /// </para>
    /// <para>
    /// Попытка ложится в тот же прогон отдельными записями аудита. Молчаливая
    /// перезапись оставила бы борт с иными значениями, чем те, по которым
    /// закрыт прогон, — и расхождение всплыло бы только при разборе рекламации.
    /// </para>
    /// <para>
    /// Порт открывается заново: к моменту нажатия кнопки соединение прогона уже
    /// закрыто, а наблюдательное могло быть поднято на том же порту — его
    /// приходится погасить, потому что COM открывается монопольно.
    /// </para>
    /// </remarks>
    /// <param name="runId">Прогон, в который лягут записи аудита. <c>0</c> — прогон не открывался, аудит пропускается.</param>
    /// <param name="portName">Порт борта.</param>
    /// <param name="mismatches">Что перезаписать.</param>
    /// <param name="progress">Куда сообщать ход; может быть <c>null</c>.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Исход по каждому имени в порядке входного списка.</returns>
    public async Task<IReadOnlyList<ParamWriteRecord>> RewriteFromReferenceAsync(
        long runId,
        string portName,
        IReadOnlyList<ParamMismatch> mismatches,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        ArgumentNullException.ThrowIfNull(mismatches);

        if (mismatches.Count == 0)
        {
            return Array.Empty<ParamWriteRecord>();
        }

        _procedureRunning = true;
        try
        {
            await DisconnectAsync().ConfigureAwait(false);

            return await Task.Run(
                async () =>
                {
                    var records = new List<ParamWriteRecord>(mismatches.Count);

                    var link = new SerialVehicleLink();
                    await using (link.ConfigureAwait(false))
                    {
                        await link.ConnectAsync(portName, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                        if (!link.IsConnected)
                        {
                            throw new VehicleLinkException(
                                $"Порт {portName} открыт, но HEARTBEAT не получен: перезаписывать нечего и некуда.");
                        }

                        foreach (var mismatch in mismatches)
                        {
                            ct.ThrowIfCancellationRequested();
                            progress?.Report($"Запись {mismatch.Name}…");

                            var record = await RewriteOneAsync(link, mismatch, ct).ConfigureAwait(false);
                            records.Add(record);

                            if (runId > 0)
                            {
                                try
                                {
                                    await Store.RecordWriteAsync(runId, record, ct).ConfigureAwait(false);
                                }
                                catch (CalibrationStoreException ex)
                                {
                                    // Отказ реестра не отменяет уже выполненную
                                    // запись в борт и не должен её скрыть.
                                    progress?.Report($"Аудит {mismatch.Name} не записан: {ex.Message}");
                                }
                            }
                        }
                    }

                    return (IReadOnlyList<ParamWriteRecord>)records;
                },
                ct).ConfigureAwait(false);
        }
        finally
        {
            _procedureRunning = false;
        }
    }

    /// <summary>
    /// Одна повторная запись: пишем и тут же проверяем независимым чтением.
    /// </summary>
    /// <remarks>
    /// Эхо <c>PARAM_SET</c> подтверждением не считается — оно широковещательное
    /// и приходит с недостоверным индексом. Провалившаяся повторная запись
    /// возвращается исходом <see cref="WriteOutcome.Mismatch"/>, а не
    /// исключением: оператору нужен результат по всем именам, а не останов на
    /// первом упрямом.
    /// </remarks>
    private static async Task<ParamWriteRecord> RewriteOneAsync(
        SerialVehicleLink link,
        ParamMismatch mismatch,
        CancellationToken ct)
    {
        double? before = null;
        try
        {
            var current = await link.ReadParamAsync(mismatch.Name, ct).ConfigureAwait(false);
            before = current.Value;

            await link.WriteParamAsync(mismatch.Name, (float)mismatch.Expected, current.Type, ct)
                .ConfigureAwait(false);

            var readBack = await link.ReadParamAsync(mismatch.Name, ct).ConfigureAwait(false);

            var accepted = ReferenceParamFile.ValuesEqual(mismatch.Expected, readBack);

            return new ParamWriteRecord(
                mismatch.Name,
                before,
                mismatch.Expected,
                readBack.Value,
                accepted ? WriteOutcome.Verified : WriteOutcome.Mismatch,
                DateTimeOffset.UtcNow);
        }
        catch (VehicleLinkException)
        {
            return new ParamWriteRecord(
                mismatch.Name,
                before,
                mismatch.Expected,
                null,
                WriteOutcome.Failed,
                DateTimeOffset.UtcNow);
        }
    }

    /// <inheritdoc cref="InitializeAsync"/>
    public Task<IReadOnlyList<RunSummary>> LoadHistoryAsync() => Task.Run(() => Store.ListRunsAsync());

    /// <inheritdoc cref="InitializeAsync"/>
    public Task<IReadOnlyList<CalibrationReference>> LoadReferencesAsync() =>
        Task.Run(() => Store.ListReferencesAsync());

    /// <summary>Справочник сервисных бортов изменился: здесь или пришёл с соседней станции.</summary>
    public event EventHandler? ServiceBoardsChanged;

    public Task<IReadOnlyList<ServiceBoardRecord>> LoadServiceBoardsAsync() =>
        Task.Run(() => Store.ListServiceBoardsAsync());

    /// <summary>
    /// Ставит борт в сервис (<paramref name="isActive"/>) или выводит из него.
    /// Редакция подписывается ключом сети, расходится по станциям и доезжает до тестеров.
    /// </summary>
    public async Task<ServiceBoardRecord> SaveServiceBoardAsync(string boardUid, string note, bool isActive, CancellationToken ct = default)
    {
        if (!Network.CanManageServiceBoards)
        {
            throw new UnauthorizedAccessException("Список сервисных бортов ведёт вошедший пользователь сети.");
        }

        var network = await Task.Run(() => Store.GetNetworkStateAsync(ct), ct).ConfigureAwait(false);
        var key = PrecheckSignature.DeriveKey(network.NetworkCode);
        var saved = await Task.Run(() => Store.SaveServiceBoardAsync(boardUid, note, isActive, key, ct), ct).ConfigureAwait(false);
        ServiceBoardsChanged?.Invoke(this, EventArgs.Empty);
        Sync.Nudge();
        return saved;
    }

    /// <summary>Настройки регуляторов AM32 сети изменились: здесь или пришли с соседней станции.</summary>
    public event EventHandler? EscSettingsChanged;

    public Task<EscSettingsRecord?> LoadEscSettingsAsync() => Task.Run(() => Store.GetEscSettingsAsync());

    /// <summary>
    /// Новые настройки регуляторов AM32 сети (<c>null</c> — очистить: регуляторы
    /// не проверяются). Редакция подписывается ключом сети, расходится по
    /// станциям и доезжает до тестеров.
    /// </summary>
    public async Task<EscSettingsRecord> SaveEscSettingsAsync(EscSettings? settings, string note, CancellationToken ct = default)
    {
        if (!Network.CanManageServiceBoards)
        {
            throw new UnauthorizedAccessException("Настройки регуляторов AM32 ведёт вошедший пользователь сети.");
        }

        var network = await Task.Run(() => Store.GetNetworkStateAsync(ct), ct).ConfigureAwait(false);
        var key = PrecheckSignature.DeriveKey(network.NetworkCode);
        var saved = await Task.Run(() => Store.SaveEscSettingsAsync(settings, note, key, ct), ct).ConfigureAwait(false);
        EscSettingsChanged?.Invoke(this, EventArgs.Empty);
        Sync.Nudge();
        return saved;
    }

    private readonly SemaphoreSlim _settingsPush = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _servicePushAttempts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Не чаще: тестер, который список не принимает, не дёргается на каждый свой сигнал.</summary>
    private static readonly TimeSpan ServicePushRetry = TimeSpan.FromSeconds(60);

    private int _servicePushAgain;
    private int _servicePushRetryScheduled;

    private void PushTesterSettingsSoon() => _ = Task.Run(PushTesterSettingsAsync);

    /// <summary>Тестеры, услышанные с прошлого доклада в ERP.</summary>
    public ErpTesterSightings TesterSightings { get; } = new();

    /// <summary>Режим тестеров какого-то мастера сменился: пришёл из ERP или выбран здесь.</summary>
    public event EventHandler? TesterModesChanged;

    private void ObserveNetworkTesters()
    {
        foreach (var tester in Sync.Testers)
        {
            TesterSightings.Observe(new ErpTesterReport(
                tester.Mac, tester.LastSeenUtc, tester.Name, tester.MasterId, tester.Mode, tester.Firmware));
        }
    }

    public Task<IReadOnlyDictionary<Guid, TesterModeSetting>> LoadTesterModesAsync() =>
        Task.Run(() => Store.ListTesterModesAsync());

    /// <summary>
    /// Режим тестеров мастера выбран на этой станции. Он новее любого выбора из
    /// ERP и доезжает до тестеров мастера: в Wi‑Fi — сразу, на кабеле — при
    /// «Применить» и «Забрать отметки».
    /// </summary>
    public async Task<TesterModeSetting> SaveTesterModeAsync(Guid masterId, string mode, CancellationToken ct = default)
    {
        var saved = await Task.Run(() => Store.SaveLocalTesterModeAsync(masterId, mode, ct), ct).ConfigureAwait(false);
        TesterModesChanged?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    /// <summary>
    /// Досылает тестерам в сети список сервисных бортов, если у них другой, и
    /// режим мастера, если выбор станции новее (<see cref="TesterModeSync.ModeToDeliver"/>).
    /// </summary>
    /// <remarks>
    /// 🔴 Сигнал тестера вызывает <see cref="ARDU_OTK.Services.Sync.StationSyncService.TestersChanged"/>
    /// только при перемене его сведений, поэтому на «следующий сигнал» повтор
    /// не опирается: запрос во время отправки ставит ещё один проход, а тестер,
    /// оставшийся с другим списком, — отложенный повтор. Ошибки не всплывают:
    /// это фоновая доставка, экран тестеров показывает итог по отпечатку.
    /// </remarks>
    private async Task PushTesterSettingsAsync()
    {
        if (!await _settingsPush.WaitAsync(0).ConfigureAwait(false))
        {
            Interlocked.Exchange(ref _servicePushAgain, 1);
            return;
        }

        var pending = false;
        try
        {
            do
            {
                Interlocked.Exchange(ref _servicePushAgain, 0);
                pending = false;
                var (_, hash) = await Tester.GetServiceListAsync().ConfigureAwait(false);
                var (escId, _, _) = await Tester.GetEscSettingsForTesterAsync().ConfigureAwait(false);
                var modes = await Store.ListTesterModesAsync().ConfigureAwait(false);
                foreach (var tester in Sync.Testers)
                {
                    var listDiffers = tester.ServiceHash is not null && tester.ServiceHash != hash;
                    var escDiffers = tester.EscId is not null && tester.EscId != escId;
                    var modeDiffers = TesterModeSync.MasterKey(tester.MasterId) is { } master
                        && modes.TryGetValue(master, out var setting)
                        && TesterModeSync.ModeToDeliver(setting, tester.Mode, tester.ModeSetAtUnixMs) is not null;
                    if (!tester.Online || !(listDiffers || escDiffers || modeDiffers))
                    {
                        continue;
                    }

                    var now = DateTimeOffset.UtcNow;
                    if (_servicePushAttempts.TryGetValue(tester.Mac, out var last) && now - last < ServicePushRetry)
                    {
                        pending = true;
                        continue;
                    }

                    _servicePushAttempts[tester.Mac] = now;
                    try
                    {
                        await Tester.SyncSettingsAsync(ARDU_OTK.Services.Tester.TesterTarget.Network(tester.Control, tester.Mac)).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // Сигнал тестера ещё не сменил отпечаток — повтор по таймеру.
                        pending = true;
                        System.Diagnostics.Debug.WriteLine($"[service list] {tester.Mac}: {ex.Message}");
                    }
                }
            }
            while (Volatile.Read(ref _servicePushAgain) == 1);
        }
        catch (Exception ex)
        {
            pending = true;
            System.Diagnostics.Debug.WriteLine($"[service list] {ex.Message}");
        }
        finally
        {
            _settingsPush.Release();
        }

        if (pending && Interlocked.Exchange(ref _servicePushRetryScheduled, 1) == 0)
        {
            _ = Task.Delay(ServicePushRetry).ContinueWith(
                _ =>
                {
                    Interlocked.Exchange(ref _servicePushRetryScheduled, 0);
                    PushTesterSettingsSoon();
                },
                TaskScheduler.Default);
        }
    }

    /// <summary>Справочник мастеров изменился: здесь или пришёл с соседней станции.</summary>
    public event EventHandler? MastersChanged;

    public Task<IReadOnlyList<MasterRecord>> LoadMastersAsync() =>
        Task.Run(() => Store.ListMastersAsync());

    /// <summary>
    /// Заводит мастера (<paramref name="id"/> = <see cref="Guid.Empty"/>) или правит
    /// существующего. Редакция подписывается ключом сети и расходится по станциям.
    /// </summary>
    public async Task<MasterRecord> SaveMasterAsync(Guid id, string code, string name, bool isActive, CancellationToken ct = default)
    {
        // Скрытый пункт меню — удобство, а не защита: роль проверяется здесь.
        if (!Network.CanManageMasters)
        {
            throw new UnauthorizedAccessException("Справочник мастеров ведёт администратор сети.");
        }

        var network = await Task.Run(() => Store.GetNetworkStateAsync(ct), ct).ConfigureAwait(false);
        var key = PrecheckSignature.DeriveKey(network.NetworkCode);
        var saved = await Task.Run(() => Store.SaveMasterAsync(id, code, name, isActive, key, ct), ct).ConfigureAwait(false);
        MastersChanged?.Invoke(this, EventArgs.Empty);
        Sync.Nudge();
        return saved;
    }

    /// <summary>
    /// Забирает слесарей из ERP в справочник мастеров: новых заводит, изменённых
    /// правит (ФИО, табельный номер = номер работника ERP, включён/выключен).
    /// Местных мастеров не трогает. Только администратор сети — как и ручная правка.
    /// </summary>
    /// <returns>Сколько мастеров заведено и сколько изменено.</returns>
    public async Task<(int Added, int Updated)> ImportErpFittersAsync(CancellationToken ct = default)
    {
        if (!Network.CanManageMasters)
        {
            throw new UnauthorizedAccessException("Справочник мастеров ведёт администратор сети.");
        }

        var settings = await Task.Run(() => Store.GetErpSettingsAsync(ct), ct).ConfigureAwait(false);
        if (ErpClient.NormalizeBaseUrl(settings.Url) is null || settings.Token.Length == 0)
        {
            throw new InvalidOperationException("Сначала укажите адрес ERP и токен станции в настройках.");
        }

        var client = new ErpClient(ErpExportService.Http, settings.Url, settings.Token);
        var fitters = await client.GetFittersAsync(ct).ConfigureAwait(false);
        if (!fitters.Ok)
        {
            throw new InvalidOperationException(fitters.Error);
        }

        var existing = await LoadMastersAsync().ConfigureAwait(false);
        var plan = ErpMasterPlan.Plan(fitters.Value!, existing);
        if (plan.Count == 0)
        {
            return (0, 0);
        }

        var network = await Task.Run(() => Store.GetNetworkStateAsync(ct), ct).ConfigureAwait(false);
        var key = PrecheckSignature.DeriveKey(network.NetworkCode);
        foreach (var change in plan)
        {
            await Task.Run(() => Store.SaveMasterAsync(change.Id, change.Code, change.Name, change.IsActive, key, ct), ct)
                .ConfigureAwait(false);
        }

        MastersChanged?.Invoke(this, EventArgs.Empty);
        Sync.Nudge();
        var added = 0;
        foreach (var change in plan)
        {
            added += change.IsNew ? 1 : 0;
        }

        return (added, plan.Count - added);
    }

    /// <inheritdoc cref="InitializeAsync"/>
    /// <remarks>
    /// 🔴 Оператор — это вошедший пользователь сети, а не текст из настроек.
    /// Свободное поле «Оператор» позволяло подписать прогон любым именем;
    /// подстановка здесь, в единственной точке чтения настроек, доводит
    /// настоящую учётку до прогона, автора эталона и выгрузки разом.
    /// </remarks>
    public async Task<WorkstationSettings> LoadSettingsAsync()
    {
        var settings = await Task.Run(() => Store.GetWorkstationSettingsAsync()).ConfigureAwait(false);
        return Network.Session is { } user ? settings with { DefaultOperator = user.DisplayName } : settings;
    }

    /// <inheritdoc cref="InitializeAsync"/>
    public Task SaveSettingsAsync(WorkstationSettings settings) =>
        Task.Run(() => Store.SaveWorkstationSettingsAsync(settings));

    // --- Связь с полётным контроллером ------------------------------------

    private SerialVehicleLink? _link;

    private string? _observationPort;

    /// <summary>Порт, на котором сейчас установлена связь, или <c>null</c>.</summary>
    /// <remarks>
    /// Во время приёмки это порт сессии: она держит его монопольно, и
    /// наблюдательного соединения в этот момент нет.
    /// </remarks>
    public string? ConnectedPort
    {
        get => _session is { IsConnected: true } ? _session.PortName : _observationPort;
        private set => _observationPort = value;
    }

    /// <summary>Строка версии прошивки подключённого борта, если борт её прислал.</summary>
    /// <remarks>
    /// 🔴 Спрашивается у канала каждый раз, а не запоминается при подключении.
    /// Баннер прошивки приходит отдельным сообщением STATUSTEXT и почти всегда
    /// позже, чем завершается подключение: снимок, снятый в момент связи, был
    /// пуст навсегда, и плашка полётника уверенно сообщала «версия не
    /// получена» о борте, чью версию журнал в ту же секунду печатал строкой
    /// ниже.
    /// </remarks>
    public string? ConnectedFirmware =>
        _session is { IsConnected: true } ? _session.FirmwareBanner : _link?.FirmwareBanner;

    /// <summary>
    /// UID платы подключённого борта; <c>null</c> — связи нет или борт его ещё не прислал.
    /// </summary>
    /// <remarks>
    /// Спрашивается у канала каждый раз по той же причине, что и прошивка:
    /// <c>AUTOPILOT_VERSION</c> приходит после того, как подключение завершилось.
    /// </remarks>
    public string? ConnectedBoardUid =>
        _session is { IsConnected: true } ? _session.BoardUid : _link?.BoardUid;

    /// <summary>
    /// Есть связь с бортом — по любому из двух каналов.
    /// </summary>
    /// <remarks>
    /// 🔴 Приёмка считается связью. Порт открывается монопольно, и на время
    /// процедуры наблюдательное соединение закрыто; если не учитывать канал
    /// сессии, приложение объявляет «связи нет» на подключённом борту, гасит
    /// приборы и блокирует кнопки по несуществующей причине.
    /// </remarks>
    public bool IsLinkConnected => _link is { IsConnected: true } || _session is { IsConnected: true };

    /// <summary>
    /// Текущее состояние борта для индикатора. Чтение дешёвое и безопасное из
    /// любого потока: канал складывает последние сообщения под замком.
    /// </summary>
    public VehicleLiveState? LiveState => _session is { IsConnected: true }
        ? _session.LiveState
        : _link?.LiveState;

    /// <summary>Состояние связи изменилось. Может прийти из любого потока.</summary>
    public event EventHandler? LinkChanged;

    /// <summary>
    /// Борт прислал сообщение — по тому каналу, который сейчас открыт.
    /// Может прийти из любого потока.
    /// </summary>
    /// <remarks>
    /// 🔴 Канал выбирается здесь, а не подписчиком. Каналов два — наблюдательное
    /// соединение и приёмка, — и они сменяют друг друга: приёмка забирает порт
    /// себе и возвращает его обратно. Подписчик, подписавшийся на один из них,
    /// молча замолкал бы ровно на той половине работы, где борт говорит больше
    /// всего, и оператор считал бы тишину исправностью.
    /// </remarks>
    public event EventHandler<StatusTextEvent>? VehicleMessageReceived;

    private void OnVehicleMessage(object? sender, StatusTextEvent message) =>
        VehicleMessageReceived?.Invoke(this, message);

    /// <summary>
    /// Снимок таблицы параметров сменился: прочитан новый, снят прежний либо
    /// чтение сорвалось. Может прийти из любого потока.
    /// </summary>
    public event EventHandler? ParametersChanged;

    /// <summary>Идёт чтение таблицы параметров.</summary>
    public bool IsReadingParameters { get; private set; }

    /// <summary>Почему таблицы нет, если чтение сорвалось; иначе <c>null</c>.</summary>
    public string? ParametersError { get; private set; }

    /// <summary>
    /// Подключается к борту, снимает его таблицу параметров и удерживает
    /// соединение до явного отключения.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Порт открывается монопольно, поэтому перед запуском процедуры это
    /// соединение закрывается: иначе процедура не сможет открыть тот же порт.
    /// </para>
    /// <para>
    /// 🔴 Таблица читается здесь, а не в том разделе, которому она понадобилась.
    /// Съём состояния — свойство подключения: борт положили на стенд, значит
    /// его состояние снято, один раз и целиком. Пока чтение висело на
    /// предварительной сверке «Стенда», снимок появлялся только при выбранном
    /// эталоне, и каждому следующему разделу приходилось заводить собственную
    /// кнопку «прочитать с борта» — то есть второе место, где решается, когда
    /// изделие опрашивается, и второй ответ на вопрос «что на плате сейчас».
    /// </para>
    /// </remarks>
    public async Task ConnectAsync(
        string portName,
        IProgress<string>? progress = null,
        IProgress<ParameterProgress>? detail = null,
        CancellationToken ct = default)
    {
        await Task.Run(
            async () =>
            {
                await DisconnectAsync().ConfigureAwait(false);

                var link = new SerialVehicleLink();
                try
                {
                    await link.ConnectAsync(portName, TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
                }
                catch
                {
                    await link.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                link.StatusTextReceived += OnVehicleMessage;

                _link = link;
                ConnectedPort = portName;
                LinkChanged?.Invoke(this, EventArgs.Empty);
            },
            ct).ConfigureAwait(false);

        await ReadOnConnectAsync(progress, detail, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Снимает таблицу параметров сразу после установления связи.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 🔴 Отказ чтения не отменяет связь. Канал открыт, приборы работают, и
    /// объявлять «подключение не удалось» из-за недочитанной таблицы значило бы
    /// сказать о стенде неправду. Причина отказа остаётся в
    /// <see cref="ParametersError"/>, о смене состояния объявляется
    /// <see cref="ParametersChanged"/>.
    /// </para>
    /// <para>
    /// Прежний снимок снимается до чтения, а не после. На стенде сменилась
    /// плата; таблица прошлой платы, показанная до конца чтения новой, на вид
    /// ничем не отличается от свежей.
    /// </para>
    /// </remarks>
    private async Task ReadOnConnectAsync(
        IProgress<string>? progress,
        IProgress<ParameterProgress>? detail,
        CancellationToken ct)
    {
        LastParameters = null;
        ParametersError = null;
        IsReadingParameters = true;
        ParametersChanged?.Invoke(this, EventArgs.Empty);

        try
        {
            await ReadAllParametersAsync(progress, detail, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ParametersError = ex.Message;
        }
        finally
        {
            IsReadingParameters = false;
            ParametersChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Снимает эталон компасов с подключённого образцового изделия.
    /// </summary>
    /// <remarks>
    /// Читает по уже открытому каналу — ради этого живое соединение и держится.
    /// Отдельного подключения не делает: второй открыватель того же COM-порта
    /// получил бы отказ, а закрывать наблюдательный канал ради снимка значило бы
    /// гасить индикатор в момент, когда оператор смотрит на борт.
    /// </remarks>
    /// <exception cref="VehicleLinkException">Связи нет либо борт не отдал состав компасов.</exception>
    public Task<CompassSnapshot> ReadCompassSnapshotAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default) => Task.Run(
        () =>
        {
            var link = _link;
            if (link is not { IsConnected: true })
            {
                throw new VehicleLinkException(
                    "Нет связи с бортом: снимать эталон не с чего. Подключите образцовое изделие.");
            }

            return CompassParameterSnapshot.ReadAsync(link, progress, ct);
        },
        ct);

    /// <summary>
    /// Снимает с образца всю таблицу параметров — то, из чего собирается эталон.
    /// </summary>
    /// <remarks>
    /// Читает по уже открытому наблюдательному каналу: второй открыватель того
    /// же COM-порта получил бы отказ, а гасить канал ради снимка значило бы
    /// выключить индикатор в момент, когда оператор смотрит на борт.
    /// </remarks>
    /// <exception cref="VehicleLinkException">Связи нет либо борт не отдал ни одного параметра.</exception>
    public Task<FullParameterSet> ReadAllParametersAsync(
        IProgress<string>? progress = null,
        IProgress<ParameterProgress>? detail = null,
        CancellationToken ct = default) => ReadAllParametersAsync(_link, progress, detail, ct);

    /// <summary>Снимает таблицу параметров по указанному каналу — тому, что вызывающий уже захватил.</summary>
    private Task<FullParameterSet> ReadAllParametersAsync(
        SerialVehicleLink? link,
        IProgress<string>? progress,
        IProgress<ParameterProgress>? detail,
        CancellationToken ct) => Task.Run(
        async () =>
        {
            if (link is not { IsConnected: true })
            {
                throw new VehicleLinkException(
                    "Нет связи с бортом: снимать эталон не с чего. Подключите образцовое изделие.");
            }

            var set = await link.ReadAllParamsAsync(progress, detail, ct).ConfigureAwait(false);

            PublishParameters(set, link.FirmwareBanner ?? string.Empty);

            return set;
        },
        ct);

    /// <summary>
    /// Предпроверка подключённого борта самой станцией: свежее чтение таблицы,
    /// сверка с эталоном и отметка в реестре.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Читает по наблюдательному каналу, как снимок для эталона: процедура не
    /// пишет в борт, и гасить индикатор ради неё незачем.
    /// </para>
    /// <para>
    /// Отметка подписывается ключом предпроверки сети. Стенд вне сети подписать
    /// её не может: отметка остаётся местной, и соседние станции её не примут.
    /// </para>
    /// </remarks>
    /// <exception cref="VehicleLinkException">Связи нет, борт не отдал параметры или не прислал UID.</exception>
    public async Task<PrecheckRecord> RunStationPrecheckAsync(
        CalibrationReference reference,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reference);

        if (IsAcceptanceRunning)
        {
            throw new VehicleLinkException("Идёт приёмка: канал занят. Предпроверку можно запустить после неё.");
        }

        var expected = reference.ParseParameters().Values;
        var roles = reference.ToRoleMap();

        // 🔴 Канал захватывается один раз: таблица, UID и прошивка обязаны
        // прийти от одной и той же платы. Повторное обращение к _link после
        // чтения при переподключении посреди него приписывало параметры одной
        // платы UID другой — отметка «совпал с эталоном» доставалась не тому борту.
        var link = _link;
        var uidBefore = link?.BoardUid;

        var board = await ReadAllParametersAsync(link, progress, null, ct).ConfigureAwait(false);

        // UID читается после таблицы: AUTOPILOT_VERSION запрошен при
        // подключении и за время чтения тысячи имён успевает прийти.
        var uid = link!.BoardUid;
        if (string.IsNullOrEmpty(uid))
        {
            throw new VehicleLinkException(
                "Борт не прислал UID платы (AUTOPILOT_VERSION): отметку не к чему привязать. "
              + "Переподключите борт и повторите.");
        }

        if (!ReferenceEquals(link, _link)
            || (!string.IsNullOrEmpty(uidBefore) && !string.Equals(uidBefore, uid, StringComparison.Ordinal)))
        {
            throw new VehicleLinkException(
                "Связь с бортом сменилась во время предпроверки: таблицу и UID нельзя уверенно отнести "
              + "к одной плате. Отметка не записана — повторите предпроверку.");
        }

        var plan = ParameterTransfer.Plan(expected, board.Values, roles);
        var node = await Task.Run(() => Store.GetNodeIdAsync(ct), ct).ConfigureAwait(false);
        var record = StationPrecheck.Evaluate(plan, reference, link.FirmwareBanner, uid, node, DateTimeOffset.UtcNow);

        var network = await Task.Run(() => Store.GetNetworkStateAsync(ct), ct).ConfigureAwait(false);
        if (PrecheckSignature.DeriveKey(network.NetworkCode) is { } key)
        {
            record = PrecheckSignature.Sign(record, key);
        }

        var stored = await Task.Run(() => Store.AddLocalPrecheckAsync(record, ct), ct).ConfigureAwait(false);
        PrecheckChanged?.Invoke(this, EventArgs.Empty);
        return stored;
    }

    /// <summary>Последняя отметка предпроверки борта; <c>null</c> — не проверялся.</summary>
    public Task<PrecheckRecord?> GetLatestPrecheckAsync(string boardUid, CancellationToken ct = default) =>
        Task.Run(() => Store.GetLatestPrecheckAsync(boardUid, ct), ct);

    /// <summary>В реестре появилась новая отметка предпроверки. Может прийти из любого потока.</summary>
    public event EventHandler? PrecheckChanged;

    /// <summary>Отметки предпроверки пришли со стороны (с тестера): перечитать значок борта.</summary>
    public void NotifyPrecheckChanged() => PrecheckChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Последняя таблица параметров, снятая с борта на этом запуске.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 🔴 Хранится вместе с временем и портом, а не одним набором значений.
    /// Снимок без времени невозможно отличить от свежего чтения, и раскладка,
    /// показанная по таблице получасовой давности, выглядела бы как состояние
    /// платы, стоящей на стапеле сейчас, — хотя её могли перепрошить между тем
    /// и этим.
    /// </para>
    /// <para>
    /// Существует затем, чтобы разделы, которым нужна та же таблица (сверка с
    /// эталоном, просмотр OSD), не вычитывали тысячу с лишним имён заново: это
    /// двадцать секунд ожидания на каждый переход между экранами и столько же
    /// занятого канала.
    /// </para>
    /// </remarks>
    public BoardParameterSnapshot? LastParameters { get; private set; }

    /// <summary>
    /// Объявляет прочитанную таблицу снимком стенда.
    /// </summary>
    /// <remarks>
    /// Единственное место, где снимок сменяется: у таблицы борта один
    /// владелец, иначе разделы показывали бы каждый своё состояние платы и
    /// расходились бы во времени съёма.
    /// </remarks>
    private void PublishParameters(FullParameterSet set, string firmware)
    {
        LastParameters = new BoardParameterSnapshot(
            set,
            ConnectedPort ?? string.Empty,
            firmware,
            DateTimeOffset.UtcNow);

        ParametersError = null;
        ParametersChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Приёмка прочитала таблицу борта — снимок стенда обновляется ею.
    /// </summary>
    /// <remarks>
    /// 🔴 Иначе после приёмки разделы показывали бы доприёмочную таблицу: своё
    /// чтение приёмка ведёт по своему каналу, и снимок, снятый подключением, к
    /// её концу описывает плату, которую она только что перезаписала.
    /// </remarks>
    private void OnSessionBoardRead(object? sender, FullParameterSet set) =>
        PublishParameters(set, ConnectedFirmware ?? string.Empty);

    // --- Приёмка -----------------------------------------------------------

    private AcceptanceSession? _session;

    /// <summary>Идёт приёмка: канал занят сессией, наблюдательное соединение закрыто.</summary>
    public bool IsAcceptanceRunning => _session is not null;

    /// <summary>
    /// Начинает приёмку на указанном порту.
    /// </summary>
    /// <remarks>
    /// 🔴 Наблюдательное соединение гасится: COM-порт открывается монопольно, и
    /// сессия держит его до конца приёмки. Держать канал открытым всю приёмку
    /// обязательно — открывать порт заново на каждый шаг значит терять по
    /// два десятка секунд на каждом и ловить чужой захват порта в промежутках.
    /// </remarks>
    public async Task<AcceptanceSession> BeginAcceptanceAsync(string portName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);

        await EndAcceptanceAsync().ConfigureAwait(false);
        await DisconnectAsync().ConfigureAwait(false);

        _procedureRunning = true;

        var session = new AcceptanceSession();
        try
        {
            await Task.Run(() => session.ConnectAsync(portName, ct), ct).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            _procedureRunning = false;
            throw;
        }

        session.BoardRead += OnSessionBoardRead;
        session.MessageReceived += OnVehicleMessage;

        _session = session;
        LinkChanged?.Invoke(this, EventArgs.Empty);
        return session;
    }

    /// <summary>Закрывает приёмку и освобождает порт.</summary>
    public async Task EndAcceptanceAsync()
    {
        var session = _session;
        _session = null;

        if (session is not null)
        {
            session.BoardRead -= OnSessionBoardRead;
            session.MessageReceived -= OnVehicleMessage;
            await session.DisposeAsync().ConfigureAwait(false);
            _procedureRunning = false;
            LinkChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Читает один параметр по уже открытому наблюдательному каналу.</summary>
    /// <exception cref="VehicleLinkException">Связи нет либо борт имени не знает.</exception>
    public Task<double> ReadParameterAsync(string name, CancellationToken ct = default) => Task.Run(
        async () =>
        {
            // Во время приёмки порт принадлежит сессии: читаем по её каналу,
            // иначе опознание компасов после перестановки очереди сорвётся с
            // жалобой «нет связи» на подключённом борту.
            if (_session is { IsConnected: true } session)
            {
                var fromSession = await session.ReadParamAsync(name, ct).ConfigureAwait(false);
                return (double)fromSession.Value;
            }

            var link = _link;
            if (link is not { IsConnected: true })
            {
                throw new VehicleLinkException("Нет связи с бортом.");
            }

            var value = await link.ReadParamAsync(name, ct).ConfigureAwait(false);
            return (double)value.Value;
        },
        ct);

    /// <summary>
    /// Снимает скрипты с подключённого образцового изделия.
    /// </summary>
    /// <remarks>
    /// Читает по уже открытому каналу — как и снимок компасов, и по той же
    /// причине: второй открыватель того же COM-порта получил бы отказ.
    /// </remarks>
    /// <param name="unreadable">Сюда попадают файлы, которые прочитать не удалось.</param>
    /// <exception cref="VehicleLinkException">Связи нет.</exception>
    public Task<IReadOnlyList<ReferenceScript>> ReadScriptsAsync(
        List<string> unreadable,
        IProgress<string>? progress = null,
        CancellationToken ct = default) => Task.Run(
        () =>
        {
            var link = _link;
            if (link is not { IsConnected: true })
            {
                throw new VehicleLinkException(
                    "Нет связи с бортом: снимать скрипты не с чего. Подключите образцовое изделие.");
            }

            return ScriptTransfer.ReadAllAsync(link, progress, unreadable, ct);
        },
        ct);

    /// <summary>
    /// Сверяет всю конфигурацию целевого борта с эталоном.
    /// </summary>
    /// <remarks>
    /// 🔴 Сверяется всё, что эталон объявил контролируемым, а не компасный
    /// блок. Изделие отличается от изделия каналами приёмника, выходами,
    /// полётными режимами и регуляторами; сверка одного компаса пропускала бы
    /// чужую сборку как годную.
    /// </remarks>
    /// <returns>План: что сошлось, что расходится и что из этого можно записать.</returns>
    public async Task<ParameterTransferPlan> CompareParametersAsync(
        string portName,
        CalibrationReference reference,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        ArgumentNullException.ThrowIfNull(reference);

        var expected = reference.ParseParameters().Values;
        var roles = reference.ToRoleMap();

        _procedureRunning = true;
        try
        {
            await DisconnectAsync().ConfigureAwait(false);

            return await Task.Run(
                async () =>
                {
                    var link = new SerialVehicleLink();
                    await using (link.ConfigureAwait(false))
                    {
                        await link.ConnectAsync(portName, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                        if (!link.IsConnected)
                        {
                            throw new VehicleLinkException($"Порт {portName} открыт, но HEARTBEAT не получен.");
                        }

                        var board = await link.ReadAllParamsAsync(progress, null, ct).ConfigureAwait(false);
                        return ParameterTransfer.Plan(expected, board.Values, roles);
                    }
                },
                ct).ConfigureAwait(false);
        }
        finally
        {
            _procedureRunning = false;
        }
    }

    /// <summary>
    /// Приводит расходящиеся параметры борта к эталону.
    /// </summary>
    /// <remarks>
    /// 🔴 Каждая запись подтверждается независимым обратным чтением, а исход по
    /// каждому имени ложится в реестр строкой аудита. Вердикт прогона это
    /// действие не меняет: изделие сдаётся повторным прогоном целиком.
    /// </remarks>
    /// <param name="runId">Прогон для аудита. <c>0</c> — писать аудит некуда.</param>
    public async Task<IReadOnlyList<ParamWriteRecord>> ApplyParametersAsync(
        long runId,
        string portName,
        IReadOnlyList<ParameterDifference> differences,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        ArgumentNullException.ThrowIfNull(differences);

        if (differences.Count == 0)
        {
            return Array.Empty<ParamWriteRecord>();
        }

        _procedureRunning = true;
        try
        {
            await DisconnectAsync().ConfigureAwait(false);

            return await Task.Run(
                async () =>
                {
                    var link = new SerialVehicleLink();
                    await using (link.ConfigureAwait(false))
                    {
                        await link.ConnectAsync(portName, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                        if (!link.IsConnected)
                        {
                            throw new VehicleLinkException($"Порт {portName} открыт, но HEARTBEAT не получен.");
                        }

                        var records = await ParameterTransfer
                            .ApplyAsync(link, differences, progress, ct)
                            .ConfigureAwait(false);

                        if (runId > 0)
                        {
                            foreach (var record in records)
                            {
                                try
                                {
                                    await Store.RecordWriteAsync(runId, record, ct).ConfigureAwait(false);
                                }
                                catch (CalibrationStoreException ex)
                                {
                                    progress?.Report($"Аудит {record.Name} не записан: {ex.Message}");
                                }
                            }
                        }

                        return records;
                    }
                },
                ct).ConfigureAwait(false);
        }
        finally
        {
            _procedureRunning = false;
        }
    }

    /// <summary>
    /// Сверяет скрипты целевого борта с эталоном.
    /// </summary>
    /// <remarks>
    /// Открывает собственное соединение: сверка выполняется после прогона,
    /// когда канал процедуры уже закрыт. Наблюдательное соединение при этом
    /// гасится — COM-порт открывается монопольно.
    /// </remarks>
    /// <returns>Расхождения; пустой список — скрипты борта совпали с эталоном.</returns>
    public async Task<IReadOnlyList<ScriptDifference>> VerifyScriptsAsync(
        string portName,
        IReadOnlyList<ReferenceScript> expected,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        ArgumentNullException.ThrowIfNull(expected);

        _procedureRunning = true;
        try
        {
            await DisconnectAsync().ConfigureAwait(false);

            return await Task.Run(
                async () =>
                {
                    var link = new SerialVehicleLink();
                    await using (link.ConfigureAwait(false))
                    {
                        await link.ConnectAsync(portName, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                        if (!link.IsConnected)
                        {
                            throw new VehicleLinkException($"Порт {portName} открыт, но HEARTBEAT не получен.");
                        }

                        var unreadable = new List<string>();
                        var actual = await ScriptTransfer
                            .ReadAllAsync(link, progress, unreadable, ct)
                            .ConfigureAwait(false);

                        return ScriptTransfer.Compare(expected, actual, unreadable);
                    }
                },
                ct).ConfigureAwait(false);
        }
        finally
        {
            _procedureRunning = false;
        }
    }

    /// <summary>
    /// Приводит скрипты целевого борта к эталону: дописывает недостающие,
    /// переписывает разошедшиеся, удаляет лишние.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 🔴 Вердикт прогона это действие не меняет — ровно как повторная запись
    /// параметров. Изделие сдаётся повторным прогоном целиком.
    /// </para>
    /// <para>
    /// 🔴 Записанный скрипт начнёт исполняться только после перезагрузки борта:
    /// Lua подхватывается при старте. Сказать об этом обязан вызывающий —
    /// молчание здесь означало бы «применено», чего не произошло.
    /// </para>
    /// </remarks>
    /// <returns>Пути, по которым действие выполнено, и текст отказа по остальным.</returns>
    public async Task<IReadOnlyList<(string Path, string? Failure)>> ApplyScriptsAsync(
        string portName,
        IReadOnlyList<ScriptDifference> differences,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        ArgumentNullException.ThrowIfNull(differences);

        if (differences.Count == 0)
        {
            return Array.Empty<(string, string?)>();
        }

        _procedureRunning = true;
        try
        {
            await DisconnectAsync().ConfigureAwait(false);

            return await Task.Run(
                async () =>
                {
                    var outcomes = new List<(string Path, string? Failure)>(differences.Count);

                    var link = new SerialVehicleLink();
                    await using (link.ConfigureAwait(false))
                    {
                        await link.ConnectAsync(portName, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                        if (!link.IsConnected)
                        {
                            throw new VehicleLinkException(
                                $"Порт {portName} открыт, но HEARTBEAT не получен.");
                        }

                        foreach (var difference in differences)
                        {
                            ct.ThrowIfCancellationRequested();
                            outcomes.Add(await ApplyOneScriptAsync(link, difference, progress, ct)
                                .ConfigureAwait(false));
                        }
                    }

                    return (IReadOnlyList<(string, string?)>)outcomes;
                },
                ct).ConfigureAwait(false);
        }
        finally
        {
            _procedureRunning = false;
        }
    }

    /// <summary>
    /// Одно действие над скриптом с проверкой обратным чтением.
    /// </summary>
    /// <remarks>
    /// Обратное чтение обязательно и здесь: подтверждения записи MAVFTP
    /// достаточно, чтобы знать, что борт принял байты, но не чтобы знать, что
    /// на карте лежит именно тот файл. Сверка по SHA-256 отвечает на второй
    /// вопрос.
    /// </remarks>
    private static async Task<(string Path, string? Failure)> ApplyOneScriptAsync(
        SerialVehicleLink link,
        ScriptDifference difference,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        try
        {
            if (difference.Outcome == ScriptComparison.ExtraOnBoard)
            {
                progress?.Report($"Удаление {difference.Path}…");
                await link.RemoveFileAsync(difference.Path, ct).ConfigureAwait(false);
                return (difference.Path, null);
            }

            if (difference.Expected is not { } script)
            {
                return (difference.Path, "нечего записывать: в эталоне этого скрипта нет");
            }

            progress?.Report($"Запись {difference.Path}…");
            await link.WriteFileAsync(script.Path, script.ToBytes(), null, ct).ConfigureAwait(false);

            progress?.Report($"Сверка {difference.Path}…");
            var readBack = await link.ReadFileAsync(script.Path, null, ct).ConfigureAwait(false);
            var actual = ReferenceScript.ComputeHash(readBack);

            return string.Equals(actual, script.Hash, StringComparison.Ordinal)
                ? (difference.Path, null)
                : (difference.Path,
                    $"обратное чтение дало другой файл: эталон {ReferenceParameters.ShortHash(script.Hash)}, "
                  + $"борт {ReferenceParameters.ShortHash(actual)}");
        }
        catch (Exception ex) when (ex is VehicleLinkException or InvalidDataException)
        {
            return (difference.Path, ex.Message);
        }
    }

    public Task DisconnectAsync() => Task.Run(async () =>
    {
        var link = _link;
        _link = null;
        ConnectedPort = null;

        if (link is not null)
        {
            link.StatusTextReceived -= OnVehicleMessage;
            await link.DisposeAsync().ConfigureAwait(false);
            LinkChanged?.Invoke(this, EventArgs.Empty);
        }
    });
}

/// <summary>
/// Снимок таблицы параметров вместе с обстоятельствами снятия.
/// </summary>
/// <param name="Set">Прочитанная таблица.</param>
/// <param name="Port">Порт, с которого читали. Пустая строка — порт неизвестен.</param>
/// <param name="Firmware">Баннер прошивки борта, если он был получен.</param>
/// <param name="ReadUtc">Когда снято.</param>
public sealed record BoardParameterSnapshot(
    FullParameterSet Set,
    string Port,
    string Firmware,
    DateTimeOffset ReadUtc);

