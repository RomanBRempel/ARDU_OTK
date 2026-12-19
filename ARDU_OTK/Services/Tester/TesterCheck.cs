using System.Globalization;
using System.Text.Json.Nodes;

namespace ARDU_OTK.Services.Tester;

/// <summary>
/// Что тестер сейчас видит: состояние полётника и итог сверки — то же, что
/// значат его светодиод и OLED. Без этого красный индикатор на тестере в
/// цеху приходилось разгадывать по журналу.
/// </summary>
/// <param name="Text">Причина словами для оператора.</param>
/// <param name="Bad">Борт не годен или тестер его не видит.</param>
/// <param name="Led">Цвет индикатора тестера словами; пусто — прошивка цвет не сообщает.</param>
/// <param name="LedCode">Код сигнала из прошивки (<c>red_slow</c>, <c>magenta</c>…); пусто — не сообщает.</param>
public sealed record TesterCheck(string Text, bool Bad, string Led = "", string LedCode = "")
{
    /// <summary>Сигнал индикатора тестера: доли яркости R, G, B (0..4) и мигание.</summary>
    /// <remarks>
    /// 🔴 Копия таблицы <c>ledSignal</c> из прошивки (precheck.cpp) и частот мигания
    /// из <c>StatusDisplay::updateLeds</c>: медленно — 500 мс горит / 500 мс нет,
    /// часто — по 120 мс. Станция рисует индикатор так же, как он горит на тестере.
    /// </remarks>
    public static LedLook? Look(string code) => code switch
    {
        "red_slow" => new(4, 0, 0, LedBlink.Slow),
        "red" => new(4, 0, 0, LedBlink.Steady),
        "red_fast" => new(4, 0, 0, LedBlink.Fast),
        "white" => new(3, 3, 3, LedBlink.Steady),
        "white_slow" => new(3, 3, 3, LedBlink.Slow),
        "yellow_slow" => new(4, 4, 0, LedBlink.Slow),
        "blue" => new(0, 0, 4, LedBlink.Steady),
        "cyan_slow" => new(0, 4, 4, LedBlink.Slow),
        "cyan_fast" => new(0, 4, 4, LedBlink.Fast),
        "magenta" => new(4, 0, 4, LedBlink.Steady),
        "orange" => new(4, 1, 0, LedBlink.Steady),
        "green" => new(0, 4, 0, LedBlink.Steady),
        "yellow_fast" => new(4, 4, 0, LedBlink.Fast),
        "green_slow" => new(0, 4, 0, LedBlink.Slow),
        "magenta_slow" => new(4, 0, 4, LedBlink.Slow),
        "blue_slow" => new(0, 0, 4, LedBlink.Slow),
        "blue_fast" => new(0, 0, 4, LedBlink.Fast),
        _ => null,
    };

    /// <summary>Разбирает поле <c>check</c> из ответа <c>hello</c> или сигнала тестера; <c>null</c> — старая прошивка.</summary>
    public static TesterCheck? Parse(JsonNode? node)
    {
        if (node is not JsonObject check)
        {
            return null;
        }

        var fc = Str(check, "fc");
        // Полётник не виден — тоже красный: проверять нечего.
        var bad = fc.StartsWith("ERR_", System.StringComparison.Ordinal) || fc == "WAIT_USB";
        string text = fc switch
        {
            "WAIT_USB" => "полётник не подключён",
            "PROBING_MAVLINK" => "полётник подключён, ждём MAVLink",
            "ERR_NOT_CDC" => "к тестеру подключено не полётное устройство (нет порта CDC)",
            "ERR_NO_MAVLINK" => "полётник не отвечает по MAVLink — проверьте прошивку и кабель",
            "ERR_NOT_ARDUPILOT" => "на полётнике не ArduPilot",
            "ERR_LINK_LOST" => "связь с полётником потеряна",
            _ => string.Empty,
        };

        // Режим ESC: полётник тестер не проверяет, его состояние не причина сигнала.
        if (Str(check, "phase") == "esc_na")
        {
            bad = true;
            text = "режим ESC: в прошивке тестера нет функции регуляторов — обновите прошивку";
        }
        else if (Str(check, "mode") == "esc")
        {
            // Режим ESC: поля "fc" нет, полётник (если он есть) — только канал к регулятору.
            var phase = Str(check, "phase");
            var message = Str(check, "message");
            var via = Str(check, "via") switch { "fc" => " через полётник", "direct" => " напрямую", _ => string.Empty };
            var escFw = Str(check, "escFw") is { Length: > 0 } fw ? " AM32 " + fw : string.Empty;
            bad = phase is "esc_fail" or "esc_error";
            // Фаза — сводка по слотам стенда (до 8 регуляторов на сервисном полётнике):
            // pass — все проверенные годны, fail — среди них есть не годный.
            text = phase switch
            {
                "esc_connect" => "регулятор: подключаемся" + (message.Length > 0 ? ": " + message : string.Empty),
                "esc_wait" when message == "power?" => "регулятор: ни один слот не отвечает — подано ли питание регуляторов?",
                "esc_wait" => "регулятор: ждём — подключите регулятор и питание",
                "esc_check" => "регулятор" + escFw + via + ": идёт сверка",
                "esc_pass" => "регулятор" + escFw + via + ": проверенные годны",
                "esc_fail" => string.Create(CultureInfo.CurrentCulture, $"регулятор{escFw}{via}: есть не годный, расхождений в последнем {Int(check, "mismatches")}"),
                "esc_error" => "регулятор: проверка не выполнена" + (message.Length > 0 ? ": " + message : string.Empty),
                _ => "режим ESC",
            };
            text += EscSlots(check);
        }
        else if (fc == "ARDUPILOT_OK")
        {
            var message = Str(check, "message");
            var phase = Str(check, "phase");
            bad = phase is "fail" or "error" or "service_fail";
            text = phase switch
            {
                "no_reference" => "эталон не загружен — сверять не с чем",
                "wait_version" => "ждём UID платы",
                "reading" when Int(check, "fixed") > 0 => string.Create(
                    CultureInfo.CurrentCulture,
                    $"записал эталон в борт, перечитывает {Int(check, "received")}/{Int(check, "total")}"),
                "reading" => string.Create(
                    CultureInfo.CurrentCulture,
                    $"читает параметры {Int(check, "received")}/{Int(check, "total")}"),
                "pass" => "борт совпал с эталоном",
                "fail" => string.Create(CultureInfo.CurrentCulture, $"расхождений с эталоном: {Int(check, "mismatches")}"),
                "error" => "проверка не выполнена" + (message.Length > 0 ? ": " + message : string.Empty),
                "service_wait" => "сервис: ждём данные GPS и компаса" + Sensors(check),
                "service_pass" => "сервис: GPS и компас есть" + Sensors(check),
                "service_fail" => "сервис: нет данных" + Sensors(check),
                _ => "ArduPilot опознан",
            };
        }

        var led = LedName(Str(check, "led"));

        if (text.Length > 0 && Int(check, "fixed") is > 0 and var fixedCount)
        {
            text += string.Create(CultureInfo.CurrentCulture, $"; тестер записал из эталона: {fixedCount}");
        }

        if (text.Length > 0 && Int(check, "retries") is > 0 and var retries)
        {
            text += string.Create(CultureInfo.CurrentCulture, $"; сверка повторена после ошибки: {retries}");
        }

        // Потеря байт USB режет кадры MAVLink — частая причина «обрыва связи».
        if (text.Length > 0 && Int(check, "usbDropped") is > 0 and var dropped)
        {
            text += string.Create(CultureInfo.CurrentCulture, $"; потеряно байт USB: {dropped}");
        }

        if (text.Length > 0 && Int(check, "usbTxDropped") is > 0 and var txDropped)
        {
            text += string.Create(CultureInfo.CurrentCulture, $"; не отправлено полётнику: {txDropped}");
        }

        return text.Length == 0 ? null : new TesterCheck(text, bad, led, led.Length > 0 ? Str(check, "led") : string.Empty);
    }

    /// <summary>
    /// Сигнал индикатора словами. Коды и их смысл — таблица ledSignal в прошивке
    /// (docs/esp32-tester-protocol.md, «Индикатор»): у каждого сигнала одна причина.
    /// </summary>
    public static string LedName(string code) => code switch
    {
        "blue_fast" => "синий, мигает часто",
        "red_slow" => "красный, мигает медленно",
        "red" => "красный",
        "red_fast" => "красный, мигает часто",
        "white" => "белый",
        "white_slow" => "белый, мигает",
        "yellow_slow" => "жёлтый, мигает",
        "blue" => "синий",
        "cyan_slow" => "голубой, мигает",
        "cyan_fast" => "голубой, мигает часто",
        "magenta" => "пурпурный",
        "orange" => "оранжевый",
        "green" => "зелёный",
        "yellow_fast" => "жёлтый, мигает часто",
        "green_slow" => "зелёный, мигает",
        "magenta_slow" => "пурпурный, мигает",
        "blue_slow" => "синий, мигает",
        _ => string.Empty,
    };

    /// <summary>Итоги датчиков сервисной проверки: «· GPS ✓ · компас ✗»; поля нет — пусто.</summary>
    private static string Sensors(JsonObject check)
    {
        var text = string.Empty;
        if (check["gps"] is JsonValue g && g.TryGetValue<bool>(out var gps))
        {
            text += " · GPS " + (gps ? "✓" : "✗");
        }

        if (check["compass"] is JsonValue c && c.TryGetValue<bool>(out var compass))
        {
            text += " · компас " + (compass ? "✓" : "✗");
        }

        return text;
    }

    /// <summary>
    /// Слоты стенда регуляторов: «· слоты 1✓ 2✗ 4… · годен 5, не годен 1». Знаки
    /// прошивки — <c>esc::SlotTracker::glyph</c> (esc_slots.cpp); пустые слоты не
    /// называются. Старая прошивка поля <c>slots</c> не шлёт — пусто.
    /// </summary>
    private static string EscSlots(JsonObject check)
    {
        var slots = Str(check, "slots");
        if (slots.Length == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        for (var i = 0; i < slots.Length; i++)
        {
            var mark = slots[i] switch
            {
                '+' => "✓",
                'F' => "✗",
                '~' => "…",
                '.' => " ждёт",
                'S' => " образец",
                _ => null,
            };
            if (mark is not null)
            {
                parts.Add(string.Create(CultureInfo.CurrentCulture, $"{i + 1}{mark}"));
            }
        }

        var text = parts.Count > 0 ? " · слоты " + string.Join(" ", parts) : string.Empty;
        var ok = Int(check, "ok");
        var failed = Int(check, "failed");
        if (ok + failed > 0)
        {
            text += string.Create(CultureInfo.CurrentCulture, $" · годен {ok}, не годен {failed}");
        }

        return text;
    }

    private static string Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;

    private static int Int(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
}

/// <summary>Как мигает индикатор тестера.</summary>
public enum LedBlink
{
    Steady,
    Slow,
    Fast,
}

/// <summary>Сигнал индикатора: доли яркости каналов 0..4, как в прошивке.</summary>
public sealed record LedLook(byte R, byte G, byte B, LedBlink Blink)
{
    /// <summary>Горит ли индикатор в момент <paramref name="ms"/> — та же формула, что в прошивке.</summary>
    public bool IsOn(long ms) => Blink switch
    {
        LedBlink.Slow => ms % 1000 < 500,
        LedBlink.Fast => ms / 120 % 2 == 0,
        _ => true,
    };
}
