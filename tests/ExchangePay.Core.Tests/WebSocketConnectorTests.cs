using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

/// <summary>
/// The connector every push client opens its connection with, on top of the real <see cref="ClientWebSocket"/>.
/// What a push client sends once the connection is open is its login, so the connection is opened at the
/// address the client names and nowhere else. The other end of every connection of these tests is in memory,
/// not on a network.
/// </summary>
public sealed class WebSocketConnectorTests
{
    private const string Address = "ws://stream.invalid/private?token=per-connection";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// Where the connections of a test end: every connection the connector opens is kept with the host it
    /// was opened to and the request that came over it, and is served by what the test says.
    /// </summary>
    private sealed class PretendNetwork(Func<string, string, Stream, Task> serve)
    {
        private readonly List<(string Host, string Request)> _opened = [];

        public IReadOnlyList<(string Host, string Request)> Opened
        {
            get
            {
                lock (_opened)
                    return _opened.ToArray();
            }
        }

        public void Wire(SocketsHttpHandler transport)
        {
            // Whatever the machine of the test says about a proxy: the connection ends here.
            transport.UseProxy = false;
            transport.ConnectCallback = (context, cancellationToken) =>
            {
                var toServer = new Pipe();
                var toClient = new Pipe();
                var server = new Duplex(toServer.Reader.AsStream(), toClient.Writer.AsStream());
                _ = Task.Run(() => ServeAsync(context.DnsEndPoint.Host, server));
                return new ValueTask<Stream>(new Duplex(toClient.Reader.AsStream(), toServer.Writer.AsStream()));
            };
        }

        private async Task ServeAsync(string host, Stream connection)
        {
            await using (connection)
            {
                try
                {
                    var request = await ReadHeadAsync(connection);
                    lock (_opened)
                        _opened.Add((host, request));
                    await serve(host, request, connection);
                }
                catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidOperationException)
                {
                    // The other side went away: the test looks at what was kept.
                }
            }
        }

        private static async Task<string> ReadHeadAsync(Stream connection)
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                await connection.ReadExactlyAsync(one);
                head.Append((char)one[0]);
            }
            return head.ToString();
        }
    }

    private sealed class Duplex(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => write.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => write.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => read.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => read.ReadAsync(buffer, offset, count, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => write.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => write.WriteAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                read.Dispose();
                write.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private static Task AnswerAsync(Stream connection, string answer) =>
        connection.WriteAsync(Encoding.ASCII.GetBytes(answer)).AsTask();

    /// <summary>The answer of a server that accepts the connection the request asks for.</summary>
    private static string Accepted(string request)
    {
        var key = request.Split("\r\n").Single(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
            .Split(':', 2)[1].Trim();
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        return $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
    }

    /// <summary>A short text message the way a server sends one.</summary>
    private static byte[] Frame(string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        Assert.True(payload.Length < 126);
        return [0x81, (byte)payload.Length, .. payload];
    }

    /// <summary>Reads one short text message the way a client sends one: masked.</summary>
    private static async Task<string> ReadFrameAsync(Stream connection)
    {
        var head = new byte[2];
        await connection.ReadExactlyAsync(head);
        Assert.Equal(0x81, head[0]);
        Assert.Equal(0x80, head[1] & 0x80);
        var length = head[1] & 0x7F;
        Assert.True(length < 126);
        var mask = new byte[4];
        await connection.ReadExactlyAsync(mask);
        var payload = new byte[length];
        await connection.ReadExactlyAsync(payload);
        for (var i = 0; i < payload.Length; i++)
            payload[i] ^= mask[i % 4];
        return Encoding.UTF8.GetString(payload);
    }

    [Theory]
    [InlineData(301, "Moved Permanently")]
    [InlineData(302, "Found")]
    [InlineData(303, "See Other")]
    [InlineData(307, "Temporary Redirect")]
    [InlineData(308, "Permanent Redirect")]
    public async Task A_redirect_answered_to_the_opening_request_is_a_failed_connection_and_nothing_is_opened_where_it_points(int status, string reason)
    {
        // Whatever the redirect points to would take the connection: a login sent next would end there.
        var network = new PretendNetwork((host, request, connection) => AnswerAsync(connection, host == "stream.invalid"
            ? $"HTTP/1.1 {status} {reason}\r\nLocation: http://elsewhere.invalid/private\r\nContent-Length: 0\r\n\r\n"
            : Accepted(request)));
        var connector = new ClientWebSocketConnector(network.Wire);

        var failure = await Assert.ThrowsAsync<WebSocketException>(() => connector.OpenAsync(new Uri(Address), Cancel));

        var opened = Assert.Single(network.Opened);
        Assert.Equal("stream.invalid", opened.Host);
        Assert.StartsWith("GET /private?token=per-connection HTTP/1.1\r\n", opened.Request);
        // What the push client keeps as its last error says what was answered and names no address.
        Assert.Contains($"'{status}'", failure.Message);
        Assert.DoesNotContain("elsewhere", failure.ToString());
    }

    [Fact]
    public async Task A_connection_that_is_accepted_carries_messages_both_ways_and_nothing_an_earlier_answer_left()
    {
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var network = new PretendNetwork(async (_, request, connection) =>
        {
            await AnswerAsync(connection, Accepted(request).Replace("\r\n\r\n", "\r\nSet-Cookie: seen=before; Path=/\r\n\r\n"));
            await connection.WriteAsync(Frame("{\"event\":\"welcome\"}"));
            received.TrySetResult(await ReadFrameAsync(connection));
        });
        var connector = new ClientWebSocketConnector(network.Wire);

        await using (var channel = await connector.OpenAsync(new Uri(Address), Cancel))
        {
            Assert.Equal("{\"event\":\"welcome\"}", await channel.ReceiveAsync(Cancel));
            await channel.SendAsync("{\"op\":\"login\"}", Cancel);
            Assert.Equal("{\"op\":\"login\"}", await received.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel));
        }
        // The next connection is a request of its own: it carries nothing the answer to the first one set.
        await using (var next = await connector.OpenAsync(new Uri(Address), Cancel))
            Assert.Equal("{\"event\":\"welcome\"}", await next.ReceiveAsync(Cancel));

        Assert.Equal(["stream.invalid", "stream.invalid"], network.Opened.Select(o => o.Host));
        Assert.All(network.Opened, o =>
        {
            Assert.StartsWith("GET /private?token=per-connection HTTP/1.1\r\n", o.Request);
            Assert.DoesNotContain("cookie", o.Request, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task Only_an_encrypted_address_is_connected_to()
    {
        var network = new PretendNetwork((_, request, connection) => AnswerAsync(connection, Accepted(request)));
        var connector = new ClientWebSocketConnector(network.Wire);

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => connector.ConnectAsync(new Uri(Address), Cancel));

        Assert.StartsWith("Only wss addresses are allowed.", refused.Message);
        Assert.Empty(network.Opened);
    }
}
