using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ARDU_OTK.Services.Fc;

/// <summary>Что сообщение предполётной проверки значит для вердикта ОТК.</summary>
public enum PrearmMessageKind
{
    /// <summary>Претензия к компасу: он не откалиброван, не отвечает или врёт. Борт не годен.</summary>
    Compass,

    /// <summary>Настроенный в борту датчик не отвечает. Борт не годен.</summary>
    Sensor,

    /// <summary>
    /// Всё остальное: нет радио, нет фикса GPS, оценщик не сошёлся по курсу без
    /// GPS и прочие условия стенда. В протокол попадает, на вердикт не влияет.
    /// </summary>
    NotCriterion,
}

/// <summary>Сообщение предполётной проверки с его значением для вердикта.</summary>
/// <param name="Text">Текст без префикса <c>PreArm:</c>, дословно как у прошивки.</param>
/// <param name="Kind">Влияет ли оно на вердикт и как.</param>
public sealed record ClassifiedPrearmMessage(string Text, PrearmMessageKind Kind);

/// <summary>Итог приёмки ОТК: критерии и вывод по ним.</summary>
/// <param name="Passed">Годен: все критерии пройдены.</param>
/// <param name="Checks">Критерии в порядке протокола; последним — сообщения, не влияющие на вердикт.</param>
/// <param name="Reason">Почему не годен; <c>null</c>, если годен.</param>
public sealed record AcceptanceVerdictResult(bool Passed, IReadOnlyList<CheckResult> Checks, string? Reason);

/// <summary>
/// Вердикт ОТК: годен ли борт. Единственное место, где он решается.
/// </summary>
/// <remarks>
/// <para>
/// 🔴 Годность изделия и готовность борта взвестись — разные вопросы. ОТК
/// принимает борт в помещении и без радио, и прошивка законно отказывает во
/// взведении: «Radio failsafe on», «GPS: Bad fix», «EKF3 Yaw inconsistent» —
/// это условия стенда, а не дефект изделия. Пока итогом прогона был ответ на
/// вопрос «даст ли борт взвестись», каждый исправный борт получал «не годен»,
/// а то, ради чего ОТК существует, в итог не входило вовсе.
/// </para>
/// <para>
/// Критерии ОТК, и только они:
/// 1) параметры совпадают с эталоном; 2) скрипты совпадают с эталоном;
/// 3) компас откалиброван — прошивка не предъявляет к нему претензий;
/// 4) все настроенные в борту датчики отвечают.
/// Остальные сообщения предполётной проверки идут в протокол отдельной
/// строкой и на вердикт не влияют.
/// </para>
/// <para>
/// Здесь нет ни MAVLink, ни UI — как и в <see cref="AcceptanceChecks"/>: правило,
/// по которому решается судьба изделия, проверяется юнит-тестами без борта.
/// </para>
/// </remarks>
public static class AcceptanceVerdict
{
    /// <summary>Стабильные идентификаторы критериев для реестра и протокола.</summary>
    public static class CheckIds
    {
        /// <summary>Параметры борта против эталона.</summary>
        public const string Parameters = "acceptance.reference.params";

        /// <summary>Скрипты борта против эталона.</summary>
        public const string Scripts = "acceptance.reference.scripts";

        /// <summary>Компас откалиброван: претензий предполётной проверки к нему нет.</summary>
        public const string Compass = AcceptanceChecks.CheckIds.PrearmCompass;

        /// <summary>Настроенные датчики отвечают.</summary>
        public const string Sensors = "acceptance.sensors.responding";

        /// <summary>Сообщения предполётной проверки, не влияющие на вердикт.</summary>
        public const string NotCriterion = "acceptance.prearm.other";
    }

    /// <summary>
    /// Датчики, которые обязаны отвечать, если борт заявил их в
    /// <c>SYS_STATUS</c> как присутствующие и включённые.
    /// </summary>
    /// <remarks>
    /// 🔴 Сюда намеренно не входят биты, здоровье которых зависит от стенда, а не
    /// от изделия: GPS (в помещении фикса нет), RC-приёмник (включаем без радио),
    /// AHRS (без GPS оценщик не сходится по курсу), PREARM_CHECK (это и есть
    /// «готов взвестись»), а также батарея, логирование, моторы, геозона,
    /// рельеф — это не датчики.
    /// </remarks>
    private static readonly (uint Bit, string Name)[] RespondingSensors =
    [
        (0x00000001, "гироскоп"),
        (0x00000002, "акселерометр"),
        (0x00000004, "компас"),
        (0x00000008, "барометр"),
        (0x00000010, "датчик воздушной скорости"),
        (0x00000040, "оптический поток"),
        (0x00000100, "дальномер"),
        (0x00020000, "гироскоп 2"),
        (0x00040000, "акселерометр 2"),
        (0x00080000, "компас 2"),
        (0x04000000, "датчик препятствий"),
    ];

    private const RegexOptions Options =
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture;

    /// <summary>
    /// Строки прошивки о неотвечающем датчике. Только «не отвечает / не найден /
    /// не поднялся»: «inconsistent», «not calibrated» и подобное — не про то,
    /// отвечает ли датчик.
    /// </summary>
    /// <remarks>
    /// GPS сюда входит только как «не найден»: приёмник, которого борт не видит,
    /// не отвечает. «Bad fix», «not healthy» без фикса и прочее про качество
    /// решения — условия стенда.
    /// </remarks>
    private static readonly Regex SensorNotResponding = new(
        @"^(Gyro|Accel|INS|IMU|Baro|Airspeed|Rangefinder|RNGFND|Proximity|PRX|OptFlow|Optical ?flow|Flow)[^:]*?:?.*\b(not healthy|not found|not detected|failed to (boot|init)|init(ialisation)? failed)\b"
        + @"|^GPS\s*\d*:?\s*(was )?not (found|detected)\b",
        Options);

    /// <summary>Убирает префикс <c>PreArm:</c> и пробелы.</summary>
    public static string StripPrefix(string text)
    {
        var t = (text ?? string.Empty).Trim();
        const string prefix = "PreArm:";
        return t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? t[prefix.Length..].Trim() : t;
    }

    /// <summary>Разбирает сообщения предполётной проверки по значению для вердикта.</summary>
    /// <param name="messages">Строки борта; пустые пропускаются, повторы схлопываются.</param>
    public static IReadOnlyList<ClassifiedPrearmMessage> ClassifyPrearmMessages(IEnumerable<string>? messages)
    {
        if (messages is null)
        {
            return Array.Empty<ClassifiedPrearmMessage>();
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ClassifiedPrearmMessage>();
        foreach (var raw in messages)
        {
            var text = StripPrefix(raw);
            if (text.Length == 0 || !seen.Add(text))
            {
                continue;
            }

            result.Add(new ClassifiedPrearmMessage(text, Classify(text)));
        }

        return result;
    }

    private static PrearmMessageKind Classify(string text)
    {
        // Претензии к компасу разбирает тот же классификатор, что и проверка
        // компаса: правило одно на оба места.
        var compass = AcceptanceChecks.ClassifyCompassComplaints(
            [new StatusTextEvent(MavSeverity.Error, text, DateTimeOffset.MinValue)]);
        if (compass.Count > 0)
        {
            return PrearmMessageKind.Compass;
        }

        return SensorNotResponding.IsMatch(text) ? PrearmMessageKind.Sensor : PrearmMessageKind.NotCriterion;
    }

    /// <summary>Критерий 1: параметры борта совпадают с эталоном.</summary>
    /// <param name="compared">Сверка после переноса и перезагрузки выполнена.</param>
    /// <param name="unresolved">Имена, расходящиеся с эталоном и не исправленные подтверждённой записью.</param>
    /// <param name="acceptedByOperator">Оператор принял оставшиеся расхождения как есть.</param>
    public static CheckResult CheckParameters(bool compared, IReadOnlyList<string> unresolved, bool acceptedByOperator)
    {
        ArgumentNullException.ThrowIfNull(unresolved);
        const string title = "Параметры совпадают с эталоном";

        if (!compared)
        {
            return new CheckResult(CheckIds.Parameters, title, CheckOutcome.Inconclusive,
                "Сверка параметров с эталоном не выполнена — судить не по чему.");
        }

        if (unresolved.Count == 0)
        {
            return new CheckResult(CheckIds.Parameters, title, CheckOutcome.Pass,
                "Все контролируемые параметры совпадают с эталоном.", 0, 0);
        }

        var names = string.Join(", ", unresolved);
        return acceptedByOperator
            ? new CheckResult(CheckIds.Parameters, title, CheckOutcome.Pass,
                $"Расхождений {unresolved.Count}, приняты оператором как есть: {names}.", unresolved.Count, 0)
            : new CheckResult(CheckIds.Parameters, title, CheckOutcome.Fail,
                $"Расходятся с эталоном: {unresolved.Count} — {names}.", unresolved.Count, 0);
    }

    /// <summary>Критерий 2: скрипты борта совпадают с эталоном.</summary>
    /// <param name="compared">Сверка скриптов выполнена.</param>
    /// <param name="failure">Почему сверка не выполнена; <c>null</c> — выполнена.</param>
    /// <param name="expectedCount">Скриптов в эталоне.</param>
    /// <param name="unresolved">Пути, расходящиеся с эталоном и не исправленные подтверждённой записью.</param>
    public static CheckResult CheckScripts(bool compared, string? failure, int expectedCount, IReadOnlyList<string> unresolved)
    {
        ArgumentNullException.ThrowIfNull(unresolved);
        const string title = "Скрипты совпадают с эталоном";

        if (!compared)
        {
            return new CheckResult(CheckIds.Scripts, title, CheckOutcome.Inconclusive,
                "Сверка скриптов с эталоном не выполнена" + (failure is { Length: > 0 } ? ": " + failure : ".")
                + " Судить не по чему.");
        }

        if (unresolved.Count > 0)
        {
            return new CheckResult(CheckIds.Scripts, title, CheckOutcome.Fail,
                $"Расходятся с эталоном: {unresolved.Count} — {string.Join(", ", unresolved)}.", unresolved.Count, 0);
        }

        return new CheckResult(CheckIds.Scripts, title, CheckOutcome.Pass,
            expectedCount == 0
                ? "Эталон без скриптов, и на борту их нет."
                : $"Все скрипты эталона на борту и совпадают по содержимому: {expectedCount}.",
            0, 0);
    }

    /// <summary>Критерий 4: все настроенные в борту датчики отвечают.</summary>
    /// <param name="report">Отчёт предполётной проверки после перезагрузки.</param>
    /// <remarks>
    /// Два источника, оба — слово прошивки: биты здоровья <c>SYS_STATUS</c> по
    /// датчикам, которые борт сам заявил присутствующими и включёнными, и строки
    /// предполётной проверки о неотвечающем датчике.
    /// </remarks>
    public static CheckResult CheckSensorsResponding(PrearmReport? report)
    {
        const string title = "Настроенные датчики отвечают";

        if (report?.Health is not { } health)
        {
            return new CheckResult(CheckIds.Sensors, title, CheckOutcome.Inconclusive,
                "За окно наблюдения не пришло ни одного SYS_STATUS: какие датчики заявлены и отвечают ли они — неизвестно.");
        }

        var configured = RespondingSensors.Where(s => health.IsReported(s.Bit)).ToArray();
        var silent = configured.Where(s => !health.IsOk(s.Bit)).Select(static s => s.Name).ToList();

        var messages = ClassifyPrearmMessages(report.Messages.Select(static m => m.Text))
            .Where(static m => m.Kind == PrearmMessageKind.Sensor)
            .Select(static m => m.Text)
            .ToList();

        if (silent.Count > 0 || messages.Count > 0)
        {
            var parts = new List<string>();
            if (silent.Count > 0)
            {
                parts.Add("заявлены, но не отвечают (SYS_STATUS): " + string.Join(", ", silent));
            }

            if (messages.Count > 0)
            {
                parts.Add("прошивка сообщает: " + string.Join("; ", messages));
            }

            return new CheckResult(CheckIds.Sensors, title, CheckOutcome.Fail,
                string.Join(". ", parts) + ".", silent.Count + messages.Count, 0);
        }

        if (configured.Length == 0)
        {
            return new CheckResult(CheckIds.Sensors, title, CheckOutcome.Inconclusive,
                "Борт не заявил в SYS_STATUS ни одного датчика — подтвердить, что они отвечают, нечем.");
        }

        return new CheckResult(CheckIds.Sensors, title, CheckOutcome.Pass,
            "Отвечают все заявленные датчики: " + string.Join(", ", configured.Select(static s => s.Name)) + ".",
            0, 0);
    }

    /// <summary>
    /// Строка протокола о сообщениях предполётной проверки, которые на вердикт
    /// не влияют. Исход всегда <see cref="CheckOutcome.Pass"/>: это не критерий,
    /// а запись о том, что борт сказал и почему это не брак.
    /// </summary>
    public static CheckResult DescribeNotCriterion(PrearmReport? report, IEnumerable<string>? extra = null)
    {
        const string title = "Прочие предполётные сообщения (на вердикт не влияют)";

        var texts = (report?.Messages.Select(static m => m.Text) ?? [])
            .Concat(extra ?? []);
        var other = ClassifyPrearmMessages(texts)
            .Where(static m => m.Kind == PrearmMessageKind.NotCriterion)
            .Select(static m => m.Text)
            .ToList();

        return new CheckResult(CheckIds.NotCriterion, title, CheckOutcome.Pass,
            other.Count == 0
                ? "Других сообщений нет."
                : "Условия стенда, а не дефект изделия (нет радио, нет фикса GPS, готовность к взведению): "
                  + string.Join("; ", other) + ".",
            other.Count, null);
    }

    /// <summary>
    /// Выносит вердикт ОТК.
    /// </summary>
    /// <param name="parameters">Итог <see cref="CheckParameters"/>.</param>
    /// <param name="scripts">Итог <see cref="CheckScripts"/>.</param>
    /// <param name="report">Отчёт предполётной проверки после перезагрузки; <c>null</c> — проверка не прошла.</param>
    /// <param name="extraMessages">Прочие претензии, собранные при проверке (например, разбор оценщика).</param>
    public static AcceptanceVerdictResult Decide(
        CheckResult parameters,
        CheckResult scripts,
        PrearmReport? report,
        IEnumerable<string>? extraMessages = null)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(scripts);

        var criteria = new List<CheckResult>
        {
            parameters,
            scripts,
            AcceptanceChecks.CheckPrearmCompassClean(report),
            CheckSensorsResponding(report),
        };

        var passed = AcceptanceChecks.IsAccepted(criteria);
        var reason = passed ? null : AcceptanceChecks.DescribeFailure(criteria);

        criteria.Add(DescribeNotCriterion(report, extraMessages));
        return new AcceptanceVerdictResult(passed, criteria, reason);
    }
}
