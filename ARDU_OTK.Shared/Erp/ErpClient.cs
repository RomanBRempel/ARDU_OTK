using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ARDU_OTK.Shared.Erp;

/// <summary>Исход обращения к ERP. Отказ — данные, а не исключение: станция не должна падать из‑за ERP.</summary>
public sealed record ErpCallResult<T>(T? Value, string? Error, bool Unauthorized = false, HttpStatusCode? Status = null)
{
    public bool Ok => Error is null;

    public static ErpCallResult<T> Success(T value) => new(value, null);

    public static ErpCallResult<T> Fail(string error, bool unauthorized = false, HttpStatusCode? status = null) =>
        new(default, error, unauthorized, status);
}

/// <summary>
/// Клиент API журнала ОТК в Strigon ERP. Вход — токен станции
/// (<c>Authorization: Bearer</c>), выданный администратором ERP.
/// </summary>
/// <remarks>
/// Ни один метод не бросает из‑за сети, таймаута или ответа ERP: всё это
/// возвращается в <see cref="ErpCallResult{T}"/>. Отмена (<paramref name="ct"/>) —
/// единственное исключение, которое уходит наверх.
/// </remarks>
public sealed class ErpClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly Uri _baseUrl;
    private readonly string _token;

    public ErpClient(HttpClient http, string baseUrl, string token)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        _baseUrl = NormalizeBaseUrl(baseUrl) ?? throw new ArgumentException("Адрес ERP не задан или неверен.", nameof(baseUrl));
        _token = (token ?? string.Empty).Trim();
    }

    /// <summary>Адрес ERP → базовый URI со слешем в конце; <c>null</c> — адрес неверен.</summary>
    /// <remarks>Только https, кроме localhost: токен станции не должен идти открытым текстом.</remarks>
    public static Uri? NormalizeBaseUrl(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0 || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var secure = uri.Scheme == Uri.UriSchemeHttps
            || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
        if (!secure)
        {
            return null;
        }

        var builder = new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty };
        if (!builder.Path.EndsWith('/'))
        {
            builder.Path += "/";
        }

        return builder.Uri;
    }

    public Task<ErpCallResult<ErpIngestResult>> SendRunsAsync(IReadOnlyList<ErpRun> runs, CancellationToken ct) =>
        PostAsync<ErpIngestResult>(ErpProtocol.RunsPath, new { runs }, ct);

    public Task<ErpCallResult<ErpIngestResult>> SendPrechecksAsync(IReadOnlyList<ErpPrecheck> prechecks, CancellationToken ct) =>
        PostAsync<ErpIngestResult>(ErpProtocol.PrechecksPath, new { prechecks }, ct);

    public Task<ErpCallResult<ErpTestersResult>> SendTestersAsync(IReadOnlyList<ErpTesterReport> testers, CancellationToken ct) =>
        PostAsync<ErpTestersResult>(ErpProtocol.TestersPath, new { testers }, ct);

    public Task<ErpCallResult<IReadOnlyList<ErpFitter>>> GetFittersAsync(CancellationToken ct) =>
        GetListAsync<ErpFitter>(ErpProtocol.FittersPath, ct);

    /// <summary>
    /// Новый токен тестера для отправки отметок напрямую. Прежний токен этого
    /// тестера перестаёт действовать. Тестер, отключённый в ERP, токена не получает.
    /// </summary>
    public Task<ErpCallResult<ErpTesterToken>> IssueTesterTokenAsync(string deviceId, string? name, CancellationToken ct) =>
        PostAsync<ErpTesterToken>(ErpProtocol.TesterTokenPath, new { device_id = deviceId, name }, ct);

    /// <summary>
    /// Ещё одна этикетка борта этого прогона на принтере ОТК. 409 — прогон ещё не дошёл до ERP.
    /// </summary>
    public Task<ErpCallResult<ErpLabelRequest>> RequestLabelAsync(long stationRunId, CancellationToken ct) =>
        PostAsync<ErpLabelRequest>(ErpProtocol.LabelPath, new { station_run_id = stationRunId }, ct);

    /// <summary>Режимы тестеров, выбранные слесарями в боте. Слесаря без выбора в списке нет.</summary>
    public Task<ErpCallResult<IReadOnlyList<ErpTesterMode>>> GetTesterModesAsync(CancellationToken ct) =>
        GetListAsync<ErpTesterMode>(ErpProtocol.TesterModesPath, ct);

    private async Task<ErpCallResult<IReadOnlyList<T>>> GetListAsync<T>(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUrl, path));
        var result = await SendAsync<List<T>>(request, ct).ConfigureAwait(false);
        return result.Ok
            ? ErpCallResult<IReadOnlyList<T>>.Success(result.Value ?? [])
            : ErpCallResult<IReadOnlyList<T>>.Fail(result.Error!, result.Unauthorized);
    }

    private async Task<ErpCallResult<T>> PostAsync<T>(string path, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUrl, path))
        {
            Content = JsonContent.Create(body, options: Json),
        };
        return await SendAsync<T>(request, ct).ConfigureAwait(false);
    }

    private async Task<ErpCallResult<T>> SendAsync<T>(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        try
        {
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                return ErpCallResult<T>.Fail("ERP не принял токен станции (неверный или отключён).", unauthorized: true, response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                var detail = await ReadDetailAsync(response, ct).ConfigureAwait(false);
                return ErpCallResult<T>.Fail($"ERP ответил {(int)response.StatusCode}{(detail is null ? string.Empty : ": " + detail)}", status: response.StatusCode);
            }

            var value = await response.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false);
            return value is null
                ? ErpCallResult<T>.Fail("ERP вернул пустой ответ.")
                : ErpCallResult<T>.Success(value);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            return ErpCallResult<T>.Fail("Нет связи с ERP: " + ex.Message);
        }
    }

    private static async Task<string?> ReadDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("detail", out var d) ? d.ToString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
