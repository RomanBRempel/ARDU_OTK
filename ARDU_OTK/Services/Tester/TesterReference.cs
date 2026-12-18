using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ARDU_OTK.Services.Fc;
using ARDU_OTK.Services.Store;
using ARDU_OTK.Shared.Esc;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Services.Tester;

/// <summary>Параметр компактного эталона: имя и значение битами float32.</summary>
public readonly record struct TesterParam(string Name, int Bits)
{
    public float Value => BitConverter.Int32BitsToSingle(Bits);

    public string BitsHex => Bits.ToString("X8", CultureInfo.InvariantCulture);
}

/// <summary>Правило для имён борта вне эталона: маска и «контролируется ли».</summary>
public readonly record struct TesterRule(string Pattern, bool Controlled);

/// <summary>
/// Компактный эталон для тестера ESP32: только то, что нужно для сверки,
/// уже разрешённое станцией.
/// </summary>
/// <remarks>
/// <para>
/// 🔴 Карта ролей на тестер не передаётся. Станция сама отбирает
/// контролируемые параметры эталона и выписывает упорядоченный список правил
/// для имён, которых в эталоне нет. Тестер повторяет только механику сверки, а
/// решения о том, что контролируется, остаются в одном месте
/// (<see cref="ParameterRoleMap"/>).
/// </para>
/// <para>
/// <see cref="Evaluate"/> — эталонная реализация алгоритма тестера на C#. Тест
/// сравнивает её с <see cref="ParameterTransfer.Plan"/>. Прошивка тестера
/// (<c>src/precheck.cpp</c>) — её построчный перенос, см.
/// <c>docs/esp32-tester-protocol.md</c>.
/// </para>
/// </remarks>
public sealed record TesterReference(
    string Id,
    string Hash,
    string Name,
    string Firmware,
    IReadOnlyList<TesterParam> Params,
    IReadOnlyList<TesterRule> Rules)
{
    /// <summary>Сколько расхождений тестер пишет в отметку, прежде чем свернуть остальные в <c>@more</c>.</summary>
    public const int MaxDetail = 30;

    /// <summary>Поля раздела «Регулятор AM32» по возрастанию offset; пусто — раздела нет.</summary>
    public IReadOnlyList<EscField> EscFields { get; init; } = [];

    /// <summary>Минимальная версия AM32 раздела; пусто — не проверять.</summary>
    public string EscFirmware { get; init; } = string.Empty;

    /// <summary>Собирает компактный эталон из эталона станции.</summary>
    public static TesterReference Build(CalibrationReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);

        var roles = reference.ToRoleMap();
        var values = reference.ParseParameters().Values;

        var parameters = values
            .Where(p => roles.IsControlled(p.Key))
            .OrderBy(static p => p.Key, StringComparer.Ordinal)
            .Select(static p => new TesterParam(
                p.Key,
                BitConverter.SingleToInt32Bits(ReferenceParamFile.ToBoardFloat(p.Value))))
            .ToArray();

        // Отступление побеждает правило умолчания для своего имени, поэтому
        // точные имена идут раньше масок: первое совпадение даёт тот же ответ,
        // что ParameterRoleMap.Classify.
        var rules = roles.Overrides
            .Select(static o => new TesterRule(o.Name, o.Control != ParameterControl.Uncontrolled))
            .Concat(roles.Rules.Select(static r => new TesterRule(r.Pattern.ToUpperInvariant(), r.Control != ParameterControl.Uncontrolled)))
            .ToArray();

        // Отпечаток, а не хеш параметров: тестер пишет его в отметку, и по нему
        // станция узнаёт эталон вместе с разделом регулятора.
        return new TesterReference(
            StationPrecheck.ReferenceKey(reference),
            reference.Fingerprint,
            reference.Name,
            reference.Firmware.Trim(),
            parameters,
            rules)
        {
            EscFields = reference.Esc?.Fields ?? [],
            EscFirmware = reference.Esc?.MinFirmware ?? string.Empty,
        };
    }

    /// <summary>
    /// Сверка так, как её делает тестер: прошивка, параметры эталона, лишние имена борта.
    /// </summary>
    /// <param name="boardFirmware">Строка прошивки борта; <c>null</c> — не получена.</param>
    /// <param name="board">Таблица параметров борта.</param>
    public IReadOnlyList<PrecheckMismatch> Evaluate(
        string? boardFirmware,
        IReadOnlyDictionary<string, ParamValue> board)
    {
        ArgumentNullException.ThrowIfNull(board);

        var list = new List<PrecheckMismatch>();

        if (Firmware.Length > 0)
        {
            var actual = boardFirmware?.Trim();
            if (!string.Equals(actual, Firmware, StringComparison.Ordinal))
            {
                list.Add(new PrecheckMismatch("@firmware", "firmware", Firmware, string.IsNullOrEmpty(actual) ? null : actual));
            }
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in Params)
        {
            names.Add(p.Name);
            if (!board.TryGetValue(p.Name, out var actual))
            {
                list.Add(new PrecheckMismatch(p.Name, "missing", Format(p.Value), null));
                continue;
            }

            if (!ReferenceParamFile.ValuesEqual(p.Value, actual.Value, actual.Type))
            {
                list.Add(new PrecheckMismatch(p.Name, "differs", Format(p.Value), Format(actual.Value)));
            }
        }

        foreach (var pair in board.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            if (!names.Contains(pair.Key) && IsControlled(pair.Key))
            {
                list.Add(new PrecheckMismatch(pair.Key, "extra", null, Format(pair.Value.Value)));
            }
        }

        return list;
    }

    /// <summary>Первое совпавшее правило; ни одно не совпало — имя контролируется.</summary>
    public bool IsControlled(string name)
    {
        foreach (var rule in Rules)
        {
            if (GlobMatch(rule.Pattern, name))
            {
                return rule.Controlled;
            }
        }

        return true;
    }

    /// <summary>
    /// Маска <c>*</c>/<c>?</c> без учёта регистра ASCII. Написана циклом, а не регулярным
    /// выражением, чтобы прошивка повторяла её дословно.
    /// </summary>
    public static bool GlobMatch(string pattern, string name)
    {
        int p = 0, n = 0, star = -1, mark = 0;
        while (n < name.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || Upper(pattern[p]) == Upper(name[n])))
            {
                p++;
                n++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = n;
            }
            else if (star >= 0)
            {
                p = star + 1;
                n = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    private static char Upper(char c) => c is >= 'a' and <= 'z' ? (char)(c - 32) : c;

    private static string Format(float value) => value.ToString("G9", CultureInfo.InvariantCulture);
}
