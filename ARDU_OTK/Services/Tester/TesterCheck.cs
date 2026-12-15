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
public sealed record TesterCheck(string Text, bool Bad, string Led = "")
{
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

        if (fc == "ARDUPILOT_OK")
        {
            var message = Str(check, "message");
            var phase = Str(check, "phase");
            bad = phase is "fail" or "error";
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

        return text.Length == 0 ? null : new TesterCheck(text, bad, led);
    }

    /// <summary>
    /// Сигнал индикатора словами. Коды и их смысл — таблица ledSignal в прошивке
    /// (docs/esp32-tester-protocol.md, «Индикатор»): у каждого сигнала одна причина.
    /// </summary>
    public static string LedName(string code) => code switch
    {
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
        _ => string.Empty,
    };

    private static string Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;

    private static int Int(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
}
