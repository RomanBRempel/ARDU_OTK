using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Ports;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ARDU_OTK.Services.Tester;

/// <summary>Тестер ответил отказом либо не ответил.</summary>
public sealed class TesterException : Exception
{
    public TesterException(string message)
        : base(message)
    {
    }

    public TesterException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// Канал связи с тестером ESP32 по COM-порту: кадры протокола и журнал тестера в одном потоке.
/// </summary>
/// <remarks>
/// <para>
/// Один запрос в полёте: тестер обрабатывает команды по одной, и очередь на
/// стороне станции только прятала бы, какой ответ к какому запросу относится.
/// </para>
/// <para>
/// 🔴 Линии DTR и RTS держатся снятыми. На DevKit они заведены на сброс и на
/// выбор загрузчика: поднятые при открытии порта, они перезагружали бы тестер
/// или уводили его в режим прошивки ПЗУ.
/// </para>
/// </remarks>
/// <summary>Канал команд тестера: кабель (<see cref="TesterLink"/>) или сеть (<see cref="TesterNetLink"/>).</summary>
public interface ITesterChannel : IAsyncDisposable
{
    /// <summary>Строка журнала тестера (не ответ протокола). Приходит из фонового потока.</summary>
    event EventHandler<string>? LogLine;

    /// <summary>Где тестер: «COM17» или «192.168.1.40».</summary>
    string Where { get; }

    /// <summary>Отправляет команду и ждёт ответ. Отказ тестера — <see cref="TesterException"/>.</summary>
    Task<JsonObject> RequestAsync(JsonObject request, TimeSpan? timeout = null, int attempts = 3, CancellationToken ct = default);
}

public sealed class TesterLink : ITesterChannel
{
    public const int BaudRate = 115200;

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

    private readonly SerialPort _port;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Task _reader;
    private long _seq;

    private TesterLink(SerialPort port)
    {
        _port = port;
        _reader = Task.Run(ReadLoopAsync);
    }

    /// <summary>Строка журнала тестера (не кадр протокола). Приходит из фонового потока.</summary>
    public event EventHandler<string>? LogLine;

    public string PortName => _port.PortName;

    public string Where => _port.PortName;

    /// <summary>Открывает порт тестера.</summary>
    /// <exception cref="TesterException">Порт не открылся.</exception>
    public static TesterLink Open(string portName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);

        var port = new SerialPort(portName, BaudRate, Parity.None, 8, StopBits.One)
        {
            DtrEnable = false,
            RtsEnable = false,
            Encoding = new UTF8Encoding(false),
            NewLine = "\n",
            ReadTimeout = 500,
            WriteTimeout = 2000,
        };

        try
        {
            port.Open();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            port.Dispose();
            throw new TesterException($"Порт {portName} не открылся: {ex.Message}", ex);
        }

        return new TesterLink(port);
    }

    /// <summary>
    /// Отправляет команду и ждёт ответ с тем же <c>seq</c>. Отказ тестера — исключение.
    /// </summary>
    /// <param name="request">Поля команды, включая <c>cmd</c>; <c>seq</c> ставится здесь.</param>
    /// <param name="timeout">Таймаут одной попытки; <c>null</c> — 3 с.</param>
    /// <param name="attempts">Сколько раз повторить по таймауту (потерянный или битый кадр).</param>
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
            for (var attempt = 1; ; attempt++)
            {
                var seq = Interlocked.Increment(ref _seq);
                request["seq"] = seq;
                var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending[seq] = tcs;

                try
                {
                    var line = TesterFrame.Encode(request.ToJsonString()) + "\n";
                    var bytes = Encoding.UTF8.GetBytes(line);
                    await _port.BaseStream.WriteAsync(bytes, ct).ConfigureAwait(false);
                    await _port.BaseStream.FlushAsync(ct).ConfigureAwait(false);

                    var response = await tcs.Task.WaitAsync(timeout ?? DefaultTimeout, ct).ConfigureAwait(false);
                    if (response["ok"]?.GetValue<bool>() != true)
                    {
                        throw new TesterException(
                            response["error"]?.GetValue<string>() is { Length: > 0 } error
                                ? error
                                : $"Тестер отклонил команду {cmd}.");
                    }

                    return response;
                }
                catch (TimeoutException) when (attempt < attempts)
                {
                    // Кадр потерян или повреждён: повтор с новым seq.
                }
                catch (TimeoutException ex) when (cmd == "hello")
                {
                    // Самый частый случай на новом тестере: плата жива и пишет
                    // журнал, но прошивка на ней не знает протокола станции.
                    throw new TesterException(
                        "Тестер не отвечает по протоколу ARDU_OTK. Если в журнале ниже он пишет о себе — "
                      + "на нём другая прошивка: нажмите «Обновить прошивку». Если журнал пуст — проверьте "
                      + "порт (разъём UART на плате) и питание тестера.",
                        ex);
                }
                catch (TimeoutException ex)
                {
                    throw new TesterException($"Тестер не ответил на {cmd}. Проверьте порт и питание тестера.", ex);
                }
                catch (IOException ex)
                {
                    throw new TesterException($"Порт {PortName} недоступен: {ex.Message}", ex);
                }
                finally
                {
                    _pending.TryRemove(seq, out _);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        var buffer = new byte[4096];
        var line = new MemoryStream();
        var ct = _stop.Token;

        while (!ct.IsCancellationRequested)
        {
            int read;
            try
            {
                read = await _port.BaseStream.ReadAsync(buffer, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
            {
                if (!_port.IsOpen)
                {
                    return;
                }

                continue;
            }

            if (read == 0)
            {
                continue;
            }

            for (var i = 0; i < read; i++)
            {
                var b = buffer[i];
                if (b == (byte)'\n')
                {
                    HandleLine(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r'));
                    line.SetLength(0);
                }
                else if (line.Length < 64 * 1024)
                {
                    line.WriteByte(b);
                }
            }
        }
    }

    private void HandleLine(string text)
    {
        if (TesterFrame.TryDecode(text) is not { } json)
        {
            if (text.Length > 0 && !text.StartsWith(TesterFrame.Prefix, StringComparison.Ordinal))
            {
                LogLine?.Invoke(this, text);
            }

            return;
        }

        JsonObject? response;
        try
        {
            response = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }

        if (response?["seq"]?.GetValue<long>() is { } seq && _pending.TryRemove(seq, out var tcs))
        {
            tcs.TrySetResult(response);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            _port.Close();
        }
        catch (IOException)
        {
            // Порт уже пропал (тестер выдернули).
        }

        try
        {
            await _reader.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Чтение завершается закрытием порта; его исход здесь не важен.
        }

        _port.Dispose();
        _stop.Dispose();
        _gate.Dispose();
    }
}
