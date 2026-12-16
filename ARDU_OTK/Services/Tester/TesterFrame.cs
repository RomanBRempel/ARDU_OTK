using System;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace ARDU_OTK.Services.Tester;

/// <summary>
/// Кадр протокола тестера: <c>@OTK &lt;json&gt;*&lt;crc&gt;</c> (docs/esp32-tester-protocol.md).
/// </summary>
public static class TesterFrame
{
    public const string Prefix = "@OTK ";

    /// <summary>Строка кадра без перевода строки.</summary>
    public static string Encode(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Prefix + json + "*" + Crc(json);
    }

    /// <summary>
    /// JSON из строки порта; <c>null</c> — строка не кадр (журнал тестера) либо CRC не сошёлся.
    /// </summary>
    public static string? TryDecode(string line)
    {
        if (line is null || !line.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var star = line.LastIndexOf('*');
        if (star < Prefix.Length || line.Length - star != 9)
        {
            return null;
        }

        var json = line[Prefix.Length..star];
        return string.Equals(Crc(json), line[(star + 1)..], StringComparison.Ordinal) ? json : null;
    }

    /// <summary>
    /// <c>seq</c> ответа; <c>null</c> — поля нет либо оно не целое число.
    /// </summary>
    /// <remarks>
    /// Поля ответа читаются только так, без <c>GetValue</c>: тот бросает на значении
    /// не того типа, а исключение из разбора строки останавливало чтение порта.
    /// </remarks>
    public static long? Seq(JsonObject response) =>
        response["seq"] is JsonValue value && value.TryGetValue<long>(out var seq) ? seq : null;

    /// <summary>Тестер подтвердил команду: <c>"ok": true</c>; иное значение или тип — отказ.</summary>
    public static bool IsOk(JsonObject response) =>
        response["ok"] is JsonValue value && value.TryGetValue<bool>(out var ok) && ok;

    /// <summary>Текст отказа тестера; <c>null</c> — поля нет, оно пустое или не строка.</summary>
    public static string? Error(JsonObject response) =>
        response["error"] is JsonValue value && value.TryGetValue<string>(out var error) && error.Length > 0 ? error : null;

    /// <summary>CRC-32 IEEE (как zlib) байт UTF-8, 8 hex-знаков в верхнем регистре.</summary>
    public static string Crc(string json) =>
        Crc32(Encoding.UTF8.GetBytes(json)).ToString("X8", CultureInfo.InvariantCulture);

    /// <summary>CRC-32 IEEE побитово — та же запись, что otk::crc32 в прошивке.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1u)));
            }
        }

        return ~crc;
    }
}
