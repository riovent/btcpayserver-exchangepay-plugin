namespace ExchangePay.Core.Push;

/// <summary>
/// The part every exchange's private stream has in common: connect, log in, subscribe, keep alive,
/// notice a dead connection and come back with growing pauses.
/// </summary>
/// <param name="credentials">The account's key. It is used here for one thing only: to keep it out of <see cref="LastError"/>.</param>
public abstract class WebSocketPushClient(IWebSocketConnector connector, TimeProvider time, ExchangeCredentials credentials) : IDepositPushClient
{
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(1);

    // A client names one value per connection, so this covers the connection of now and the few before it.
    private const int RememberedSecrets = 8;

    // What Secret() named last, the newest at the end. It is not forgotten when its connection ends: a
    // token can outlive the connection it was fetched for.
    private readonly List<string> _connectionSecrets = [];

    protected TimeProvider Time { get; } = time;

    public bool IsConnected { get; private set; }

    /// <summary>
    /// The last connection problem, safe to log and to show as it is: the words of the exchange or of this
    /// library without the account's key and without what <see cref="Secret"/> named, on one line and of a
    /// sane length. Of an exception that the framework or the caller's code threw only the kind is told.
    /// </summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Names a value that belongs to the connection being opened and is as good as a key while it lives: the
    /// signature of the sign-in, a token, a listen key. Whatever <see cref="LastError"/> says about this
    /// connection or one of the next, the value is not in it: the last few values stay named after their
    /// connection ended. Returns the value, so that it can be named where it is made.
    /// </summary>
    protected string Secret(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_connectionSecrets)
        {
            _connectionSecrets.Remove(value);
            _connectionSecrets.Add(value);
            if (_connectionSecrets.Count > RememberedSecrets)
                _connectionSecrets.RemoveAt(0);
        }
        return value;
    }

    /// <summary>Address to connect to. May call the exchange first (some hand out a token per connection).</summary>
    protected abstract Task<Uri> GetUriAsync(CancellationToken cancellationToken);

    /// <summary>Logs in and subscribes. The stream counts as connected when this returns.</summary>
    protected abstract Task OnOpenAsync(IWebSocketChannel channel, CancellationToken cancellationToken);

    /// <summary>
    /// Handles one message. Answers the exchange's own pings through <paramref name="channel"/> and returns
    /// a hint for every message that may mean a deposit. Throw to drop the connection and reconnect: a
    /// <see cref="PushStreamException"/> to say why in <see cref="LastError"/>; the text of any other
    /// exception but the exchange's own answer is not passed on.
    /// </summary>
    protected abstract ValueTask<IReadOnlyList<DepositHint>> OnMessageAsync(string message, IWebSocketChannel channel, CancellationToken cancellationToken);

    /// <summary>Message to send every <see cref="PingInterval"/>. Null when the exchange needs none.</summary>
    protected virtual string? PingMessage => null;
    protected virtual TimeSpan PingInterval => TimeSpan.FromSeconds(20);

    /// <summary>The connection is replaced when nothing at all arrived for this long.</summary>
    protected virtual TimeSpan SilenceTimeout => TimeSpan.FromSeconds(90);

    /// <summary>The connection is replaced after this long, before the exchange cuts it.</summary>
    protected virtual TimeSpan MaxConnectionAge => TimeSpan.FromHours(23);

    protected static IReadOnlyList<DepositHint> NoHints { get; } = [];

    public async Task RunAsync(Func<DepositHint, ValueTask> onHint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onHint);
        var backoff = MinBackoff;
        while (!cancellationToken.IsCancellationRequested)
        {
            var wasConnected = false;
            try
            {
                var uri = await GetUriAsync(cancellationToken).ConfigureAwait(false);
                await using var channel = await connector.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
                await OnOpenAsync(channel, cancellationToken).ConfigureAwait(false);
                IsConnected = wasConnected = true;
                LastError = null;
                await onHint(DepositHint.Reconnected).ConfigureAwait(false);
                await PumpAsync(channel, onHint, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                string[] secrets;
                lock (_connectionSecrets)
                    secrets = [.. _connectionSecrets];
                LastError = PushError.Describe(ex, credentials, secrets);
            }
            finally
            {
                IsConnected = false;
            }

            // A connection that worked earns a fast retry; repeated failures slow down.
            backoff = wasConnected ? MinBackoff : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            try
            {
                await Task.Delay(backoff, Time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task PumpAsync(IWebSocketChannel channel, Func<DepositHint, ValueTask> onHint, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var opened = Time.GetUtcNow();
        var pinger = PingMessage is null ? Task.CompletedTask : PingLoopAsync(channel, lifetime.Token);
        try
        {
            while (true)
            {
                if (Time.GetUtcNow() - opened > MaxConnectionAge)
                    return;
                string? message;
                using (var silence = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                {
                    silence.CancelAfter(SilenceTimeout);
                    try
                    {
                        message = await channel.ReceiveAsync(silence.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                    {
                        throw new PushStreamException("The exchange stopped sending messages.");
                    }
                }
                if (message is null)
                    throw new PushStreamException("The exchange closed the connection.");
                if (pinger.IsFaulted)
                    await pinger.ConfigureAwait(false);
                foreach (var hint in await OnMessageAsync(message, channel, lifetime.Token).ConfigureAwait(false))
                    await onHint(hint).ConfigureAwait(false);
            }
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            try
            {
                await pinger.ConfigureAwait(false);
            }
            catch
            {
                // The ping loop ends with the connection.
            }
        }
    }

    private async Task PingLoopAsync(IWebSocketChannel channel, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(PingInterval, Time, cancellationToken).ConfigureAwait(false);
            if (PingMessage is { } ping)
                await channel.SendAsync(ping, cancellationToken).ConfigureAwait(false);
        }
    }
}
