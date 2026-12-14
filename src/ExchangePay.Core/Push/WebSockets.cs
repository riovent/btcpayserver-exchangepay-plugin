using System.Net.WebSockets;
using System.Text;

namespace ExchangePay.Core.Push;

/// <summary>A text-message WebSocket, small enough to be faked in tests.</summary>
public interface IWebSocketChannel : IAsyncDisposable
{
    Task SendAsync(string message, CancellationToken cancellationToken);

    /// <summary>The next text message, or null when the other side closed the connection.</summary>
    Task<string?> ReceiveAsync(CancellationToken cancellationToken);
}

public interface IWebSocketConnector
{
    Task<IWebSocketChannel> ConnectAsync(Uri uri, CancellationToken cancellationToken);
}

/// <summary>The real thing, on top of <see cref="ClientWebSocket"/>.</summary>
public sealed class ClientWebSocketConnector : IWebSocketConnector
{
    private readonly Action<SocketsHttpHandler>? _wire;

    public ClientWebSocketConnector()
    {
    }

    /// <summary>For tests: <paramref name="wire"/> lets the connection end somewhere else than on the network.</summary>
    internal ClientWebSocketConnector(Action<SocketsHttpHandler> wire) => _wire = wire;

    public async Task<IWebSocketChannel> ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        if (uri.Scheme != Uri.UriSchemeWss)
            throw new ArgumentException("Only wss addresses are allowed.", nameof(uri));
        return await OpenAsync(uri, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the connection at the address given and nowhere else.
    /// <para>
    /// A WebSocket connection begins as an HTTP request, and the transport <see cref="ClientWebSocket"/>
    /// makes for that request when it is left to itself follows a redirect. What a push client sends once
    /// the connection is open is its login: the account's key and a signature, with some exchanges the
    /// passphrase itself. That goes to the address the push client names and never to one an answer names,
    /// the same as every other request to an exchange. A redirect is therefore a connection that failed,
    /// like any other answer that is not the upgrade, and the push client comes back to the address it
    /// names after its pause.
    /// </para>
    /// </summary>
    internal async Task<IWebSocketChannel> OpenAsync(Uri uri, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        try
        {
            // The transport serves this one request, the way the one ClientWebSocket makes itself does: it
            // keeps no connection and no cookie for a next one, and the open connection no longer needs it.
            var transport = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.Zero
            };
            _wire?.Invoke(transport);
            using var opening = new HttpMessageInvoker(transport, disposeHandler: true);
            await socket.ConnectAsync(uri, opening, cancellationToken).ConfigureAwait(false);
            return new Channel(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private sealed class Channel(ClientWebSocket socket) : IWebSocketChannel
    {
        private const int MaxMessageBytes = 4 * 1024 * 1024;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly byte[] _buffer = new byte[16 * 1024];

        public async Task SendAsync(string message, CancellationToken cancellationToken)
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task<string?> ReceiveAsync(CancellationToken cancellationToken)
        {
            using var message = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(_buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return null;
                message.Write(_buffer, 0, result.Count);
                if (message.Length > MaxMessageBytes)
                    throw new PushStreamException("The exchange sent a message that is too large.");
                if (result.EndOfMessage)
                    return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Closing politely is best effort.
            }
            socket.Dispose();
            _sendLock.Dispose();
        }
    }
}
