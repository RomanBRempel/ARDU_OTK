namespace ARDU_OTK.Shared.Precheck;

/// <summary>Кто выполнил предпроверку.</summary>
public static class PrecheckSources
{
    /// <summary>Тестер ESP32 у полётника.</summary>
    public const string Esp32 = "esp32";

    /// <summary>Станция ОТК по своему COM-порту.</summary>
    public const string Station = "station";
}

/// <summary>Исход предпроверки.</summary>
public static class PrecheckVerdicts
{
    public const string Pass = "pass";

    public const string Fail = "fail";
}

/// <summary>
/// Что проверяли. Без этого измерения любая годная отметка читалась бы как
/// «борт к сдаче», хотя сервисная проверка параметры не сверяет вовсе.
/// </summary>
public static class PrecheckModes
{
    /// <summary>Сверка параметров с эталоном — «борт к сдаче».</summary>
    public const string Params = "params";

    /// <summary>
    /// Сервисная проверка: к полётнику подключены GPS и компас и от них идут
    /// данные. Параметры не пишутся и не сверяются; эталона у отметки нет.
    /// </summary>
    public const string Service = "service";

    /// <summary>
    /// Проверка и настройка регуляторов AM32 (режим тестера ESC). UID — не борта,
    /// а <c>ESC-&lt;UID стенда&gt;</c>: с бортами и прогонами такие отметки не
    /// связываются. Итог — в вердикте, расхождения — в <see cref="PrecheckRecord.Detail"/>.
    /// Эталон отметки — не эталон борта, а редакция настроек регуляторов сети
    /// (<c>EscSettingsRecord</c>): <c>ReferenceId</c> — её ключ, <c>ReferenceHash</c> —
    /// отпечаток набора.
    /// </summary>
    public const string Esc = "esc";
}

/// <summary>
/// Отметка предпроверки борта: кто, когда, по какому эталону и с каким исходом
/// сверил плату с данным UID.
/// </summary>
/// <remarks>
/// <para>
/// 🔴 Запись неизменяема. Повторная проверка даёт новую запись, а не правку старой:
/// станции обмениваются отметками без ведущего, и слияние их наборов сводится к
/// объединению только потому, что записи никогда не меняются.
/// </para>
/// <para>
/// Подписывается то, что утверждает исполнитель проверки (см.
/// <see cref="PrecheckSignature.Canonical"/>). Поля, которые назначает принявшая
/// станция (<see cref="OriginNode"/>, <see cref="OriginSeq"/>, <see cref="ReceivedUtc"/>),
/// в подпись не входят.
/// </para>
/// </remarks>
/// <param name="Id">Ключ записи.</param>
/// <param name="BoardUid">UID платы, hex в верхнем регистре.</param>
/// <param name="Source"><see cref="PrecheckSources"/>.</param>
/// <param name="DeviceId">MAC тестера или ключ станции.</param>
/// <param name="ReferenceId">Ключ эталона: GUID эталона сети либо <c>local:N</c> для местного.</param>
/// <param name="ReferenceHash">Хеш параметров эталона — сверяли ровно с этим содержимым.</param>
/// <param name="Firmware">Прошивка борта, как он её назвал; пусто — не прислал.</param>
/// <param name="BoardType">Тип платы; пусто — неизвестен.</param>
/// <param name="Verdict"><see cref="PrecheckVerdicts"/>.</param>
/// <param name="Detail">Расхождения, JSON; для годного борта — пустой массив.</param>
/// <param name="CheckedUtc">Когда выполнена проверка.</param>
/// <param name="Signature">HMAC записи ключом предпроверки, base64; пусто — подписать было нечем.</param>
public sealed record PrecheckRecord(
    Guid Id,
    string BoardUid,
    string Source,
    string DeviceId,
    string ReferenceId,
    string ReferenceHash,
    string Firmware,
    string BoardType,
    string Verdict,
    string Detail,
    DateTimeOffset CheckedUtc,
    string Signature)
{
    /// <summary>Станция, первой принявшая запись.</summary>
    public string OriginNode { get; init; } = string.Empty;

    /// <summary>Номер записи у станции-источника; растёт без пропусков.</summary>
    public long OriginSeq { get; init; }

    /// <summary>Когда запись принята станцией-источником.</summary>
    public DateTimeOffset ReceivedUtc { get; init; }

    /// <summary>
    /// Мастер, за которым был закреплён тестер в момент проверки
    /// (<see cref="MasterRecord.Id"/>); пусто — не закреплён. Входит в подпись.
    /// </summary>
    public string MasterId { get; init; } = string.Empty;

    /// <summary>ФИО мастера на момент проверки: справочник потом могут поправить. Входит в подпись.</summary>
    public string MasterName { get; init; } = string.Empty;

    /// <summary>
    /// <see cref="PrecheckModes"/>. Отметки форматов <c>/1</c> и <c>/2</c> — всегда
    /// сверка параметров. Входит в подпись отметок формата <c>/3</c>.
    /// </summary>
    public string Mode { get; init; } = PrecheckModes.Params;

    /// <summary>Сервисная проверка: GPS подключён и шлёт данные; <c>null</c> — не проверялся.</summary>
    public bool? Gps { get; init; }

    /// <summary>Сервисная проверка: компас подключён и шлёт данные; <c>null</c> — не проверялся.</summary>
    public bool? Compass { get; init; }

    public bool IsService => Mode == PrecheckModes.Service;

    public bool IsEsc => Mode == PrecheckModes.Esc;

    public bool IsPass => Verdict == PrecheckVerdicts.Pass;

    public bool IsSigned => Signature.Length > 0;
}

/// <summary>Одно расхождение предпроверки — элемент <see cref="PrecheckRecord.Detail"/>.</summary>
/// <param name="Name">Имя параметра либо <c>@firmware</c> для прошивки.</param>
/// <param name="Kind">Вид расхождения: <c>differs</c>, <c>missing</c>, <c>extra</c>, <c>firmware</c>.</param>
/// <param name="Expected">Что ожидалось.</param>
/// <param name="Actual">Что на борту.</param>
public sealed record PrecheckMismatch(string Name, string Kind, string? Expected, string? Actual);
