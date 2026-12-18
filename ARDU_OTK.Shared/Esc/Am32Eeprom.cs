using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ARDU_OTK.Shared.Esc;

/// <summary>
/// Раскладка настроек регулятора AM32 — блок <c>EEprom_t</c> из 192 байт
/// (<c>Inc/eeprom.h</c> прошивки AM32).
/// </summary>
/// <remarks>
/// <para>
/// 🔴 Таблица имён одна на станцию и тестер: тестер пишет имена полей в отметку
/// сам (по offset, <c>esc_frames.cpp</c>), станция показывает их технологу.
/// Имя — поле <c>eeprom.h</c> в snake_case (строчными, <c>current_P</c> →
/// <c>current_p</c>; опечатка <c>thottle</c> сохранена) с префиксом
/// <c>ESC.</c>; вложенные структуры (<c>limits.temperature</c>,
/// <c>servo.neutral</c>, <c>can.can_node</c>) — через подчёркивание. Offset
/// без имени (резерв, мелодия, хвост CAN) — <c>ESC.byte&lt;N&gt;</c>.
/// Меняя таблицу, меняют прошивку тестера одновременно: иначе одно и то же
/// поле в отметках разных тестеров называлось бы по-разному.
/// </para>
/// <para>
/// Байты 0–4 — версии и служебные: 2 (версия загрузчика) загрузчик подменяет
/// сам, 3–4 — версия прошивки, она сверяется отдельно (минимальная версия
/// эталона), а не побайтно. Мелодия (48–175) и CAN (176–191) по умолчанию не
/// контролируются.
/// </para>
/// </remarks>
public static class Am32Eeprom
{
    /// <summary>Размер блока настроек.</summary>
    public const int Size = 192;

    public const int EepromVersionOffset = 1;

    public const int FirmwareMajorOffset = 3;

    public const int FirmwareMinorOffset = 4;

    /// <summary>Первый байт настроек: всё ниже — версии и служебные байты.</summary>
    public const int FirstSetting = 5;

    /// <summary>Последний байт настроек перед мелодией.</summary>
    public const int LastSetting = 47;

    /// <summary>Префикс имени поля в отметке.</summary>
    public const string NamePrefix = "ESC.";

    private static readonly Dictionary<int, string> Names = new()
    {
        [1] = "eeprom_version",
        [3] = "version_major",
        [4] = "version_minor",
        [5] = "max_ramp",
        [6] = "minimum_duty_cycle",
        [7] = "disable_stick_calibration",
        [8] = "absolute_voltage_cutoff",
        [9] = "current_p",
        [10] = "current_i",
        [11] = "current_d",
        [12] = "active_brake_power",
        [13] = "brake_on_zero_throttle",
        [14] = "demag_comp",
        [17] = "dir_reversed",
        [18] = "bi_direction",
        [19] = "use_sine_start",
        [20] = "comp_pwm",
        [21] = "variable_pwm",
        [22] = "stuck_rotor_protection",
        [23] = "advance_level",
        [24] = "pwm_frequency",
        [25] = "startup_power",
        [26] = "motor_kv",
        [27] = "motor_poles",
        [28] = "brake_on_stop",
        [29] = "stall_protection",
        [30] = "beep_volume",
        [31] = "telemetry_on_interval",
        [32] = "servo_low_threshold",
        [33] = "servo_high_threshold",
        [34] = "servo_neutral",
        [35] = "servo_dead_band",
        [36] = "low_voltage_cut_off",
        [37] = "low_cell_volt_cutoff",
        [38] = "rc_car_reverse",
        [39] = "use_hall_sensors",
        [40] = "sine_mode_changeover_thottle_level",
        [41] = "drag_brake_strength",
        [42] = "driving_brake_strength",
        [43] = "limits_temperature",
        [44] = "limits_current",
        [45] = "sine_mode_power",
        [46] = "input_type",
        [47] = "auto_advance",
        [176] = "can_can_node",
        [177] = "can_esc_index",
        [178] = "can_require_arming",
        [179] = "can_telem_rate",
        [180] = "can_require_zero_throttle",
        [181] = "can_filter_hz",
        [182] = "can_debug_rate",
        [183] = "can_term_enable",
    };

    /// <summary>Поля с именами по возрастанию offset.</summary>
    public static IReadOnlyList<(int Offset, string Name)> NamedFields { get; } =
        [.. Names.OrderBy(static p => p.Key).Select(static p => (p.Key, NamePrefix + p.Value))];

    /// <summary>
    /// Поля, которые эталон контролирует по умолчанию: настройки 5–47 без
    /// зарезервированных 15 и 16.
    /// </summary>
    public static IReadOnlyList<int> DefaultControlled { get; } =
        [.. Enumerable.Range(FirstSetting, LastSetting - FirstSetting + 1).Where(IsNamedSetting)];

    /// <summary>Имя поля для отметки и экрана: <c>ESC.motor_kv</c>, неизвестный offset — <c>ESC.byte&lt;N&gt;</c>.</summary>
    public static string FieldName(int offset) =>
        Names.TryGetValue(offset, out var name)
            ? NamePrefix + name
            : NamePrefix + "byte" + offset.ToString(CultureInfo.InvariantCulture);

    /// <summary>Настройка с именем в диапазоне 5–47 — контролируется по умолчанию.</summary>
    public static bool IsNamedSetting(int offset) =>
        offset is >= FirstSetting and <= LastSetting && Names.ContainsKey(offset);

    /// <summary>Offset допустим для раздела эталона: не версии и не служебные байты 0–4.</summary>
    public static bool IsControllable(int offset) => offset is >= FirstSetting and < Size;

    /// <summary>Версия прошивки в записи станции и тестера: <c>"2.18"</c>.</summary>
    public static string FormatVersion(int major, int minor) =>
        string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}");

    /// <summary>
    /// Разбирает <c>"major.minor"</c>. Пусто или не разбирается — <c>null</c>.
    /// </summary>
    public static (int Major, int Minor)? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var parts = text.Trim().Split('.');
        return parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            && major is >= 0 and <= 255 && minor is >= 0 and <= 255
            ? (major, minor)
            : null;
    }

    /// <summary>
    /// Версия <paramref name="actual"/> не ниже <paramref name="minimum"/>. Сравнение
    /// числовое: 2.9 ниже 2.18.
    /// </summary>
    public static bool IsAtLeast((int Major, int Minor) actual, (int Major, int Minor) minimum) =>
        actual.Major != minimum.Major ? actual.Major > minimum.Major : actual.Minor >= minimum.Minor;
}

/// <summary>Блок настроек AM32, прочитанный с регулятора.</summary>
public sealed class Am32EepromImage
{
    private readonly byte[] _bytes;

    private Am32EepromImage(byte[] bytes) => _bytes = bytes;

    /// <summary>Байты блока, копия.</summary>
    public byte[] ToArray() => (byte[])_bytes.Clone();

    public byte this[int offset] => _bytes[offset];

    /// <summary>Ревизия раскладки EEPROM (байт 1).</summary>
    public int EepromVersion => _bytes[Am32Eeprom.EepromVersionOffset];

    public int FirmwareMajor => _bytes[Am32Eeprom.FirmwareMajorOffset];

    public int FirmwareMinor => _bytes[Am32Eeprom.FirmwareMinorOffset];

    /// <summary>Версия прошивки регулятора: <c>"2.18"</c>.</summary>
    public string Firmware => Am32Eeprom.FormatVersion(FirmwareMajor, FirmwareMinor);

    /// <summary>Блок из ровно 192 байт.</summary>
    /// <exception cref="FormatException">Длина не 192.</exception>
    public static Am32EepromImage FromBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length != Am32Eeprom.Size)
        {
            throw new FormatException(string.Create(
                CultureInfo.InvariantCulture,
                $"Блок настроек AM32 — {Am32Eeprom.Size} байт, получено {bytes.Length}."));
        }

        return new Am32EepromImage((byte[])bytes.Clone());
    }

    /// <summary>Блок из hex-строки ответа <c>esc_read</c> (384 знака).</summary>
    /// <exception cref="FormatException">Не hex или длина не 192 байта.</exception>
    public static Am32EepromImage FromHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            throw new FormatException("Тестер не прислал блок настроек регулятора.");
        }

        return FromBytes(Convert.FromHexString(hex.Trim()));
    }
}

/// <summary>Контролируемое поле регулятора: offset в блоке и ожидаемое значение байта.</summary>
public readonly record struct EscField(int Offset, byte Value)
{
    public string Name => Am32Eeprom.FieldName(Offset);
}

/// <summary>
/// Раздел эталона «Регулятор AM32»: минимальная версия прошивки и контролируемые байты.
/// </summary>
/// <remarks>
/// <para>
/// Раздел есть, только если в нём есть хотя бы одно поле: тестеру уходит
/// <c>esc</c> = число полей, и 0 у него означает «раздела нет».
/// </para>
/// <para>
/// 🔴 Отпечаток эталона (<see cref="Fingerprint"/>) — контракт с прошивкой
/// тестера и с отметками в реестре: тестер его только хранит и пишет в
/// отметку, а станция по нему узнаёт, каким эталоном проверяли.
/// </para>
/// </remarks>
public sealed class EscReferenceSection
{
    /// <summary>Метка формата раздела в отпечатке.</summary>
    public const string FingerprintTag = "esc/1";

    private EscReferenceSection(string minFirmware, IReadOnlyList<EscField> fields)
    {
        MinFirmware = minFirmware;
        Fields = fields;
    }

    /// <summary>Минимальная версия AM32 <c>"major.minor"</c>; пусто — версию не проверять.</summary>
    public string MinFirmware { get; }

    /// <summary>Контролируемые поля по возрастанию offset, без повторов.</summary>
    public IReadOnlyList<EscField> Fields { get; }

    /// <summary>
    /// Собирает и проверяет раздел. Пустой список полей — раздела нет, <c>null</c>.
    /// </summary>
    /// <exception cref="ArgumentException">Версия не разбирается, offset вне 5–191 или повторяется.</exception>
    public static EscReferenceSection? Create(string? minFirmware, IEnumerable<EscField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        var version = minFirmware?.Trim() ?? string.Empty;
        if (version.Length > 0)
        {
            var parsed = Am32Eeprom.ParseVersion(version)
                ?? throw new ArgumentException(
                    $"Минимальная версия AM32 «{version}» не разбирается: нужна запись вида 2.18.", nameof(minFirmware));
            version = Am32Eeprom.FormatVersion(parsed.Major, parsed.Minor);
        }

        var list = fields.OrderBy(static f => f.Offset).ToArray();
        for (var i = 0; i < list.Length; i++)
        {
            if (!Am32Eeprom.IsControllable(list[i].Offset))
            {
                throw new ArgumentException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Байт {list[i].Offset} регулятора контролировать нельзя: допустимы {Am32Eeprom.FirstSetting}–{Am32Eeprom.Size - 1}."),
                    nameof(fields));
            }

            if (i > 0 && list[i].Offset == list[i - 1].Offset)
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"Байт {list[i].Offset} регулятора указан дважды."),
                    nameof(fields));
            }
        }

        return list.Length == 0 ? null : new EscReferenceSection(version, list);
    }

    /// <summary>Раздел из прочитанного блока: значения выбранных offset и версия.</summary>
    public static EscReferenceSection? FromImage(Am32EepromImage image, IEnumerable<int> offsets, string? minFirmware)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(offsets);
        return Create(minFirmware, offsets.Distinct().Select(o => new EscField(o, image[o])));
    }

    /// <summary>Строки <c>offset=value</c> по возрастанию offset — для отпечатка и для хранения.</summary>
    public string FieldsText() =>
        string.Join('\n', Fields.Select(static f => string.Create(CultureInfo.InvariantCulture, $"{f.Offset}={f.Value}")));

    /// <summary>
    /// Разбирает хранимые поля (<see cref="FieldsText"/>). Пусто — раздела нет.
    /// </summary>
    /// <exception cref="FormatException">Текст не разбирается — база или файл правились снаружи.</exception>
    public static EscReferenceSection? Parse(string? minFirmware, string? fieldsText)
    {
        if (string.IsNullOrWhiteSpace(fieldsText))
        {
            return null;
        }

        var fields = new List<EscField>();
        foreach (var raw in fieldsText.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0
                || !int.TryParse(line.AsSpan(0, eq), NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
                || !byte.TryParse(line.AsSpan(eq + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                throw new FormatException($"Поле регулятора «{line}» не разбирается: нужна запись offset=значение.");
            }

            fields.Add(new EscField(offset, value));
        }

        try
        {
            return Create(minFirmware, fields);
        }
        catch (ArgumentException ex)
        {
            throw new FormatException(ex.Message, ex);
        }
    }

    /// <summary>
    /// Отпечаток эталона для тестера и отметки (<c>referenceHash</c>).
    /// </summary>
    /// <remarks>
    /// Без раздела — <paramref name="paramHash"/> как есть: отпечатки всех
    /// прежних эталонов и отметки по ним не меняются. С разделом — SHA-256
    /// (строчный hex, как у хеша параметров) от
    /// <c>paramHash + "\nesc/1\n" + minFirmware + "\n" + строки offset=value</c>.
    /// </remarks>
    public static string Fingerprint(string paramHash, EscReferenceSection? section)
    {
        ArgumentNullException.ThrowIfNull(paramHash);
        if (section is null)
        {
            return paramHash;
        }

        var text = paramHash + "\n" + FingerprintTag + "\n" + section.MinFirmware + "\n" + section.FieldsText();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>Разделы равны по содержимому.</summary>
    public static bool SameContent(EscReferenceSection? a, EscReferenceSection? b) =>
        a is null || b is null
            ? a is null && b is null
            : a.MinFirmware == b.MinFirmware && a.Fields.SequenceEqual(b.Fields);
}
