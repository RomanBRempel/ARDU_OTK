using System;
using System.Collections.Generic;
using System.Globalization;
using ARDU_OTK.Shared.Erp;

namespace ARDU_OTK.Shared.Precheck;

/// <summary>
/// Режим тестера — что он делает с подключённым устройством. Выбирает слесарь
/// (мастер) в боте ERP или станция вручную; тестер хранит его у себя
/// (docs/esp32-tester-protocol.md, «Режим тестера»).
/// </summary>
public static class TesterModes
{
    /// <summary>Сверка и запись параметров полётника с эталоном — «борт к сдаче». По умолчанию.</summary>
    public const string Fc = "fc";

    /// <summary>Проверка и настройка регуляторов AM32 — отметки <see cref="PrecheckModes.Esc"/>.</summary>
    public const string Esc = "esc";

    /// <summary>Сервисная проверка GPS и компаса любого полётника — отметки <see cref="PrecheckModes.Service"/>.</summary>
    public const string Gps = "gps";

    public static IReadOnlyList<string> All { get; } = [Fc, Esc, Gps];

    public static bool IsKnown(string? mode) => mode is Fc or Esc or Gps;

    /// <summary>Как режим показывать: FC / ESC / GPS — так же он написан на OLED тестера.</summary>
    public static string Caption(string? mode) => mode switch
    {
        Fc => "FC",
        Esc => "ESC",
        Gps => "GPS",
        null or "" => "—",
        _ => mode,
    };
}

/// <summary>Откуда станция знает режим мастера.</summary>
public static class TesterModeSources
{
    /// <summary>Выбор слесаря в боте, забранный из ERP.</summary>
    public const string Erp = "erp";

    /// <summary>Выбран на этой станции, на экране «Тестеры ESP32».</summary>
    public const string Local = "local";
}

/// <summary>Режим, выбранный мастеру, и когда его выбрали.</summary>
/// <param name="SetAtUtc">Время выбора, UTC, с точностью до миллисекунды — как его хранит тестер.</param>
public sealed record TesterModeSetting(Guid MasterId, string Mode, DateTimeOffset SetAtUtc, string Source)
{
    public long SetAtUnixMs => SetAtUtc.ToUnixTimeMilliseconds();

    /// <summary>
    /// UTC с точностью до миллисекунды. ERP хранит время в микросекундах, станция
    /// и тестер — в миллисекундах: без усечения тот же выбор из ERP каждую минуту
    /// выглядел бы «новее» записанного.
    /// </summary>
    public static DateTimeOffset Normalize(DateTimeOffset value) =>
        DateTimeOffset.FromUnixTimeMilliseconds(value.ToUnixTimeMilliseconds());
}

/// <summary>
/// Правила режима тестера: чей выбор действует и когда станция шлёт режим тестеру.
/// </summary>
/// <remarks>
/// Действует последний выбор — из бота или со станции, по времени выбора. Тестер
/// хранит время своего режима, и станция шлёт режим, только если её выбор новее:
/// две станции с разными сведениями (одна забрала выбор из ERP, на другой выбрали
/// вручную) иначе перебрасывали бы тестер по кругу.
/// </remarks>
public static class TesterModeSync
{
    /// <summary>
    /// Выборы из ERP, которые новее записанных у станции. Запись с неизвестным
    /// режимом или неверным ключом мастера пропускается; мастер, которого нет в
    /// ответе ERP, не трогается.
    /// </summary>
    public static IReadOnlyList<TesterModeSetting> MergeFromErp(
        IReadOnlyDictionary<Guid, TesterModeSetting> current,
        IEnumerable<ErpTesterMode> incoming)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(incoming);

        var newest = new Dictionary<Guid, TesterModeSetting>();
        foreach (var item in incoming)
        {
            if (item is null
                || !Guid.TryParse(item.MasterId, out var master)
                || master == Guid.Empty
                || !TesterModes.IsKnown(item.Mode))
            {
                continue;
            }

            var setting = new TesterModeSetting(master, item.Mode, TesterModeSetting.Normalize(item.SetAt), TesterModeSources.Erp);
            if (current.TryGetValue(master, out var known) && setting.SetAtUtc <= known.SetAtUtc)
            {
                continue;
            }

            if (!newest.TryGetValue(master, out var other) || setting.SetAtUtc > other.SetAtUtc)
            {
                newest[master] = setting;
            }
        }

        return [.. newest.Values];
    }

    /// <summary>
    /// Режим, который надо послать тестеру; <c>null</c> — не слать.
    /// </summary>
    /// <param name="setting">Режим мастера тестера у станции; <c>null</c> — мастер без выбора или тестер не закреплён.</param>
    /// <param name="testerMode">Режим, который тестер сообщил о себе; <c>null</c> — прошивка без режимов.</param>
    /// <param name="testerSetAtUnixMs">Время его режима; 0 — не выбирался или у тестера сменился мастер.</param>
    public static string? ModeToDeliver(TesterModeSetting? setting, string? testerMode, long testerSetAtUnixMs)
    {
        if (setting is null || testerMode is null || !TesterModes.IsKnown(setting.Mode))
        {
            return null;
        }

        if (setting.Mode == testerMode || setting.SetAtUnixMs <= testerSetAtUnixMs)
        {
            return null;
        }

        return setting.Mode;
    }

    /// <summary>Ключ мастера тестера → <see cref="Guid"/>; не закреплён или ключ неверен — <c>null</c>.</summary>
    public static Guid? MasterKey(string? masterId) =>
        Guid.TryParse(masterId, CultureInfo.InvariantCulture, out var id) && id != Guid.Empty ? id : null;
}
