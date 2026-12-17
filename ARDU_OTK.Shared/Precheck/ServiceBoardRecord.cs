using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ARDU_OTK.Shared.Precheck;

/// <summary>
/// Полётник в сервисе: тестер, прочитав его UID, вместо сверки параметров
/// проверяет, что подключены GPS и компас и от них идут данные
/// (<see cref="PrecheckModes.Service"/>). Запись справочника в последней редакции.
/// </summary>
/// <remarks>
/// <para>
/// Справочник ведётся вручную на любой станции и расходится по сети так же, как
/// справочник мастеров (<see cref="MasterRecord"/>): редакция целиком заменяет
/// прежнюю, побеждает более поздняя <see cref="ChangedUtc"/>, при равенстве —
/// большая по <see cref="ChangedBy"/>. Порядок приёма не важен.
/// </para>
/// <para>
/// UID из списка не удаляется, а выключается: удалённую строку соседняя
/// станция вернула бы при следующем обмене, а выключенная редакция побеждает
/// включённую по времени, как любая другая.
/// </para>
/// <para>
/// Тестер получает только список включённых UID и его отпечаток
/// (<see cref="ListHash"/>); подпись редакций остаётся между станциями.
/// </para>
/// </remarks>
/// <param name="BoardUid">UID платы, hex в верхнем регистре — как <see cref="PrecheckRecord.BoardUid"/>.</param>
/// <param name="Note">Пометка оператора: зачем борт в сервисе; пусто — нет.</param>
/// <param name="IsActive">Выключенный UID проверяется как обычный борт.</param>
/// <param name="ChangedUtc">Когда сделана эта редакция.</param>
/// <param name="ChangedBy">Станция, сделавшая эту редакцию.</param>
/// <param name="Signature">HMAC редакции ключом сети, base64; пусто — подписать было нечем.</param>
public sealed record ServiceBoardRecord(
    string BoardUid,
    string Note,
    bool IsActive,
    DateTimeOffset ChangedUtc,
    string ChangedBy,
    string Signature)
{
    /// <summary>Первая строка канонической формы — версия формата.</summary>
    public const string FormatTag = "ardu-otk-service-board/1";

    /// <summary>
    /// Предел длины UID: столько держит тестер (<c>FcCheckResult.board_uid</c>,
    /// 39 знаков). uid2 ArduPilot — 18 байт, 36 hex-знаков.
    /// </summary>
    public const int MaxUidLength = 39;

    public const int MaxNoteLength = 64;

    /// <summary>Наибольшее число включённых UID: столько хранит тестер.</summary>
    public const int MaxActive = 512;

    public bool IsSigned => Signature.Length > 0;

    /// <summary>
    /// UID в форме станции: без пробелов по краям, в верхнем регистре;
    /// <c>null</c> — не hex или длиннее <see cref="MaxUidLength"/>.
    /// </summary>
    public static string? NormalizeUid(string? uid)
    {
        var text = (uid ?? string.Empty).Trim().ToUpperInvariant();
        if (text.StartsWith("0X", StringComparison.Ordinal))
        {
            text = text[2..];
        }

        return text.Length is > 0 and <= MaxUidLength && text.All(Uri.IsHexDigit) ? text : null;
    }

    /// <summary>Эта редакция заменяет <paramref name="other"/>.</summary>
    public bool IsNewerThan(ServiceBoardRecord other)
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
            BoardUid,
            Note,
            IsActive ? "1" : "0",
            ChangedUtc.UtcDateTime.ToString(PrecheckSignature.TimestampFormat, CultureInfo.InvariantCulture),
            ChangedBy,
        };

        if (fields.Any(static f => f.Contains('\n', StringComparison.Ordinal)))
        {
            throw new ArgumentException("Поле сервисного борта содержит перевод строки.");
        }

        return string.Join('\n', fields);
    }

    public ServiceBoardRecord Sign(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return this with { Signature = Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(Canonical()))) };
    }

    /// <summary>Редакция годится к приёму: поля в пределах, подпись сети верна.</summary>
    public bool IsAcceptable(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (NormalizeUid(BoardUid) != BoardUid || Note.Length > MaxNoteLength || ChangedBy.Length == 0 || !IsSigned)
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
        ["uid"] = BoardUid,
        ["note"] = Note,
        ["active"] = IsActive,
        ["changedUtc"] = ChangedUtc.UtcDateTime.ToString(PrecheckSignature.TimestampFormat, CultureInfo.InvariantCulture),
        ["changedBy"] = ChangedBy,
        ["signature"] = Signature,
    };

    /// <summary>Редакция из передачи; <c>null</c> — поля не разбираются.</summary>
    public static ServiceBoardRecord? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o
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
        return new ServiceBoardRecord(Str(o, "uid"), Str(o, "note"), active, changed, Str(o, "changedBy"), Str(o, "signature"));
    }

    /// <summary>
    /// Отпечаток справочника для маяка; пустой справочник — пустая строка, чтобы
    /// отпечаток сети без сервисных бортов не менялся и станции прежних выпусков
    /// не видели расхождения там, где его нет.
    /// </summary>
    public static string Fingerprint(IEnumerable<ServiceBoardRecord> boards)
    {
        ArgumentNullException.ThrowIfNull(boards);
        var text = new StringBuilder();
        foreach (var b in boards.OrderBy(static b => b.BoardUid, StringComparer.Ordinal))
        {
            text.Append(b.BoardUid).Append(':').Append(b.Signature).Append('\n');
        }

        return text.Length == 0
            ? string.Empty
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 8);
    }

    /// <summary>Включённые UID для тестера, по возрастанию (ordinal).</summary>
    public static IReadOnlyList<string> ActiveUids(IEnumerable<ServiceBoardRecord> boards)
    {
        ArgumentNullException.ThrowIfNull(boards);
        return boards
            .Where(static b => b.IsActive)
            .Select(static b => b.BoardUid)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static u => u, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Отпечаток списка UID на тестере: тестер хранит его вместе со списком и
    /// отдаёт в <c>hello</c> и в сигнале о себе; не совпал со списком станции —
    /// станция досылает список. Пустой список — пустая строка: таков и тестер,
    /// которому список ни разу не присылали.
    /// </summary>
    public static string ListHash(IReadOnlyList<string> sortedUids)
    {
        ArgumentNullException.ThrowIfNull(sortedUids);
        return sortedUids.Count == 0
            ? string.Empty
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', sortedUids))), 0, 8);
    }

    private static string Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;
}
