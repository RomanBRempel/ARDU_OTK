using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ARDU_OTK.Shared.Precheck;

namespace ARDU_OTK.Shared.Esc;

/// <summary>
/// Действующие настройки регуляторов AM32 сети станций — редакция набора
/// (<see cref="EscSettings"/>), по которому все тестеры проверяют регуляторы.
/// </summary>
/// <remarks>
/// <para>
/// 🔴 Настройки AM32 — <b>не часть эталона борта</b> (решение 2026-12-18):
/// регулятор проверяется до установки, отдельно от полётника, и набор один на
/// всю сеть. Ведётся на любой станции и расходится по сети так же, как
/// справочник сервисных бортов (<see cref="ServiceBoardRecord"/>): новая
/// редакция целиком заменяет прежнюю, побеждает более поздняя
/// <see cref="ChangedUtc"/>, при равенстве — большая по <see cref="ChangedBy"/>.
/// </para>
/// <para>
/// Набор не удаляется, а очищается: редакция без полей значит «регуляторы не
/// проверяются». Удалённую строку соседняя станция вернула бы при обмене.
/// </para>
/// <para>
/// Тестер получает только содержимое набора, <see cref="Id"/> редакции и
/// отпечаток набора (<see cref="EscSettings.Hash"/>); их он пишет в отметку
/// регулятора (<c>referenceId</c>/<c>referenceHash</c>). Подпись редакции
/// остаётся между станциями.
/// </para>
/// </remarks>
/// <param name="Id">Ключ редакции: каждая правка — новый; по нему отметка ссылается на набор.</param>
/// <param name="MinFirmware">Минимальная версия AM32 <c>"major.minor"</c>; пусто — не проверять.</param>
/// <param name="FieldsText">Контролируемые байты строками <c>offset=value</c> (<see cref="EscSettings.FieldsText"/>); пусто — набор очищен.</param>
/// <param name="Note">Пометка технолога: модель регулятора, партия; пусто — нет.</param>
/// <param name="ChangedUtc">Когда сделана эта редакция.</param>
/// <param name="ChangedBy">Станция, сделавшая эту редакцию.</param>
/// <param name="Signature">HMAC редакции ключом сети, base64; пусто — подписать было нечем.</param>
public sealed record EscSettingsRecord(
    Guid Id,
    string MinFirmware,
    string FieldsText,
    string Note,
    DateTimeOffset ChangedUtc,
    string ChangedBy,
    string Signature)
{
    /// <summary>Первая строка канонической формы — версия формата.</summary>
    public const string FormatTag = "ardu-otk-esc-settings/1";

    public const int MaxNoteLength = 64;

    public bool IsSigned => Signature.Length > 0;

    /// <summary>Набор очищен: регуляторы не проверяются.</summary>
    public bool IsCleared => FieldsText.Length == 0;

    /// <summary>Содержимое набора; <c>null</c> — набор очищен.</summary>
    /// <exception cref="FormatException">Поля не разбираются.</exception>
    public EscSettings? Settings => EscSettings.Parse(MinFirmware, FieldsText);

    /// <summary>Эта редакция заменяет <paramref name="other"/>.</summary>
    public bool IsNewerThan(EscSettingsRecord other)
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

    /// <summary>
    /// Каноническая форма: поля через перевод строки в фиксированном порядке.
    /// Поля набора идут одной строкой через <c>;</c>: перевод строки разделяет поля.
    /// </summary>
    public string Canonical()
    {
        var fields = new[]
        {
            FormatTag,
            Id.ToString("D", CultureInfo.InvariantCulture),
            MinFirmware,
            FieldsText.Replace('\n', ';'),
            Note,
            ChangedUtc.UtcDateTime.ToString(PrecheckSignature.TimestampFormat, CultureInfo.InvariantCulture),
            ChangedBy,
        };

        if (fields.Any(static f => f.Contains('\n', StringComparison.Ordinal)))
        {
            throw new ArgumentException("Поле настроек регулятора содержит перевод строки.");
        }

        return string.Join('\n', fields);
    }

    public EscSettingsRecord Sign(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return this with { Signature = Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(Canonical()))) };
    }

    /// <summary>Редакция годится к приёму: поля разбираются, подпись сети верна.</summary>
    public bool IsAcceptable(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (Id == Guid.Empty || Note.Length > MaxNoteLength || Note.Contains('\n', StringComparison.Ordinal)
            || ChangedBy.Length == 0 || !IsSigned)
        {
            return false;
        }

        try
        {
            // Набор, который не разбирается, тестерам не отдать: не принимать.
            var settings = Settings;
            if (settings is not null && (settings.FieldsText() != FieldsText || settings.MinFirmware != MinFirmware))
            {
                return false;
            }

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
        ["minFirmware"] = MinFirmware,
        ["fields"] = FieldsText,
        ["note"] = Note,
        ["changedUtc"] = ChangedUtc.UtcDateTime.ToString(PrecheckSignature.TimestampFormat, CultureInfo.InvariantCulture),
        ["changedBy"] = ChangedBy,
        ["signature"] = Signature,
    };

    /// <summary>Редакция из передачи; <c>null</c> — поля не разбираются.</summary>
    public static EscSettingsRecord? FromJson(JsonNode? node)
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

        return new EscSettingsRecord(
            id, Str(o, "minFirmware"), Str(o, "fields"), Str(o, "note"), changed, Str(o, "changedBy"), Str(o, "signature"));
    }

    /// <summary>
    /// Отпечаток для маяка станции; набора нет — пустая строка, чтобы отпечаток
    /// сети без настроек регуляторов не менялся и станции прежних выпусков не
    /// видели расхождения там, где его нет.
    /// </summary>
    public static string Fingerprint(EscSettingsRecord? record) =>
        record is null || !record.IsSigned
            ? string.Empty
            : "E" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(record.Canonical() + "\n" + record.Signature)), 0, 8);

    /// <summary>
    /// Что должно стоять на тестере: ключ редакции и отпечаток набора. Набора
    /// нет или он очищен — пустые строки: таков и тестер, которому набор ни
    /// разу не присылали.
    /// </summary>
    public static (string Id, string Hash, int Count) ForTester(EscSettingsRecord? record)
    {
        var settings = record?.Settings;
        return settings is null
            ? (string.Empty, string.Empty, 0)
            : (record!.Id.ToString("D", CultureInfo.InvariantCulture), settings.Hash, settings.Fields.Count);
    }

    private static string Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;
}
