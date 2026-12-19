using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ARDU_OTK.Shared.Precheck;

/// <summary>
/// Формат обмена отметками между станциями и с тестером по Wi‑Fi
/// (docs/esp32-precheck.md, «Сеть станций»).
/// </summary>
/// <remarks>
/// <para>
/// Ведущего нет. Каждая станция раз в несколько секунд рассылает маяк с
/// отпечатком своего версионного вектора. Увидев чужой отпечаток, станция
/// подключается к соседу по TCP, и за одно соединение стороны обмениваются
/// недостающими записями в обе стороны. Записи неизменяемы, поэтому слияние —
/// объединение множеств, и порядок приёма не важен.
/// </para>
/// <para>
/// Двусторонний обмен за одно соединение нужен из-за брандмауэра: станции без
/// разрешающего правила никто не может позвонить, но сама она звонить может —
/// и при этом и отдаёт свои записи, и забирает чужие.
/// </para>
/// </remarks>
public static class PrecheckSync
{
    /// <summary>UDP-порт маяков.</summary>
    public const int BeaconPort = 47820;

    /// <summary>TCP-порт обмена записями и приёма отметок от тестера.</summary>
    public const int SyncPort = 47821;

    public const int ProtocolVersion = 1;

    /// <summary>Записей в одном ответе. Остальное — следующим соединением.</summary>
    public const int BatchSize = 500;

    /// <summary>Предел строки протокола: 500 записей с подробностями укладываются с запасом.</summary>
    public const int MaxLineBytes = 4 * 1024 * 1024;

    private static readonly byte[] TagInfo = Encoding.ASCII.GetBytes("ardu-otk/beacon/v1");

    /// <summary>
    /// Метка сети в маяке: по ней станции и тестеры узнают своих. Выводится из
    /// ключа предпроверки и не раскрывает ни его, ни код сети.
    /// </summary>
    public static string NetworkTag(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Convert.ToHexString(HMACSHA256.HashData(key, TagInfo), 0, 8);
    }

    /// <summary>
    /// Отпечаток станции в маяке: вектор отметок и справочник мастеров.
    /// Совпал у соседа — обмениваться нечем.
    /// </summary>
    public static string Digest(IReadOnlyDictionary<string, long> vector, IEnumerable<MasterRecord> masters) =>
        Digest(vector) + MasterRecord.Fingerprint(masters);

    /// <summary>
    /// Отпечаток станции в маяке: вектор отметок, справочник мастеров и
    /// справочник сервисных бортов. Пустой справочник сервисных бортов отпечаток
    /// не меняет — сеть без них совместима со станциями прежних выпусков.
    /// </summary>
    public static string Digest(
        IReadOnlyDictionary<string, long> vector,
        IEnumerable<MasterRecord> masters,
        IEnumerable<ServiceBoardRecord> serviceBoards) =>
        Digest(vector, masters) + ServiceBoardRecord.Fingerprint(serviceBoards);

    /// <summary>
    /// Отпечаток станции в маяке вместе с действующими настройками регуляторов
    /// AM32. Набора нет — отпечаток тот же, что без него: сеть без настроек
    /// регуляторов совместима со станциями прежних выпусков.
    /// </summary>
    public static string Digest(
        IReadOnlyDictionary<string, long> vector,
        IEnumerable<MasterRecord> masters,
        IEnumerable<ServiceBoardRecord> serviceBoards,
        ARDU_OTK.Shared.Esc.EscSettingsRecord? escSettings) =>
        Digest(vector, masters, serviceBoards) + ARDU_OTK.Shared.Esc.EscSettingsRecord.Fingerprint(escSettings);

    /// <summary>Отпечаток версионного вектора: совпал — обмениваться нечем.</summary>
    public static string Digest(IReadOnlyDictionary<string, long> vector)
    {
        ArgumentNullException.ThrowIfNull(vector);

        var text = new StringBuilder();
        foreach (var pair in vector.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            text.Append(pair.Key).Append(':').Append(pair.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 8);
    }

    /// <summary>
    /// Чего из своего не хватает соседу: по каждому источнику — номер, после
    /// которого выдавать.
    /// </summary>
    public static IReadOnlyList<(string Origin, long After)> Missing(
        IReadOnlyDictionary<string, long> mine,
        IReadOnlyDictionary<string, long> theirs)
    {
        ArgumentNullException.ThrowIfNull(mine);
        ArgumentNullException.ThrowIfNull(theirs);

        return mine
            .Where(p => p.Value > (theirs.TryGetValue(p.Key, out var seq) ? seq : 0))
            .OrderBy(static p => p.Key, StringComparer.Ordinal)
            .Select(p => (p.Key, theirs.TryGetValue(p.Key, out var seq) ? seq : 0L))
            .ToList();
    }

    // --- Маяк ---------------------------------------------------------------

    public static JsonObject Beacon(string tag, string node, int port, string digest) => new()
    {
        ["v"] = ProtocolVersion,
        ["op"] = "beacon",
        ["tag"] = tag,
        ["node"] = node,
        ["port"] = port,
        ["digest"] = digest,
        // Время станции: тестер, работающий без станции под рукой, берёт его
        // для отметок, сделанных до синхронизации часов.
        ["unixMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    };

    // --- Вектор -------------------------------------------------------------

    public static JsonObject ToJson(IReadOnlyDictionary<string, long> vector)
    {
        ArgumentNullException.ThrowIfNull(vector);
        var o = new JsonObject();
        foreach (var pair in vector.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            o[pair.Key] = pair.Value;
        }

        return o;
    }

    public static Dictionary<string, long> ReadVector(JsonNode? node)
    {
        var vector = new Dictionary<string, long>(StringComparer.Ordinal);
        if (node is JsonObject o)
        {
            foreach (var pair in o)
            {
                if (pair.Key.Length > 0 && pair.Value is JsonValue v && v.TryGetValue<long>(out var seq) && seq > 0)
                {
                    vector[pair.Key] = seq;
                }
            }
        }

        return vector;
    }

    // --- Записи -------------------------------------------------------------

    /// <summary>Запись для передачи. Источник и номер — только при обмене станций.</summary>
    public static JsonObject ToJson(PrecheckRecord record, bool withOrigin)
    {
        ArgumentNullException.ThrowIfNull(record);

        var o = new JsonObject
        {
            ["id"] = record.Id.ToString("D", CultureInfo.InvariantCulture),
            ["boardUid"] = record.BoardUid,
            ["source"] = record.Source,
            ["deviceId"] = record.DeviceId,
            ["referenceId"] = record.ReferenceId,
            ["referenceHash"] = record.ReferenceHash,
            ["firmware"] = record.Firmware,
            ["boardType"] = record.BoardType,
            ["verdict"] = record.Verdict,
            ["detail"] = record.Detail,
            ["checkedUtc"] = record.CheckedUtc.UtcDateTime.ToString(PrecheckSignature.TimestampFormat, CultureInfo.InvariantCulture),
            ["signature"] = record.Signature,
        };

        if (record.MasterId.Length > 0)
        {
            o["masterId"] = record.MasterId;
            o["masterName"] = record.MasterName;
        }

        // Обычная сверка уходит без полей вида: так её понимает станция,
        // выпущенная до сервисной проверки.
        if (PrecheckSignature.NeedsModeFormat(record))
        {
            o["mode"] = record.Mode;
            o["gps"] = record.Gps;
            o["compass"] = record.Compass;
        }

        if (withOrigin)
        {
            o["originNode"] = record.OriginNode;
            o["originSeq"] = record.OriginSeq;
        }

        return o;
    }

    /// <summary>Запись из передачи; <c>null</c> — поля не разбираются.</summary>
    public static PrecheckRecord? ReadRecord(JsonNode? node)
    {
        if (node is not JsonObject o)
        {
            return null;
        }

        if (!Guid.TryParse(Str(o, "id"), out var id)
            || !DateTimeOffset.TryParseExact(
                Str(o, "checkedUtc"),
                PrecheckSignature.TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var checkedUtc))
        {
            return null;
        }

        return new PrecheckRecord(
            id,
            Str(o, "boardUid").Trim().ToUpperInvariant(),
            Str(o, "source"),
            Str(o, "deviceId"),
            Str(o, "referenceId"),
            Str(o, "referenceHash"),
            Str(o, "firmware"),
            Str(o, "boardType"),
            Str(o, "verdict"),
            Str(o, "detail"),
            checkedUtc,
            Str(o, "signature"))
        {
            OriginNode = Str(o, "originNode"),
            OriginSeq = o["originSeq"] is JsonValue v && v.TryGetValue<long>(out var seq) ? seq : 0,
            MasterId = Str(o, "masterId"),
            MasterName = Str(o, "masterName"),
            Mode = Str(o, "mode") is { Length: > 0 } mode ? mode : PrecheckModes.Params,
            Gps = Flag(o, "gps"),
            Compass = Flag(o, "compass"),
        };
    }

    /// <summary>Итог датчика: <c>true</c>/<c>false</c>; нет поля или <c>null</c> — не проверялся.</summary>
    public static bool? Flag(JsonObject o, string name)
    {
        ArgumentNullException.ThrowIfNull(o);
        return o[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
    }

    /// <summary>
    /// Вид проверки и итоги датчиков согласованы: у сверки параметров и у
    /// регуляторов итогов датчиков нет, у сервисной есть оба. ERP отклоняет пачку с сервисной отметкой без
    /// итога, поэтому такая не принимается уже здесь.
    /// </summary>
    public static bool IsModeConsistent(PrecheckRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Mode switch
        {
            PrecheckModes.Params => record.Gps is null && record.Compass is null,
            PrecheckModes.Service => record.Gps is not null && record.Compass is not null,
            PrecheckModes.Esc => record.Gps is null && record.Compass is null,
            _ => false,
        };
    }

    /// <summary>
    /// Запись годится к приёму: подпись сети верна, поля в допустимых значениях.
    /// </summary>
    public static bool IsAcceptable(PrecheckRecord record, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(key);

        if (record.BoardUid.Length == 0
            || (record.Source != PrecheckSources.Esp32 && record.Source != PrecheckSources.Station)
            || (record.Verdict != PrecheckVerdicts.Pass && record.Verdict != PrecheckVerdicts.Fail)
            || !IsModeConsistent(record)
            || !record.IsSigned)
        {
            return false;
        }

        try
        {
            return PrecheckSignature.Verify(record, key);
        }
        catch (ArgumentException)
        {
            // Перевод строки в поле: такую запись подписать нельзя, значит, она чужая.
            return false;
        }
    }

    private static string Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;
}
