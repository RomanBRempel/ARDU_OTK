using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ARDU_OTK.Shared.Labels;

/// <summary>Как станция говорит с принтером этикеток.</summary>
public enum LabelPrinterProtocol
{
    /// <summary>IPP по HTTP (порт 631): принтер отвечает, принял ли задание и понимает ли PDF.</summary>
    Ipp,

    /// <summary>Сырой поток на порт 9100: принтер сам должен уметь печатать PDF, ответа нет.</summary>
    Raw,
}

/// <summary>Принтер этикеток, привязанный к станции, — по IP.</summary>
public sealed record LabelPrinterAddress(string Host, int Port, LabelPrinterProtocol Protocol)
{
    public const int DefaultIppPort = 631;
    public const int DefaultRawPort = 9100;

    /// <summary>Путь очереди IPP по умолчанию (IPP Everywhere).</summary>
    public const string IppPath = "/ipp/print";

    public static int DefaultPort(LabelPrinterProtocol protocol) =>
        protocol == LabelPrinterProtocol.Raw ? DefaultRawPort : DefaultIppPort;

    /// <summary>
    /// Адрес из того, что ввёл человек: IP или имя хоста, без схемы и пути.
    /// </summary>
    /// <returns><c>null</c> — адрес неверен; текст ошибки — в <paramref name="error"/>.</returns>
    public static LabelPrinterAddress? Parse(string? host, int? port, LabelPrinterProtocol protocol, out string? error)
    {
        var text = (host ?? string.Empty).Trim();
        error = null;
        if (text.Length == 0)
        {
            error = "Не задан IP принтера.";
            return null;
        }

        if (text.Contains("://", StringComparison.Ordinal) || text.Contains('/') || text.Contains(' '))
        {
            error = "Укажите только IP или имя принтера, без http:// и пути, например 192.168.1.50.";
            return null;
        }

        if (Uri.CheckHostName(text) == UriHostNameType.Unknown)
        {
            error = $"«{text}» — не IP и не имя хоста.";
            return null;
        }

        var p = port ?? DefaultPort(protocol);
        if (p is < 1 or > 65535)
        {
            error = "Порт принтера — от 1 до 65535.";
            return null;
        }

        return new LabelPrinterAddress(text, p, protocol);
    }

    public Uri IppHttpUri => new UriBuilder(Uri.UriSchemeHttp, Host, Port, IppPath).Uri;

    public string IppPrinterUri => $"ipp://{HostForUri}:{Port.ToString(CultureInfo.InvariantCulture)}{IppPath}";

    private string HostForUri => Uri.CheckHostName(Host) == UriHostNameType.IPv6 ? $"[{Host}]" : Host;

    public override string ToString() =>
        $"{HostForUri}:{Port.ToString(CultureInfo.InvariantCulture)} ({(Protocol == LabelPrinterProtocol.Raw ? "RAW" : "IPP")})";
}

/// <summary>Что принтер рассказал о себе на проверке.</summary>
public sealed record LabelPrinterInfo(string? MakeAndModel, bool? AcceptsPdf, string? State);

/// <summary>Исход обращения к принтеру. Отказ — данные: станция не падает из‑за принтера.</summary>
public sealed record LabelPrinterResult<T>(T? Value, string? Error)
{
    public bool Ok => Error is null;

    public static LabelPrinterResult<T> Success(T value) => new(value, null);

    public static LabelPrinterResult<T> Fail(string error) => new(default, error);
}

/// <summary>
/// Отправка PDF этикетки на сетевой принтер по IP — без драйвера и очереди Windows.
/// </summary>
/// <remarks>
/// <para>
/// По умолчанию IPP: принтер отвечает статусом, поэтому оператор видит «принтер не
/// понимает PDF» или «нет бумаги», а не тишину. RAW 9100 — для принтеров без IPP:
/// принтер сам должен разбирать PDF, иначе он молча напечатает мусор или ничего.
/// </para>
/// <para>Ни один метод не бросает из‑за сети или принтера; отмена — единственное исключение наверх.</para>
/// </remarks>
public sealed class LabelPrinter
{
    private static readonly TimeSpan RawTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _http;

    public LabelPrinter(HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
    }

    /// <summary>Проверка принтера: отвечает ли, что за модель, принимает ли PDF.</summary>
    public async Task<LabelPrinterResult<LabelPrinterInfo>> ProbeAsync(LabelPrinterAddress printer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);
        if (printer.Protocol == LabelPrinterProtocol.Raw)
        {
            var reachable = await ConnectRawAsync(printer, null, ct).ConfigureAwait(false);
            return reachable.Ok
                ? LabelPrinterResult<LabelPrinterInfo>.Success(new LabelPrinterInfo(null, null, null))
                : LabelPrinterResult<LabelPrinterInfo>.Fail(reachable.Error!);
        }

        var request = IppMessage.GetPrinterAttributes(printer.IppPrinterUri, requestId: 1);
        var response = await SendIppAsync(printer, request, ct).ConfigureAwait(false);
        if (!response.Ok)
        {
            return LabelPrinterResult<LabelPrinterInfo>.Fail(response.Error!);
        }

        var ipp = response.Value!;
        if (!ipp.IsSuccess)
        {
            return LabelPrinterResult<LabelPrinterInfo>.Fail($"Принтер отказал: {IppMessage.Describe(ipp.StatusCode)}.");
        }

        var formats = ipp.Values("document-format-supported");
        return LabelPrinterResult<LabelPrinterInfo>.Success(new LabelPrinterInfo(
            ipp.First("printer-make-and-model"),
            formats.Count == 0 ? null : formats.Contains("application/pdf", StringComparer.OrdinalIgnoreCase),
            ipp.First("printer-state") switch
            {
                "3" => "готов",
                "4" => "печатает",
                "5" => "остановлен",
                null => null,
                var s => s,
            }));
    }

    /// <summary>Печатает PDF. Успех — принтер принял задание (IPP) или поток ушёл целиком (RAW).</summary>
    public async Task<LabelPrinterResult<bool>> PrintPdfAsync(
        LabelPrinterAddress printer, byte[] pdf, string jobName, string userName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);
        ArgumentNullException.ThrowIfNull(pdf);
        if (pdf.Length == 0)
        {
            return LabelPrinterResult<bool>.Fail("Пустой PDF — печатать нечего.");
        }

        if (printer.Protocol == LabelPrinterProtocol.Raw)
        {
            return await ConnectRawAsync(printer, pdf, ct).ConfigureAwait(false);
        }

        var request = IppMessage.PrintJob(printer.IppPrinterUri, requestId: 2, jobName, userName, pdf);
        var response = await SendIppAsync(printer, request, ct).ConfigureAwait(false);
        if (!response.Ok)
        {
            return LabelPrinterResult<bool>.Fail(response.Error!);
        }

        return response.Value!.IsSuccess
            ? LabelPrinterResult<bool>.Success(true)
            : LabelPrinterResult<bool>.Fail($"Принтер не принял этикетку: {IppMessage.Describe(response.Value!.StatusCode)}.");
    }

    private async Task<LabelPrinterResult<IppResponse>> SendIppAsync(LabelPrinterAddress printer, byte[] body, CancellationToken ct)
    {
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/ipp");
        using var request = new HttpRequestMessage(HttpMethod.Post, printer.IppHttpUri) { Content = content };
        try
        {
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return LabelPrinterResult<IppResponse>.Fail(response.StatusCode == HttpStatusCode.NotFound
                    ? $"Принтер {printer} не знает очередь {LabelPrinterAddress.IppPath}: он без IPP Everywhere — выберите RAW 9100."
                    : $"Принтер {printer} ответил HTTP {(int)response.StatusCode}.");
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var parsed = IppResponse.Parse(bytes);
            return parsed is null
                ? LabelPrinterResult<IppResponse>.Fail($"Принтер {printer} ответил не по IPP.")
                : LabelPrinterResult<IppResponse>.Success(parsed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return LabelPrinterResult<IppResponse>.Fail($"Нет связи с принтером {printer}: {ex.Message}");
        }
    }

    /// <summary>RAW: соединиться и (если есть данные) отправить их целиком.</summary>
    private static async Task<LabelPrinterResult<bool>> ConnectRawAsync(LabelPrinterAddress printer, byte[]? data, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RawTimeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(printer.Host, printer.Port, timeout.Token).ConfigureAwait(false);
            if (data is not null)
            {
                var stream = client.GetStream();
                await stream.WriteAsync(data, timeout.Token).ConfigureAwait(false);
                await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
                client.Client.Shutdown(SocketShutdown.Send);
            }

            return LabelPrinterResult<bool>.Success(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return LabelPrinterResult<bool>.Fail($"Принтер {printer} не ответил за {RawTimeout.TotalSeconds:0} с.");
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            return LabelPrinterResult<bool>.Fail($"Нет связи с принтером {printer}: {ex.Message}");
        }
    }
}

/// <summary>Сборка запросов IPP/1.1 (RFC 8010) — ровно то, что нужно для этикетки.</summary>
public static class IppMessage
{
    public const ushort OpPrintJob = 0x0002;
    public const ushort OpGetPrinterAttributes = 0x000B;

    private const byte TagOperation = 0x01;
    private const byte TagEnd = 0x03;
    private const byte ValueKeyword = 0x44;
    private const byte ValueUri = 0x45;
    private const byte ValueCharset = 0x47;
    private const byte ValueLanguage = 0x48;
    private const byte ValueMime = 0x49;
    private const byte ValueName = 0x42;

    public static byte[] GetPrinterAttributes(string printerUri, int requestId)
    {
        using var ms = new MemoryStream();
        WriteHeader(ms, OpGetPrinterAttributes, requestId, printerUri);
        WriteAttribute(ms, ValueKeyword, "requested-attributes", "printer-make-and-model");
        WriteAttribute(ms, ValueKeyword, string.Empty, "printer-state");
        WriteAttribute(ms, ValueKeyword, string.Empty, "document-format-supported");
        ms.WriteByte(TagEnd);
        return ms.ToArray();
    }

    public static byte[] PrintJob(string printerUri, int requestId, string jobName, string userName, byte[] pdf)
    {
        using var ms = new MemoryStream();
        WriteHeader(ms, OpPrintJob, requestId, printerUri);
        WriteAttribute(ms, ValueName, "requesting-user-name", Clip(userName, "ARDU_OTK"));
        WriteAttribute(ms, ValueName, "job-name", Clip(jobName, "label"));
        WriteAttribute(ms, ValueMime, "document-format", "application/pdf");
        ms.WriteByte(TagEnd);
        ms.Write(pdf);
        return ms.ToArray();
    }

    /// <summary>Статус IPP словами оператора.</summary>
    public static string Describe(ushort status) => status switch
    {
        0x0400 => "неверный запрос",
        0x0401 => "доступ запрещён",
        0x0403 => "нужна авторизация на принтере",
        0x0406 => "очередь не найдена",
        0x040A => "принтер не понимает PDF",
        0x040B => "не поддерживает параметры задания",
        0x0500 => "внутренняя ошибка принтера",
        0x0501 => "операция не поддерживается",
        0x0506 => "принтер не принимает задания",
        0x0507 => "принтер занят",
        _ => "код 0x" + status.ToString("X4", CultureInfo.InvariantCulture),
    };

    private static string Clip(string? value, string fallback)
    {
        var s = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        return s.Length <= 255 ? s : s[..255];
    }

    private static void WriteHeader(Stream s, ushort operation, int requestId, string printerUri)
    {
        s.WriteByte(1);
        s.WriteByte(1);
        WriteUInt16(s, operation);
        WriteUInt16(s, (ushort)((requestId >> 16) & 0xFFFF));
        WriteUInt16(s, (ushort)(requestId & 0xFFFF));
        s.WriteByte(TagOperation);
        WriteAttribute(s, ValueCharset, "attributes-charset", "utf-8");
        WriteAttribute(s, ValueLanguage, "attributes-natural-language", "en");
        WriteAttribute(s, ValueUri, "printer-uri", printerUri);
    }

    private static void WriteAttribute(Stream s, byte tag, string name, string value)
    {
        var n = Encoding.UTF8.GetBytes(name);
        var v = Encoding.UTF8.GetBytes(value);
        s.WriteByte(tag);
        WriteUInt16(s, (ushort)n.Length);
        s.Write(n);
        WriteUInt16(s, (ushort)v.Length);
        s.Write(v);
    }

    private static void WriteUInt16(Stream s, ushort value)
    {
        s.WriteByte((byte)(value >> 8));
        s.WriteByte((byte)value);
    }
}

/// <summary>Разобранный ответ IPP: статус и атрибуты как строки (целые — в десятичной записи).</summary>
public sealed class IppResponse
{
    private readonly Dictionary<string, List<string>> _attributes;

    private IppResponse(ushort status, Dictionary<string, List<string>> attributes)
    {
        StatusCode = status;
        _attributes = attributes;
    }

    public ushort StatusCode { get; }

    /// <summary>successful-ok и его варианты (0x0000–0x00FF).</summary>
    public bool IsSuccess => StatusCode <= 0x00FF;

    public IReadOnlyList<string> Values(string name) =>
        _attributes.TryGetValue(name, out var list) ? list : [];

    public string? First(string name) => Values(name) is { Count: > 0 } v ? v[0] : null;

    /// <returns><c>null</c> — это не ответ IPP.</returns>
    public static IppResponse? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 9)
        {
            return null;
        }

        var status = (ushort)((data[2] << 8) | data[3]);
        var attributes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? last = null;
        var i = 8;
        while (i < data.Length)
        {
            var tag = data[i++];
            if (tag == 0x03)
            {
                return new IppResponse(status, attributes);
            }

            if (tag < 0x10)
            {
                continue; // начало следующей группы атрибутов
            }

            if (i + 2 > data.Length)
            {
                return null;
            }

            var nameLength = (data[i] << 8) | data[i + 1];
            i += 2;
            if (i + nameLength + 2 > data.Length)
            {
                return null;
            }

            var name = nameLength == 0 ? last : Encoding.UTF8.GetString(data.Slice(i, nameLength));
            i += nameLength;
            var valueLength = (data[i] << 8) | data[i + 1];
            i += 2;
            if (i + valueLength > data.Length)
            {
                return null;
            }

            var value = data.Slice(i, valueLength);
            i += valueLength;
            if (name is null)
            {
                continue;
            }

            last = name;
            string? text = tag switch
            {
                0x21 or 0x23 when valueLength == 4 =>
                    ((value[0] << 24) | (value[1] << 16) | (value[2] << 8) | value[3]).ToString(CultureInfo.InvariantCulture),
                >= 0x41 and <= 0x49 => Encoding.UTF8.GetString(value),
                _ => null,
            };
            if (text is null)
            {
                continue;
            }

            if (!attributes.TryGetValue(name, out var list))
            {
                attributes[name] = list = [];
            }

            list.Add(text);
        }

        // Без end-of-attributes ответ оборван, но статус уже прочитан честно.
        return new IppResponse(status, attributes);
    }
}
