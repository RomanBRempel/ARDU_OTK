using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ARDU_OTK.Services.Tester;

namespace ARDU_OTK.App.Tests;

/// <summary>
/// Чтение порта тестера: битые строки и пропавший порт не должны вешать запросы.
/// </summary>
public sealed class TesterLinkTests
{
    [Fact]
    public async Task Line_with_non_numeric_seq_is_skipped_and_reading_continues()
    {
        var port = new FakePort(request => [
            Frame("{\"seq\":\"x\",\"ok\":true}"),
            Frame("{\"seq\":" + request["seq"] + ",\"ok\":true,\"name\":\"T\"}"),
        ]);
        await using var link = TesterLink.Over(port, "FAKE");

        var response = await link.RequestAsync(new JsonObject { ["cmd"] = "hello" }, TimeSpan.FromSeconds(5), attempts: 1);

        Assert.Equal("T", response["name"]?.GetValue<string>());
    }

    [Fact]
    public async Task Non_boolean_ok_is_a_refusal_not_a_crash()
    {
        var port = new FakePort(request => [Frame("{\"seq\":" + request["seq"] + ",\"ok\":\"yes\"}")]);
        await using var link = TesterLink.Over(port, "FAKE");

        var ex = await Assert.ThrowsAsync<TesterException>(
            () => link.RequestAsync(new JsonObject { ["cmd"] = "status" }, TimeSpan.FromSeconds(5), attempts: 1));
        Assert.Contains("status", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Persistent_read_errors_stop_reader_and_fail_requests_fast()
    {
        var port = new FakePort(_ => []) { ReadError = new IOException("устройство отключено") };
        await using var link = TesterLink.Over(port, "FAKE");

        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TesterException>(
            () => link.RequestAsync(new JsonObject { ["cmd"] = "status" }, TimeSpan.FromSeconds(60), attempts: 1));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"запрос ждал {clock.Elapsed}");

        // Чтение остановилось на пределе, а не крутится по ошибке.
        await Task.Delay(200);
        Assert.Equal(TesterLink.MaxReadErrors, port.Reads);

        // Следующий запрос отказывает сразу, не дожидаясь таймаута.
        clock.Restart();
        await Assert.ThrowsAsync<TesterException>(
            () => link.RequestAsync(new JsonObject { ["cmd"] = "status" }, TimeSpan.FromSeconds(60), attempts: 1));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"запрос ждал {clock.Elapsed}");
    }

    private static string Frame(string json) => TesterFrame.Encode(json) + "\n";

    /// <summary>Порт тестера в памяти: на каждый записанный кадр отвечает строками из <c>respond</c>.</summary>
    private sealed class FakePort(Func<JsonObject, string[]> respond) : Stream
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private int _reads;

        public Exception? ReadError { get; init; }

        public int Reads => Volatile.Read(ref _reads);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            if (ReadError is not null)
            {
                throw ReadError;
            }

            var chunk = await _incoming.Reader.ReadAsync(cancellationToken);
            chunk.CopyTo(buffer);
            return chunk.Length;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var line = Encoding.UTF8.GetString(buffer.Span).TrimEnd('\n');
            if (TesterFrame.TryDecode(line) is { } json && JsonNode.Parse(json) is JsonObject request)
            {
                foreach (var answer in respond(request))
                {
                    _incoming.Writer.TryWrite(Encoding.UTF8.GetBytes(answer));
                }
            }

            return ValueTask.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
