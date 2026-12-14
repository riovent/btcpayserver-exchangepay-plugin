using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

/// <summary>Hands out scripted connections, one per connect.</summary>
public sealed class FakeConnector : IWebSocketConnector
{
    private readonly Queue<Func<Uri, IWebSocketChannel>> _connections = new();
    public List<Uri> Uris { get; } = new();

    /// <summary>When true a connect that nothing was scripted for waits until it is cancelled instead of failing.</summary>
    public bool WaitWhenEmpty { get; init; }

    public FakeChannel Add(params string[] incoming)
    {
        var channel = new FakeChannel(incoming);
        _connections.Enqueue(_ => channel);
        return channel;
    }

    /// <summary>The next connection answers to what was sent to it, see <see cref="AnsweringChannel"/>.</summary>
    public AnsweringChannel Answer(params Func<IReadOnlyList<string>, string?>[] answers)
    {
        var channel = new AnsweringChannel(answers);
        _connections.Enqueue(_ => channel);
        return channel;
    }

    /// <summary>The next connect fails with what <paramref name="failure"/> makes of the address.</summary>
    public void Fail(Func<Uri, Exception> failure) => _connections.Enqueue(uri => throw failure(uri));

    public async Task<IWebSocketChannel> ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        Uris.Add(uri);
        if (_connections.Count == 0)
        {
            if (!WaitWhenEmpty)
                throw new IOException("No more scripted connections.");
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        return _connections.Dequeue()(uri);
    }
}

/// <summary>Replays scripted messages, then stays silent until cancelled.</summary>
public sealed class FakeChannel(IEnumerable<string> incoming) : IWebSocketChannel
{
    private readonly Queue<string> _incoming = new(incoming);
    public List<string> Sent { get; } = new();
    /// <summary>When true the channel reports a closed connection once the script ran out.</summary>
    public bool CloseWhenDone { get; init; }

    public Task SendAsync(string message, CancellationToken cancellationToken)
    {
        lock (Sent)
            Sent.Add(message);
        return Task.CompletedTask;
    }

    public async Task<string?> ReceiveAsync(CancellationToken cancellationToken)
    {
        if (_incoming.Count > 0)
            return _incoming.Dequeue();
        if (CloseWhenDone)
            return null;
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return null;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Answers every receive with what the next step makes of the messages sent so far: a text, null for a
/// closed connection, or an exception of its own. Silent until cancelled once the steps ran out.
/// </summary>
public sealed class AnsweringChannel(IEnumerable<Func<IReadOnlyList<string>, string?>> answers) : IWebSocketChannel
{
    private readonly Queue<Func<IReadOnlyList<string>, string?>> _answers = new(answers);
    public List<string> Sent { get; } = new();

    public Task SendAsync(string message, CancellationToken cancellationToken)
    {
        lock (Sent)
            Sent.Add(message);
        return Task.CompletedTask;
    }

    public async Task<string?> ReceiveAsync(CancellationToken cancellationToken)
    {
        if (_answers.Count > 0)
        {
            string[] sent;
            lock (Sent)
                sent = [.. Sent];
            return _answers.Dequeue()(sent);
        }
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return null;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
