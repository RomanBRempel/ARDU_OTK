using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace ARDU_OTK.Shared.Erp;

/// <summary>
/// Контракт выгрузки в Strigon ERP (журнал ОТК). Зеркало <c>web/api/otk.py</c>
/// и <c>docs/ARDU_OTK_INTEGRATION.md</c> репозитория ERP.
/// </summary>
/// <remarks>
/// <para>
/// ERP — только журнал и статистика: она не принимает борта, не списывает
/// комплектующие и не начисляет зарплату. Поэтому выгрузка односторонняя и
/// необязательная: станция работает без неё ровно как раньше, а то, что не
/// ушло, досылается позже из своей же базы.
/// </para>
/// <para>
/// Повтор отправки безопасен: ERP узнаёт прогон по паре (станция, номер
/// прогона), отметку — по её GUID.
/// </para>
/// </remarks>
public static class ErpProtocol
{
    /// <summary>Записей в одной пачке; столько же принимает ERP.</summary>
    public const int BatchSize = 500;

    public const string RunsPath = "api/otk/ingest/runs";
    public const string PrechecksPath = "api/otk/ingest/prechecks";
    public const string FittersPath = "api/otk/sync/fitters";

    /// <summary>Режимы тестеров, выбранные слесарями в боте.</summary>
    public const string TesterModesPath = "api/otk/sync/tester-modes";

    /// <summary>Доклад станции: что стоит на тестерах, которые она слышала.</summary>
    public const string TestersPath = "api/otk/ingest/testers";

    /// <summary>
    /// Токен тестера для отправки отметок в ERP напрямую (блок «Тестеры ОТК» в ERP):
    /// станция просит его по токену станции и кладёт в тестер по кабелю.
    /// Каждый запрос выдаёт новый токен, прежний перестаёт действовать.
    /// </summary>
    public const string TesterTokenPath = "api/otk/sync/tester-token";

    /// <summary>Приём отметок от тестера напрямую — по токену тестера, не станции.</summary>
    public const string TesterPrechecksPath = "api/otk/ingest/tester-prechecks";

    /// <summary>Кнопка «Печать этикетки»: этикетка борта прогона станции на принтере ОТК.</summary>
    public const string LabelPath = "api/otk/labels/station";
}

/// <summary>Этикетка поставлена в очередь принтера ОТК.</summary>
/// <param name="PrinterOnline"><c>false</c> — напечатается, когда принтер выйдет на связь.</param>
public sealed record ErpLabelRequest(
    [property: JsonPropertyName("job_id")] long JobId,
    [property: JsonPropertyName("serial_number")] string SerialNumber,
    [property: JsonPropertyName("printer_online")] bool PrinterOnline);

/// <summary>Токен тестера, выданный ERP.</summary>
/// <param name="DeviceId">MAC тестера, как <c>device_id</c> в отметках.</param>
public sealed record ErpTesterToken(
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("token")] string Token);

/// <summary>Не прошедшая проверка прогона.</summary>
public sealed record ErpFailedCheck(
    [property: JsonPropertyName("check_id")] string CheckId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("detail")] string Detail,
    [property: JsonPropertyName("measured")] double? Measured,
    [property: JsonPropertyName("limit")] double? Limit);

/// <summary>Итог завершённого прогона.</summary>
public sealed record ErpRun(
    [property: JsonPropertyName("station_run_id")] long StationRunId,
    [property: JsonPropertyName("serial_number")] string SerialNumber,
    [property: JsonPropertyName("verdict")] string Verdict,
    [property: JsonPropertyName("operator")] string Operator,
    [property: JsonPropertyName("started_at")] DateTimeOffset StartedAt,
    [property: JsonPropertyName("ended_at")] DateTimeOffset EndedAt,
    [property: JsonPropertyName("board_uid")] string? BoardUid,
    [property: JsonPropertyName("verdict_reason")] string? VerdictReason,
    [property: JsonPropertyName("failed_stage")] string? FailedStage,
    [property: JsonPropertyName("reference_name")] string? ReferenceName,
    [property: JsonPropertyName("reference_hash")] string? ReferenceHash,
    [property: JsonPropertyName("firmware")] string? Firmware,
    [property: JsonPropertyName("app_version")] string? AppVersion,
    [property: JsonPropertyName("check_count")] int CheckCount,
    [property: JsonPropertyName("failed_check_count")] int FailedCheckCount,
    [property: JsonPropertyName("failed_checks")] IReadOnlyList<ErpFailedCheck> FailedChecks);

/// <summary>Отметка предпроверки.</summary>
/// <param name="Mode"><c>params</c> — сверка параметров («борт к сдаче»), <c>service</c> — сервисная проверка GPS и компаса,
/// <c>esc</c> — регуляторы AM32 (<c>board_uid</c> тогда <c>ESC-&lt;UID стенда&gt;</c>, ERP с бортами такие не связывает).</param>
/// <param name="Gps">Сервисная проверка: GPS есть. У сверки параметров поля нет.</param>
/// <param name="Compass">Сервисная проверка: компас есть. У сверки параметров поля нет.</param>
public sealed record ErpPrecheck(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("board_uid")] string BoardUid,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("verdict")] string Verdict,
    [property: JsonPropertyName("checked_at")] DateTimeOffset CheckedAt,
    [property: JsonPropertyName("reference_id")] string? ReferenceId,
    [property: JsonPropertyName("reference_hash")] string? ReferenceHash,
    [property: JsonPropertyName("firmware")] string? Firmware,
    [property: JsonPropertyName("board_type")] string? BoardType,
    [property: JsonPropertyName("detail")] string? Detail,
    [property: JsonPropertyName("master_id")] string? MasterId,
    [property: JsonPropertyName("master_name")] string? MasterName,
    [property: JsonPropertyName("mode")] string Mode = "params",
    [property: JsonPropertyName("gps"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Gps = null,
    [property: JsonPropertyName("compass"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Compass = null);

/// <summary>Слесарь ERP для справочника мастеров.</summary>
/// <param name="MasterId">Ключ мастера, детерминированный по работнику ERP: повторный импорт правит того же мастера.</param>
public sealed record ErpFitter(
    [property: JsonPropertyName("user_id")] long UserId,
    [property: JsonPropertyName("master_id")] Guid MasterId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("is_active")] bool IsActive);

/// <summary>Ответ ERP на пачку: сколько записано впервые и сколько уже было.</summary>
public sealed record ErpIngestResult(
    [property: JsonPropertyName("station")] string Station,
    [property: JsonPropertyName("accepted")] int Accepted,
    [property: JsonPropertyName("duplicates")] int Duplicates);

/// <summary>Режим тестера, выбранный слесарем в боте.</summary>
/// <param name="MasterId">Ключ мастера (как <see cref="ErpFitter.MasterId"/>).</param>
/// <param name="Mode"><c>fc</c>, <c>esc</c> или <c>gps</c>.</param>
/// <param name="SetAt">Когда выбран; последний выбор побеждает, ручной на станции тоже.</param>
public sealed record ErpTesterMode(
    [property: JsonPropertyName("master_id")] string MasterId,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("set_at")] DateTimeOffset SetAt);

/// <summary>Тестер, каким его последний раз слышала станция: по докладу бот пишет слесарю, дошёл ли режим.</summary>
/// <param name="DeviceId">MAC тестера — тот же, что в отметках.</param>
/// <param name="Mode">Режим, который тестер сам сообщил; <c>null</c> — прошивка без режимов.</param>
public sealed record ErpTesterReport(
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("seen_at")] DateTimeOffset SeenAt,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("master_id")] string? MasterId,
    [property: JsonPropertyName("mode")] string? Mode,
    [property: JsonPropertyName("firmware")] string? Firmware);

/// <summary>Ответ ERP на доклад о тестерах.</summary>
public sealed record ErpTestersResult(
    [property: JsonPropertyName("station")] string Station,
    [property: JsonPropertyName("accepted")] int Accepted);
