using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ARDU_OTK.Shared.Precheck;

/// <summary>
/// Мастер участка — тот, за кем закреплён тестер ESP32. Запись справочника
/// мастеров в последней редакции.
/// </summary>
/// <remarks>
/// <para>
/// Справочник ведётся на любой станции и расходится по сети вместе с отметками
/// предпроверки (<see cref="PrecheckSync"/>). Редакция целиком заменяет
/// прежнюю: побеждает более поздняя <see cref="ChangedUtc"/>, при равенстве —
/// большая по <see cref="ChangedBy"/> (<see cref="IsNewerThan"/>). Порядок
/// приёма при этом не важен, и все станции сходятся к одному справочнику.
/// </para>
/// <para>
/// Мастер не удаляется, а выключается: на него ссылаются отметки, и учётной
/// системе нужен он сам, а не пустой ключ.
/// </para>
/// <para>
/// Подпись — тот же ключ сети, что у отметок: чужая сеть не может ни завести
/// мастера, ни переименовать существующего.
/// </para>
/// </remarks>
/// <param name="Id">Постоянный ключ мастера: его получает тестер, отметки и учётная система.</param>
/// <param name="Code">Табельный номер; пусто — не задан.</param>
/// <param name="Name">ФИО.</param>
/// <param name="IsActive">Выключенного нельзя закрепить за тестером, но его отметки остаются.</param>
/// <param name="ChangedUtc">Когда сделана эта редакция.</param>
/// <param name="ChangedBy">Станция, сделавшая эту редакцию.</param>
/// <param name="Signature">HMAC редакции ключом сети, base64; пусто — подписать было нечем.</param>
public sealed record MasterRecord(
    Guid Id,
    string Code,
    string Name,
    bool IsActive,
    DateTimeOffset ChangedUtc,
    string ChangedBy,
    string Signature)
{
    /// <summary>Первая строка канонической формы — версия формата.</summary>
    public const string FormatTag = "ardu-otk-master/1";

    /// <summary>Предел длины ФИО: столько же хранит тестер.</summary>
    public const int MaxNameLength = 64;

    public const int MaxCodeLength = 32;

    public bool IsSigned => Signature.Length > 0;

    /// <summary>ФИО с табельным номером — для списков.</summary>
    public string DisplayName => Code.Length > 0 ? $"{Name} ({Code})" : Name;

    /// <summary>Эта редакция заменяет <paramref name="other"/>.</summary>
    public bool IsNewerThan(MasterRecord other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var byTime = ChangedUtc.CompareTo(other.ChangedUtc);
        if (byTime != 0)
        {
            return byTime > 0;
        }

        var byNode = string.CompareOrdinal(ChangedBy, other.ChangedBy);
        return byNode != 0 ? byNode > 0 : string.CompareOrdinal(Signature, other.Signature) > 0;
    }

    /// <summary>Каноническая форма: поля через перевод строки в фиксированном порядке.</summary>
    public string Canonical()
    {
        var fields = new[]
        {
            FormatTag,
            Id.ToString("D", CultureInfo.InvariantCulture),
            Code,
            Name,
            IsActive ? "1" : "0",
            ChangedUtc.UtcDateTime.ToString(PrecheckSignature.TimestampFormat, CultureInfo.InvariantCulture),
            ChangedBy,
        };

        if (fields.Any(static f => f.Contains('\n', StringComparison.Ordinal)))
        {
            throw new ArgumentException("Поле мастера содержит перевод строки.");
        }

        return string.Join('\n', fields);
    }

    public MasterRecord Sign(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return this with { Signature = Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(Canonical()))) };
    }

    /// <summary>Редакция годится к приёму: поля в пределах, подпись сети верна.</summary>
    public bool IsAcceptable(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (Id == Guid.Empty || Name.Trim().Length == 0 || Name.Length > MaxNameLength
            || Code.Length > MaxCodeLength || ChangedBy.Length == 0 || !IsSigned)
        {
            return false;
        }

        try
        {
            var actual = Convert.FromBase64String(Signature);
            var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(Canonical()));
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return false;
        }
    }

    public JsonObject ToJson() => new()
    {
        ["id"] = Id.ToString("D", CultureInfo.InvariantCulture),
        ["code"] = Code,
        ["name"] = Name,
        ["active"] = IsActive,
        ["changedUtc"] = ChangedUtc.UtcDateTime.ToString(PrecheckSignature.TimestampFormat, CultureInfo.InvariantCulture),
        ["changedBy"] = ChangedBy,
        ["signature"] = Signature,
    };

    /// <summary>Редакция из передачи; <c>null</c> — поля не разбираются.</summary>
    public static MasterRecord? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o
            || !Guid.TryParse(Str(o, "id"), out var id)
            || !DateTimeOffset.TryParseExact(
                Str(o, "changedUtc"),
                PrecheckSignature.TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var changed))
        {
            return null;
        }

        var active = o["active"] is JsonValue v && v.TryGetValue<bool>(out var a) && a;
        return new MasterRecord(id, Str(o, "code"), Str(o, "name"), active, changed, Str(o, "changedBy"), Str(o, "signature"));
    }

    /// <summary>
    /// Отпечаток справочника: совпал у двух станций — справочники одинаковы.
    /// Входит в отпечаток маяка вместе с вектором отметок.
    /// </summary>
    public static string Fingerprint(IEnumerable<MasterRecord> masters)
    {
        ArgumentNullException.ThrowIfNull(masters);
        var text = new StringBuilder();
        foreach (var m in masters.OrderBy(static m => m.Id))
        {
            text.Append(m.Id.ToString("N", CultureInfo.InvariantCulture)).Append(':').Append(m.Signature).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 8);
    }

    private static string Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;
}
