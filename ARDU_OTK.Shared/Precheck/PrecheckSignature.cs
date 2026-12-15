using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ARDU_OTK.Shared.Network;

namespace ARDU_OTK.Shared.Precheck;

/// <summary>
/// Подпись отметки предпроверки ключом, выведенным из кода сети.
/// </summary>
/// <remarks>
/// <para>
/// Отметку «борт проверен» может прислать кто угодно в локальной сети, поэтому
/// станция принимает только подписанные. Ключ есть у каждой станции сети и у
/// настроенных ею тестеров ESP32.
/// </para>
/// <para>
/// 🔴 Ключ выводится из кода сети отдельной меткой HKDF, а сам код на тестер не
/// попадает: ключ, извлечённый из тестера, позволяет подделать отметку, но не
/// открывает пакет сети с эталонами и хешами паролей.
/// </para>
/// <para>
/// 🔴 Каноническая форма (<see cref="Canonical"/>) — контракт с прошивкой тестера.
/// Меняя её, меняют <see cref="FormatTag"/> и прошивку одновременно.
/// </para>
/// </remarks>
public static class PrecheckSignature
{
    /// <summary>Первая строка канонической формы — версия формата подписи.</summary>
    public const string FormatTag = "ardu-otk-precheck/1";

    /// <summary>
    /// Формат отметки с мастером: после времени проверки — ключ и ФИО мастера.
    /// Отметки без мастера по-прежнему в формате <see cref="FormatTag"/>: так
    /// подписаны все старые записи и отметки прежних прошивок тестера.
    /// </summary>
    public const string FormatTagWithMaster = "ardu-otk-precheck/2";

    /// <summary>Формат времени в канонической форме: UTC, миллисекунды, фиксированная ширина.</summary>
    public const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    private static readonly byte[] Salt = "ARDU_OTK.precheck.v1"u8.ToArray();

    private static readonly byte[] Info = "ardu-otk/precheck/v1"u8.ToArray();

    /// <summary>
    /// Ключ предпроверки сети; <c>null</c> — код сети не задан или неверен.
    /// </summary>
    public static byte[]? DeriveKey(string? networkCode)
    {
        var normalized = NetworkSeal.NormalizeCode(networkCode);
        return normalized is null
            ? null
            : HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(normalized), 32, Salt, Info);
    }

    /// <summary>
    /// Каноническая форма: поля в фиксированном порядке через перевод строки,
    /// <see cref="PrecheckRecord.Detail"/> последним — только в нём перевод строки допустим.
    /// </summary>
    public static string Canonical(PrecheckRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var withMaster = record.MasterId.Length > 0;
        var fields = new List<string>
        {
            withMaster ? FormatTagWithMaster : FormatTag,
            record.Id.ToString("D", CultureInfo.InvariantCulture),
            record.BoardUid,
            record.Source,
            record.DeviceId,
            record.ReferenceId,
            record.ReferenceHash,
            record.Firmware,
            record.BoardType,
            record.Verdict,
            record.CheckedUtc.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture),
        };

        if (withMaster)
        {
            fields.Add(record.MasterId);
            fields.Add(record.MasterName);
        }

        foreach (var field in fields)
        {
            if (field.Contains('\n', StringComparison.Ordinal))
            {
                throw new ArgumentException("Поле отметки предпроверки содержит перевод строки.", nameof(record));
            }
        }

        return string.Join('\n', fields) + "\n" + record.Detail;
    }

    /// <summary>Подписанная копия записи.</summary>
    public static PrecheckRecord Sign(PrecheckRecord record, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return record with { Signature = Compute(record, key) };
    }

    /// <summary>Подпись записи верна для данного ключа.</summary>
    public static bool Verify(PrecheckRecord record, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(key);

        if (!record.IsSigned)
        {
            return false;
        }

        byte[] actual;
        try
        {
            actual = Convert.FromBase64String(record.Signature);
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(Canonical(record)));
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static string Compute(PrecheckRecord record, byte[] key) =>
        Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(Canonical(record))));
}
