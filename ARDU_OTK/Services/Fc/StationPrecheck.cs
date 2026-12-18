using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Services.Fc;

/// <summary>
/// Предпроверка борта станцией: вердикт по сверке конфигурации и прошивки с эталоном.
/// </summary>
/// <remarks>
/// <para>
/// Сверка параметров — та же, что у приёмки (<see cref="ParameterTransfer.Plan"/>):
/// второй алгоритм «годен/не годен» разошёлся бы с первым, и отметка
/// предпроверки противоречила бы приёмке на том же борту.
/// </para>
/// <para>
/// 🔴 Прошивка здесь решающая, хотя на приёмке её расхождение только
/// предупреждение. Приёмку ведёт человек и видит предупреждение. Предпроверка
/// сводится к одной отметке «✓», и если прошивку не учитывать, отметка
/// показала бы годным борт с чужой сборкой.
/// </para>
/// </remarks>
public static class StationPrecheck
{
    private static readonly JsonSerializerOptions DetailOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Ключ эталона в отметке: GUID сети либо <c>local:N</c>.</summary>
    public static string ReferenceKey(CalibrationReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return reference.NetworkId is { } id
            ? id.ToString("D", CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"local:{reference.Id}");
    }

    /// <summary>Расхождения прошивки и параметров в порядке показа.</summary>
    public static IReadOnlyList<PrecheckMismatch> Mismatches(
        ParameterTransferPlan plan,
        CalibrationReference reference,
        string? boardFirmware)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(reference);

        var list = new List<PrecheckMismatch>();

        if (reference.HasFirmware)
        {
            var actual = boardFirmware?.Trim();
            if (!string.Equals(actual, reference.Firmware.Trim(), StringComparison.Ordinal))
            {
                list.Add(new PrecheckMismatch(
                    "@firmware",
                    "firmware",
                    reference.Firmware.Trim(),
                    string.IsNullOrEmpty(actual) ? null : actual));
            }
        }

        foreach (var d in plan.Differences)
        {
            list.Add(new PrecheckMismatch(
                d.Name,
                d.Kind switch
                {
                    ParameterDiffKind.Differs => "differs",
                    ParameterDiffKind.MissingOnBoard => "missing",
                    _ => "extra",
                },
                Format(d.Expected),
                Format(d.Actual)));
        }

        return list;
    }

    /// <summary>Неподписанная отметка по итогам сверки.</summary>
    public static PrecheckRecord Evaluate(
        ParameterTransferPlan plan,
        CalibrationReference reference,
        string? boardFirmware,
        string boardUid,
        string deviceId,
        DateTimeOffset checkedUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(boardUid);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        var mismatches = Mismatches(plan, reference, boardFirmware);

        return new PrecheckRecord(
            Guid.NewGuid(),
            boardUid.Trim().ToUpperInvariant(),
            PrecheckSources.Station,
            deviceId,
            ReferenceKey(reference),
            // Отпечаток эталона, как у отметок тестера: по нему отметку
            // сопоставляют с эталоном (без раздела регулятора — хеш параметров).
            reference.Fingerprint,
            boardFirmware?.Trim() ?? string.Empty,
            string.Empty,
            mismatches.Count == 0 ? PrecheckVerdicts.Pass : PrecheckVerdicts.Fail,
            JsonSerializer.Serialize(mismatches, DetailOptions),
            checkedUtc,
            string.Empty);
    }

    /// <summary>
    /// Итог отметки регулятора AM32 одной строкой: «Регулятор ✓»,
    /// «Регулятор · исправлено 3», «Регулятор · не годен».
    /// </summary>
    /// <remarks>
    /// Исправленные тестером поля (<c>fixed</c>) — годный итог: регулятор
    /// ушёл со стенда с настройками эталона. Оператору важно видеть, что
    /// их пришлось писать.
    /// </remarks>
    public static string DescribeEsc(PrecheckRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (!record.IsPass)
        {
            return "Регулятор · не годен";
        }

        var corrected = ReadDetail(record).Count(static m => m.Kind == "fixed");
        return corrected > 0
            ? string.Create(CultureInfo.CurrentCulture, $"Регулятор · исправлено {corrected}")
            : "Регулятор ✓";
    }

    /// <summary>Расхождения из <see cref="PrecheckRecord.Detail"/>; неразборчивое поле — пустой список.</summary>
    public static IReadOnlyList<PrecheckMismatch> ReadDetail(PrecheckRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        try
        {
            return JsonSerializer.Deserialize<List<PrecheckMismatch>>(record.Detail, DetailOptions)
                ?? (IReadOnlyList<PrecheckMismatch>)Array.Empty<PrecheckMismatch>();
        }
        catch (JsonException)
        {
            return Array.Empty<PrecheckMismatch>();
        }
    }

    private static string? Format(double? value) =>
        value?.ToString("R", CultureInfo.InvariantCulture);
}
