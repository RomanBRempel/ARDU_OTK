using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ARDU_OTK.Services.Tester;

/// <summary>
/// Команды тестеру по сети (docs/esp32-tester-protocol.md, «Управление по сети»).
/// </summary>
/// <remarks>
/// Тестер слушает TCP в цеховой сети, поэтому каждая команда подписана ключом
/// сети ОТК: HMAC-SHA256 от случайного числа соединения, которое тестер выдаёт
/// первой строкой, и текста команды. Номер команды в соединении только растёт —
/// перехваченную команду нельзя повторить. Ответы тестер подписывает тем же
/// ключом: станция не примет ответ поддельного тестера с тем же адресом.
/// </remarks>
public sealed class TesterNetLink : ITesterChannel
{
    /// <summary>TCP-порт команд тестера (<c>OtkRemote::kPort</c> в прошивке).</summary>
    public const int ControlPort = 47822;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly StreamReader _reader;
    private readonly byte[] _key;
    private readonly string _nonce;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _seq;

    private TesterNetLink(TcpClient client, NetworkStream stream, StreamReader reader, byte[] key, string nonce, IPEndPoint endpoint)
    {
        _client = client;
        _stream = stream;
        _reader = reader;
        _key = key;
        _nonce = nonce;
        Where = endpoint.Address.ToString();
    }

    /// <summary>По сети журнала тестера нет: событие не приходит.</summary>
    public event EventHandler<string>? LogLine
    {
        add { }
        remove { }
    }

    public string Where { get; }

    /// <summary>Подключается к тестеру.</summary>
    /// <param name="expectedMac">MAC тестера: по адресу мог оказаться другой (DHCP выдал адрес заново).</param>
    /// <exception cref="TesterException">Тестер недоступен или это не тот тестер.</exception>
    public static async Task<TesterNetLink> OpenAsync(IPEndPoint endpoint, byte[] key, string? expectedMac, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(key);

        var client = new TcpClient { NoDelay = true };
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connect.CancelAfter(ConnectTimeout);
                try
                {
                    await client.ConnectAsync(endpoint, connect.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TesterException($"Тестер {endpoint.Address} не отвечает в сети.");
                }
            }

            var stream = client.GetStream();
            var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, 4096, leaveOpen: true);
            var hello = await ReadLineAsync(reader, DefaultTimeout, ct).ConfigureAwait(false);
            if (JsonNode.Parse(hello) is not JsonObject greeting
                || greeting["nonce"]?.GetValue<string>() is not { Length: 32 } nonce)
            {
                throw new TesterException($"По адресу {endpoint.Address} отвечает не тестер ARDU_OTK.");
            }

            var mac = greeting["mac"]?.GetValue<string>() ?? string.Empty;
            if (expectedMac is { Length: > 0 } && !string.Equals(mac, expectedMac, StringComparison.OrdinalIgnoreCase))
            {
                throw new TesterException(
                    $"По адресу {endpoint.Address} теперь другой тестер ({mac}). Дождитесь, пока тестер {expectedMac} снова появится в списке.");
            }

            return new TesterNetLink(client, stream, reader, key, nonce, endpoint);
        }
        catch (Exception ex) when (ex is SocketException or IOException or JsonException)
        {
            client.Dispose();
            throw new TesterException($"Тестер {endpoint.Address} недоступен: {ex.Message}", ex);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Подпись команды или ответа: HMAC(ключ, число соединения + метка + json).</summary>
    public static string Sign(byte[] key, string nonce, bool reply, string json)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(nonce);
        ArgumentNullException.ThrowIfNull(json);
        var data = Encoding.UTF8.GetBytes(nonce + (reply ? "\nr\n" : "\n") + json);
        return Convert.ToHexString(HMACSHA256.HashData(key, data));
    }

    /// <remarks>
    /// Повторов нет: в TCP кадр не теряется, а молчание значит, что соединение
    /// оборвалось, — повтор по нему не дойдёт.
    /// </remarks>
    public async Task<JsonObject> RequestAsync(
        JsonObject request,
        TimeSpan? timeout = null,
        int attempts = 3,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cmd = request["cmd"]?.GetValue<string>() ?? "?";
            var seq = ++_seq;
            request["seq"] = seq;
            var json = request.ToJsonString();
            var line = json + "*" + Sign(_key, _nonce, reply: false, json) + "\n";

            string answer;
            try
            {
                await _stream.WriteAsync(Encoding.UTF8.GetBytes(line), ct).ConfigureAwait(false);
                answer = await ReadLineAsync(_reader, timeout ?? DefaultTimeout, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                throw new TesterException($"Связь с тестером {Where} оборвалась на {cmd}. Если это первая команда — у тестера другой ключ сети: настройте его по USB.", ex);
            }

            var star = answer.LastIndexOf('*');
            if (star < 0
                || !CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(answer[(star + 1)..].ToUpperInvariant()),
                    Encoding.ASCII.GetBytes(Sign(_key, _nonce, reply: true, answer[..star]))))
            {
                throw new TesterException($"Ответ тестера {Where} не подписан ключом этой сети ОТК.");
            }

            if (JsonNode.Parse(answer[..star]) is not JsonObject response
                || response["seq"]?.GetValue<long>() != seq)
            {
                throw new TesterException($"Тестер {Where} ответил не на ту команду.");
            }

            if (response["ok"]?.GetValue<bool>() != true)
            {
                throw new TesterException(
                    response["error"]?.GetValue<string>() is { Length: > 0 } error ? error : $"Тестер отклонил команду {cmd}.");
            }

            return response;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<string> ReadLineAsync(StreamReader reader, TimeSpan timeout, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(timeout);
        try
        {
            return await reader.ReadLineAsync(wait.Token).ConfigureAwait(false)
                ?? throw new IOException("тестер закрыл соединение");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException(string.Create(CultureInfo.InvariantCulture, $"нет ответа {timeout.TotalSeconds:0} с"));
        }
    }

    public ValueTask DisposeAsync()
    {
        _reader.Dispose();
        _stream.Dispose();
        _client.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
