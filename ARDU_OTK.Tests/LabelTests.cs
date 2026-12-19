using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ARDU_OTK.Shared.Labels;

namespace ARDU_OTK.Tests;

/// <summary>Повторная печать ЕТ: клиент портала, адрес принтера, IPP и RAW.</summary>
public sealed class LabelTests
{
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7\n%label\n%%EOF");

    private sealed class FakeHandler(Func<HttpRequestMessage, byte[], HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }
        public byte[] LastBody { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            LastBody = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            return respond(request, LastBody);
        }
    }

    private static HttpResponseMessage PdfResponse(string? docId = "4711")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Pdf) };
        response.Content.Headers.ContentType = new("application/pdf");
        if (docId is not null)
        {
            response.Headers.Add("X-Document-Id", docId);
        }

        return response;
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static LabelReprintRequest Request() => new("UAV-7", "OTK-1", "ivanov", 42, "0034ABCD");

    // ── Портал ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Reprint_posts_run_with_station_token_and_returns_pdf()
    {
        var handler = new FakeHandler((_, _) => PdfResponse());
        var client = new LabelPortalClient(new HttpClient(handler), "https://rd.example.org", "rdagt_x");

        var result = await client.ReprintAsync(Request(), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(Pdf, result.Value!.Pdf);
        Assert.Equal("4711", result.Value.DocumentId);
        Assert.Equal("https://rd.example.org/api/otk/labels/reprint", handler.Last!.RequestUri!.ToString());
        Assert.Equal("rdagt_x", handler.Last.Headers.Authorization!.Parameter);
        using var body = JsonDocument.Parse(handler.LastBody);
        Assert.Equal("UAV-7", body.RootElement.GetProperty("serial_number").GetString());
        Assert.Equal("OTK-1", body.RootElement.GetProperty("station").GetString());
        Assert.Equal("ivanov", body.RootElement.GetProperty("operator").GetString());
        Assert.Equal(42, body.RootElement.GetProperty("run_id").GetInt64());
        Assert.Equal("0034ABCD", body.RootElement.GetProperty("board_uid").GetString());
    }

    [Fact]
    public async Task Label_not_issued_shows_portal_message()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.NotFound,
            """{"error":"label_not_issued","message":"Этикетка борта UAV-7 ещё не выдана."}"""));
        var client = new LabelPortalClient(new HttpClient(handler), "https://rd.example.org", "t");

        var result = await client.ReprintAsync(Request(), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("Этикетка борта UAV-7 ещё не выдана.", result.Error);
    }

    [Fact]
    public async Task Portal_without_endpoint_is_named_as_not_updated()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html/>") });
        var client = new LabelPortalClient(new HttpClient(handler), "https://rd.example.org", "t");

        var result = await client.ReprintAsync(Request(), CancellationToken.None);

        Assert.Contains("не обновлён", result.Error);
    }

    [Fact]
    public async Task Rejected_token_is_named()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.Unauthorized, """{"message":"x"}"""));
        var client = new LabelPortalClient(new HttpClient(handler), "https://rd.example.org", "t");

        var result = await client.ReprintAsync(Request(), CancellationToken.None);

        Assert.Contains("токен", result.Error);
    }

    [Fact]
    public async Task Non_pdf_body_is_refused()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, "{}"));
        var client = new LabelPortalClient(new HttpClient(handler), "https://rd.example.org", "t");

        var result = await client.ReprintAsync(Request(), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("не PDF", result.Error);
    }

    [Fact]
    public void Portal_address_must_be_https()
    {
        Assert.Throws<ArgumentException>(() => new LabelPortalClient(new HttpClient(), "http://rd.example.org", "t"));
    }

    // ── Адрес принтера ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("192.168.1.50", null, LabelPrinterProtocol.Ipp, 631)]
    [InlineData("192.168.1.50", null, LabelPrinterProtocol.Raw, 9100)]
    [InlineData(" label-1.local ", 8631, LabelPrinterProtocol.Ipp, 8631)]
    public void Printer_address_takes_ip_and_default_port(string host, int? port, LabelPrinterProtocol protocol, int expected)
    {
        var printer = LabelPrinterAddress.Parse(host, port, protocol, out var error);

        Assert.Null(error);
        Assert.Equal(host.Trim(), printer!.Host);
        Assert.Equal(expected, printer.Port);
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://192.168.1.50")]
    [InlineData("192.168.1.50/ipp")]
    [InlineData("bad host")]
    public void Printer_address_refuses_urls_and_garbage(string host)
    {
        Assert.Null(LabelPrinterAddress.Parse(host, null, LabelPrinterProtocol.Ipp, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Ipp_uris_point_at_the_standard_queue()
    {
        var printer = LabelPrinterAddress.Parse("10.0.0.5", null, LabelPrinterProtocol.Ipp, out _)!;

        Assert.Equal("http://10.0.0.5:631/ipp/print", printer.IppHttpUri.ToString());
        Assert.Equal("ipp://10.0.0.5:631/ipp/print", printer.IppPrinterUri);
    }

    // ── IPP ────────────────────────────────────────────────────────────────

    /// <summary>Ответ IPP: статус и атрибуты принтера.</summary>
    private static byte[] IppReply(ushort status, params (byte Tag, string Name, byte[] Value)[] attributes)
    {
        using var ms = new MemoryStream();
        ms.Write([1, 1, (byte)(status >> 8), (byte)status, 0, 0, 0, 1, 0x01]);
        foreach (var (tag, name, value) in attributes)
        {
            var n = Encoding.UTF8.GetBytes(name);
            ms.WriteByte(tag);
            ms.Write([(byte)(n.Length >> 8), (byte)n.Length]);
            ms.Write(n);
            ms.Write([(byte)(value.Length >> 8), (byte)value.Length]);
            ms.Write(value);
        }

        ms.WriteByte(0x03);
        return ms.ToArray();
    }

    private static byte[] Text(string s) => Encoding.UTF8.GetBytes(s);

    private static HttpResponseMessage Ipp(byte[] body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentType = new("application/ipp");
        return response;
    }

    [Fact]
    public async Task Print_job_carries_pdf_after_ipp_header()
    {
        var handler = new FakeHandler((_, _) => Ipp(IppReply(0x0000)));
        var printer = LabelPrinterAddress.Parse("10.0.0.5", null, LabelPrinterProtocol.Ipp, out _)!;

        var result = await new LabelPrinter(new HttpClient(handler)).PrintPdfAsync(printer, Pdf, "ET UAV-7", "ivanov", CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal("http://10.0.0.5:631/ipp/print", handler.Last!.RequestUri!.ToString());
        Assert.Equal("application/ipp", handler.Last.Content!.Headers.ContentType!.MediaType);
        var body = handler.LastBody;
        Assert.Equal(new byte[] { 1, 1, 0x00, 0x02 }, body[..4]); // IPP 1.1, Print-Job
        var text = Encoding.UTF8.GetString(body);
        Assert.Contains("ipp://10.0.0.5:631/ipp/print", text);
        Assert.Contains("application/pdf", text);
        Assert.Contains("ET UAV-7", text);
        Assert.Equal(Pdf, body[^Pdf.Length..]);
        Assert.Equal(0x03, body[^(Pdf.Length + 1)]); // end-of-attributes перед документом
    }

    [Fact]
    public async Task Printer_refusing_pdf_is_named()
    {
        var handler = new FakeHandler((_, _) => Ipp(IppReply(0x040A)));
        var printer = LabelPrinterAddress.Parse("10.0.0.5", null, LabelPrinterProtocol.Ipp, out _)!;

        var result = await new LabelPrinter(new HttpClient(handler)).PrintPdfAsync(printer, Pdf, "j", "u", CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("не понимает PDF", result.Error);
    }

    [Fact]
    public async Task Probe_reads_model_state_and_pdf_support()
    {
        var handler = new FakeHandler((_, _) => Ipp(IppReply(0x0000,
            (0x41, "printer-make-and-model", Text("Zebra ZD421")),
            (0x23, "printer-state", [0, 0, 0, 3]),
            (0x49, "document-format-supported", Text("application/octet-stream")),
            (0x49, string.Empty, Text("application/pdf")))));
        var printer = LabelPrinterAddress.Parse("10.0.0.5", null, LabelPrinterProtocol.Ipp, out _)!;

        var result = await new LabelPrinter(new HttpClient(handler)).ProbeAsync(printer, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal("Zebra ZD421", result.Value!.MakeAndModel);
        Assert.Equal("готов", result.Value.State);
        Assert.True(result.Value.AcceptsPdf);
        Assert.Equal(new byte[] { 1, 1, 0x00, 0x0B }, handler.LastBody[..4]); // Get-Printer-Attributes
    }

    [Fact]
    public async Task Probe_without_pdf_in_formats_says_so()
    {
        var handler = new FakeHandler((_, _) => Ipp(IppReply(0x0000,
            (0x49, "document-format-supported", Text("image/urf")))));
        var printer = LabelPrinterAddress.Parse("10.0.0.5", null, LabelPrinterProtocol.Ipp, out _)!;

        var result = await new LabelPrinter(new HttpClient(handler)).ProbeAsync(printer, CancellationToken.None);

        Assert.False(result.Value!.AcceptsPdf);
    }

    [Fact]
    public async Task Printer_without_ipp_queue_suggests_raw()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        var printer = LabelPrinterAddress.Parse("10.0.0.5", null, LabelPrinterProtocol.Ipp, out _)!;

        var result = await new LabelPrinter(new HttpClient(handler)).PrintPdfAsync(printer, Pdf, "j", "u", CancellationToken.None);

        Assert.Contains("RAW", result.Error);
    }

    [Fact]
    public void Truncated_ipp_reply_is_not_ipp()
    {
        Assert.Null(IppResponse.Parse([1, 1, 0]));
        Assert.Null(IppResponse.Parse([1, 1, 0, 0, 0, 0, 0, 1, 0x01, 0x41, 0, 50]));
    }

    // ── RAW ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Raw_sends_pdf_bytes_as_is()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var received = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync();
            using var ms = new MemoryStream();
            await peer.GetStream().CopyToAsync(ms);
            return ms.ToArray();
        });
        var printer = LabelPrinterAddress.Parse("127.0.0.1", port, LabelPrinterProtocol.Raw, out _)!;

        var result = await new LabelPrinter(new HttpClient()).PrintPdfAsync(printer, Pdf, "j", "u", CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(Pdf, await received.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Raw_to_closed_port_is_reported()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var printer = LabelPrinterAddress.Parse("127.0.0.1", port, LabelPrinterProtocol.Raw, out _)!;

        var result = await new LabelPrinter(new HttpClient()).PrintPdfAsync(printer, Pdf, "j", "u", CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("Нет связи", result.Error);
    }
}
