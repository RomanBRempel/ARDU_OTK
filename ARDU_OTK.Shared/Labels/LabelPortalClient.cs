using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ARDU_OTK.Shared.Erp;

namespace ARDU_OTK.Shared.Labels;

/// <summary>Что станция сообщает порталу о повторной печати: по ним портал пишет причину дубликата.</summary>
/// <param name="SerialNumber">Номер борта прогона — серийный номер экземпляра в портале.</param>
public sealed record LabelReprintRequest(
    [property: JsonPropertyName("serial_number")] string SerialNumber,
    [property: JsonPropertyName("station")] string Station,
    [property: JsonPropertyName("operator")] string Operator,
    [property: JsonPropertyName("run_id")] long RunId,
    [property: JsonPropertyName("board_uid")] string? BoardUid);

/// <summary>Дубликат ЕТ, выпущенный порталом: PDF и номер документа в журнале портала.</summary>
public sealed record LabelReprint(byte[] Pdf, string? DocumentId);

/// <summary>Исход обращения к порталу. Отказ — данные: станция не падает из‑за портала.</summary>
public sealed record LabelPortalResult(LabelReprint? Value, string? Error)
{
    public bool Ok => Error is null;
}

/// <summary>
/// Портал RD Control: дубликат выданной этикетки (ЕТ) экземпляра по номеру борта.
/// Вход — токен сервисного аккаунта станции в портале (<c>Authorization: Bearer</c>).
/// </summary>
/// <remarks>
/// Станция не печатает ЕТ мимо портала: каждый дубликат — строка журнала портала
/// с причиной, станцией и оператором (СВР-ІТ-03). Поэтому каждое обращение
/// выпускает новый дубликат, и повтор печати того же PDF после сбоя принтера
/// портал не трогает (см. LabelPrintService).
/// </remarks>
public sealed class LabelPortalClient
{
    public const string ReprintPath = "api/otk/labels/reprint";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly Uri _baseUrl;
    private readonly string _token;

    public LabelPortalClient(HttpClient http, string baseUrl, string token)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        // Те же правила адреса, что у ERP: токен станции не идёт открытым текстом.
        _baseUrl = ErpClient.NormalizeBaseUrl(baseUrl) ?? throw new ArgumentException("Адрес портала не задан или неверен.", nameof(baseUrl));
        _token = (token ?? string.Empty).Trim();
    }

    public async Task<LabelPortalResult> ReprintAsync(LabelReprintRequest body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUrl, ReprintPath))
        {
            Content = JsonContent.Create(body, options: Json),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/pdf"));

        try
        {
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var message = await ReadMessageAsync(response, ct).ConfigureAwait(false);
                return new LabelPortalResult(null, response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "Портал не принял токен станции (неверный, отозван или просрочен).",
                    HttpStatusCode.Forbidden => message ?? "У сервисного аккаунта станции нет права на дубликат этикетки.",
                    HttpStatusCode.NotFound when message is null => "Портал не знает печать этикеток со станции (не обновлён).",
                    _ => message ?? $"Портал ответил {(int)response.StatusCode}.",
                });
            }

            var type = response.Content.Headers.ContentType?.MediaType;
            if (!string.Equals(type, "application/pdf", StringComparison.OrdinalIgnoreCase))
            {
                return new LabelPortalResult(null, $"Портал вернул не PDF ({type ?? "без типа"}).");
            }

            var pdf = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (pdf.Length < 5 || pdf[0] != (byte)'%' || pdf[1] != (byte)'P' || pdf[2] != (byte)'D' || pdf[3] != (byte)'F')
            {
                return new LabelPortalResult(null, "Портал вернул повреждённый PDF.");
            }

            var docId = response.Headers.TryGetValues("X-Document-Id", out var ids) ? string.Join(",", ids) : null;
            return new LabelPortalResult(new LabelReprint(pdf, docId), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new LabelPortalResult(null, "Нет связи с порталом: " + ex.Message);
        }
    }

    /// <summary>Текст отказа: <c>{"message"}</c> (машинные ручки портала) или <c>{"detail"}</c> (FastAPI).</summary>
    private static async Task<string?> ReadMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var key in new[] { "message", "detail" })
            {
                if (doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s)
                {
                    return s;
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
