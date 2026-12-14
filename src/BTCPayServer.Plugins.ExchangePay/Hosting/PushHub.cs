using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Push;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>Builds the push client of an exchange account. Tests replace it with one that hands out fakes.</summary>
public interface IPushClientFactory
{
    /// <summary>Null when the exchange, or the account's region, has no push.</summary>
    IDepositPushClient? Create(ExchangeDescriptor descriptor, ExchangeConnectionOptions options);
}

public sealed class PushClientFactory(IHttpClientFactory httpClientFactory, TimeProvider time) : IPushClientFactory
{
    private readonly ClientWebSocketConnector _connector = new();

    public IDepositPushClient? Create(ExchangeDescriptor descriptor, ExchangeConnectionOptions options)
    {
        if (descriptor.CreatePushClient is null || descriptor.ResolveWebSocketBase(options) is null)
            return null;
        return descriptor.CreatePushClient(new PushClientContext(
            options, _connector, httpClientFactory.CreateClient(ExchangePayConstants.ExchangeHttpClient), time));
    }
}

/// <summary>Where the push connection of an exchange account stands.</summary>
public enum PushPhase
{
    /// <summary>No invoice waits on the account, so no connection is kept.</summary>
    NotNeeded,
    /// <summary>A client runs. Whether it is connected right now is <see cref="PushState.IsConnected"/>.</summary>
    Running,
    /// <summary>The last client gave up; the next one is started at <see cref="PushSnapshot.NextStart"/> at the earliest.</summary>
    Paused,
    /// <summary>An invoice waits on the account, but no client could be built for it.</summary>
    Unavailable
}

/// <summary>What a page may know about an account's push connection: no text, no address, no key.</summary>
/// <param name="EndedInARow">How many clients in a row gave up without a working connection in between.</param>
/// <param name="NextStart">With <see cref="PushPhase.Paused"/>: when a new client is started at the earliest. Null until that is decided.</param>
public sealed record PushSnapshot(PushPhase Phase, int EndedInARow, DateTimeOffset? NextStart);

/// <summary>
/// Keeps a push connection open for every exchange account an invoice is waiting on, where the exchange has
/// one. A push only makes the watcher read sooner: the deposit history stays the source of truth.
/// </summary>
public sealed class PushHub(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    IPushClientFactory factory,
    PushState state,
    DepositWatcher watcher,
    TimeProvider time,
    ILogger<PushHub> logger) : BackgroundService
{
    public static readonly TimeSpan SyncInterval = TimeSpan.FromSeconds(5);
    /// <summary>The history can lag the push, so a second read follows the first.</summary>
    public static readonly TimeSpan FollowUpDelay = TimeSpan.FromSeconds(5);
    /// <summary>
    /// How long a client that gave up stays away before a new one is started. A client reconnects by itself,
    /// so one that ends has a fault a fresh start may not cure: every further end in a row doubles the wait,
    /// up to <see cref="MaxRestartPause"/>, until a connection works again. The watcher reads the account on
    /// its timer in the meantime.
    /// </summary>
    public static readonly TimeSpan RestartPause = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxRestartPause = TimeSpan.FromMinutes(5);

    /// <summary>The wait between two looks at what is needed. Tests shorten it.</summary>
    internal TimeSpan LoopPause { get; set; } = SyncInterval;
    /// <summary>
    /// How long a client that was told to stop is waited for before it is left to end by itself. Nothing
    /// else waits with it: neither the next look nor another account. Tests shorten it.
    /// </summary>
    internal TimeSpan StopPatience { get; set; } = TimeSpan.FromSeconds(10);

    private sealed record Running(string AccountKey, string AccountId, string Stamp, IDepositPushClient? Client, CancellationTokenSource? Stop, Task Task);
    /// <summary>A pause before the next start, and the account and key of the client that earned it.</summary>
    private sealed record GaveUp(string AccountId, string Stamp, int Times, DateTimeOffset NotBefore);
    /// <summary>Why no client could be built, and the account and key it could not be built for.</summary>
    private sealed record Unbuilt(string AccountId, string Stamp, string Error);

    private readonly Dictionary<string, Running> _running = new(StringComparer.Ordinal);
    /// <summary>The accounts whose client ended by itself and has not had a working connection since.</summary>
    private readonly Dictionary<string, GaveUp> _gaveUp = new(StringComparer.Ordinal);
    /// <summary>
    /// The accounts no client could be built for, each with what was said about it. Kept beyond the invoice
    /// that ran into it, so that the same problem is said once and not once for every invoice.
    /// </summary>
    private readonly Dictionary<string, Unbuilt> _unbuilt = new(StringComparer.Ordinal);
    /// <summary>The clients that were told to stop and have not ended yet, each as the wait for its end.</summary>
    private readonly HashSet<Task> _leaving = [];
    private readonly SemaphoreSlim _sync = new(1, 1);

    /// <summary>The account keys that have a push client right now.</summary>
    internal IReadOnlyCollection<string> ActiveKeys
    {
        get
        {
            lock (_running)
                return _running.Where(r => r.Value.Client is not null).Select(r => r.Key).ToArray();
        }
    }

    /// <summary>Where the push connection of an account stands right now. Read-only: asking changes nothing.</summary>
    public PushSnapshot Snapshot(string accountKey)
    {
        lock (_running)
        {
            var ended = _gaveUp.TryGetValue(accountKey, out var gaveUp) ? gaveUp : null;
            if (!_running.TryGetValue(accountKey, out var running))
                return ended is null
                    ? new PushSnapshot(PushPhase.NotNeeded, 0, null)
                    : new PushSnapshot(PushPhase.Paused, ended.Times, ended.NotBefore);
            if (running.Client is null)
                return new PushSnapshot(PushPhase.Unavailable, 0, null);
            // A client that ended is taken away at the next look at what is needed; until then it is counted
            // as the end it is, with the time of the next start still open.
            return running.Task.IsCompleted
                ? new PushSnapshot(PushPhase.Paused, (ended?.Times ?? 0) + 1, null)
                : new PushSnapshot(PushPhase.Running, ended?.Times ?? 0, null);
        }
    }

    /// <summary>The work of an account's push client; done when the client ended. Null when it has none.</summary>
    internal Task? ClientTask(string accountKey)
    {
        lock (_running)
            return _running.TryGetValue(accountKey, out var running) && running.Client is not null ? running.Task : null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // The clients this look told to stop end in their own time; the next look does not wait for them.
                    _ = await LookAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Updating the push connections failed");
                }
                try
                {
                    await Task.Delay(LoopPause, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            await StopAllAsync();
        }
    }

    /// <summary>
    /// One look at what is needed, and the wait for the clients it told to stop. The service does not wait
    /// for them, see <see cref="LookAsync"/>; a caller that wants to see the outcome does.
    /// </summary>
    internal async Task SyncAsync(CancellationToken cancellationToken = default) =>
        await await LookAsync(cancellationToken);

    /// <summary>
    /// Starts the clients that are needed and tells the ones that are not to stop. It does not wait for a
    /// client to end: one that is slow to close its connection would hold up the start and the stop of
    /// every other account for as long as it takes. The task it hands back is done when every client this
    /// look told to stop has ended, or was given up on after <see cref="StopPatience"/>; it never fails.
    /// </summary>
    internal async Task<Task> LookAsync(CancellationToken cancellationToken = default)
    {
        await _sync.WaitAsync(cancellationToken);
        try
        {
            var wanted = await LoadWantedAsync(cancellationToken);
            var now = time.GetUtcNow();
            var stopped = new List<(Running Running, bool Forget)>();
            var replaced = new Dictionary<string, Running>(StringComparer.Ordinal);
            List<string> over;
            lock (_running)
            {
                foreach (var (key, running) in _running.ToList())
                {
                    // Stop when nothing is open any more, when the key behind the client changed, or when the
                    // client gave up by itself.
                    var same = wanted.TryGetValue(key, out var account) && account.Id == running.AccountId &&
                               Stamp(account) == running.Stamp;
                    var gaveUp = running.Client is not null && running.Task.IsCompleted;
                    if (same && !gaveUp)
                        continue;
                    if (same)
                    {
                        // Counted and taken away in one step. Whoever asks between two steps would find the
                        // end counted and the client that ended still there, and count it a second time.
                        var times = (_gaveUp.TryGetValue(key, out var before) ? before.Times : 0) + 1;
                        _gaveUp[key] = new GaveUp(running.AccountId, running.Stamp, times, now + PauseAfter(times));
                        _running.Remove(key);
                        stopped.Add((running, false));
                        continue;
                    }
                    // Another account or another key: what the old client ended with says nothing about it.
                    _gaveUp.Remove(key);
                    if (account is not null)
                    {
                        // Still needed: the old client keeps its place until the new one takes it, so that
                        // nobody who asks in between is told that the account needs no connection.
                        replaced[key] = running;
                        continue;
                    }
                    _running.Remove(key);
                    stopped.Add((running, true));
                }
                // A pause is over before its time when nothing is open any more on the account, which is then
                // not started again, and when the account got another key: the pause was earned by the old
                // one, and whoever just put the right key in must not wait for it.
                over = _gaveUp
                    .Where(waiting => !wanted.TryGetValue(waiting.Key, out var account) ||
                                      account.Id != waiting.Value.AccountId || Stamp(account) != waiting.Value.Stamp)
                    .Select(waiting => waiting.Key).ToList();
                foreach (var key in over)
                    _gaveUp.Remove(key);
            }
            var farewells = new List<Task>();
            foreach (var (running, forget) in stopped)
            {
                state.Remove(running.AccountKey, forget);
                farewells.Add(Dismiss(running));
            }
            foreach (var key in over)
                state.Remove(key);
            foreach (var (key, account) in wanted)
            {
                Running? replaces;
                lock (_running)
                {
                    if (!replaced.TryGetValue(key, out replaces))
                    {
                        if (_running.ContainsKey(key))
                            continue;
                        if (_gaveUp.TryGetValue(key, out var gaveUp) && now < gaveUp.NotBefore)
                            continue;
                    }
                }
                farewells.Add(Start(key, account, replaces));
            }
            return Task.WhenAll(farewells);
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>Starts the client of an account, in the place of <paramref name="replaces"/> when there is one.</summary>
    /// <returns>The wait for the end of the client that was replaced; done when there was none.</returns>
    private Task Start(string accountKey, AccountData account, Running? replaces = null)
    {
        IDepositPushClient? client = null;
        ExchangeCredentials? credentials = null;
        Unbuilt? problem = null;
        try
        {
            var descriptor = ExchangeClientProvider.GetDescriptor(account);
            if (descriptor.CreatePushClient is not null)
            {
                var options = clients.GetOptions(account, descriptor, null);
                credentials = options.Credentials;
                client = factory.Create(descriptor, options);
            }
        }
        catch (Exception ex)
        {
            problem = new Unbuilt(account.Id, Stamp(account), ErrorText.Describe(ex, credentials));
        }
        // Every invoice on the account runs into the same problem again. It is news the first time, when it
        // is another problem or another key, and when it comes back after it was gone.
        bool news;
        lock (_running)
        {
            news = problem is not null && !(_unbuilt.TryGetValue(accountKey, out var said) && said == problem);
            if (problem is null)
                _unbuilt.Remove(accountKey);
            else
                _unbuilt[accountKey] = problem;
        }
        if (news)
            logger.LogWarning("Account {AccountId}: no push connection ({Error})", account.Id, problem!.Error);
        if (client is null)
        {
            // Remembered, so the same account is not looked at again every few seconds.
            lock (_running)
            {
                if (replaces is not null)
                    state.Remove(accountKey);
                // What stood in the way is the account's last problem: a page that says no connection could
                // be set up says why, and not what an earlier client ended with.
                if (problem is not null)
                    state.Ended(accountKey, problem.Error);
                _running[accountKey] = new Running(accountKey, account.Id, Stamp(account), null, null, Task.CompletedTask);
            }
            return replaces is null ? Task.CompletedTask : Dismiss(replaces);
        }

        var stop = new CancellationTokenSource();
        var token = stop.Token;
        // The client's place is taken before it can say or end anything: what it reports counts only while
        // the place is its own, and it finds that out under the same lock.
        lock (_running)
        {
            var task = Task.Run(async () =>
            {
                string error;
                try
                {
                    await client.RunAsync(hint => OnHint(accountKey, stop, hint), token);
                    error = "The connection ended without an error.";
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    // Stopped on purpose.
                    return;
                }
                catch (Exception ex)
                {
                    error = ErrorText.Describe(ex, credentials);
                }
                lock (_running)
                {
                    // Whatever a client does while it is being stopped, or after its place was taken, is no
                    // problem of the account.
                    if (stop.IsCancellationRequested || !HasPlace(accountKey, stop))
                        return;
                    state.Ended(accountKey, error);
                }
                logger.LogWarning("Account {AccountId}: the push connection ended ({Error})", account.Id, error);
            }, CancellationToken.None);
            if (replaces is not null)
                state.Remove(accountKey);
            state.Set(accountKey, client, credentials);
            _running[accountKey] = new Running(accountKey, account.Id, Stamp(account), client, stop, task);
        }
        logger.LogInformation("Account {AccountId}: push connection started", account.Id);
        return replaces is null ? Task.CompletedTask : Dismiss(replaces);
    }

    /// <summary>True while the client that is stopped with <paramref name="stop"/> is the account's client. Call with the lock held.</summary>
    private bool HasPlace(string accountKey, CancellationTokenSource stop) =>
        _running.TryGetValue(accountKey, out var running) && ReferenceEquals(running.Stop, stop);

    private ValueTask OnHint(string accountKey, CancellationTokenSource stop, DepositHint hint)
    {
        lock (_running)
        {
            // A client that was told to stop may still be closing its connection, and one that does not stop
            // in time is left to end by itself. Whatever either still says must not pass for the word of
            // the client that has the account now.
            if (!HasPlace(accountKey, stop))
                return ValueTask.CompletedTask;
            // A message came through, so the connection works: an earlier client's end is forgotten.
            _gaveUp.Remove(accountKey);
            state.Working(accountKey);
        }
        watcher.RequestRead(accountKey, TimeSpan.Zero);
        // After a reconnect one read catches up; after a message the history may not show the deposit yet.
        if (!hint.Resync)
            watcher.RequestRead(accountKey, FollowUpDelay);
        return ValueTask.CompletedTask;
    }

    /// <summary>The wait before the next start after a client gave up <paramref name="times"/> times in a row.</summary>
    internal static TimeSpan PauseAfter(int times)
    {
        var pause = RestartPause;
        for (var i = 1; i < times && pause < MaxRestartPause; i++)
            pause += pause;
        return pause < MaxRestartPause ? pause : MaxRestartPause;
    }

    /// <summary>
    /// Tells a client that has lost its place to stop, and returns at once.
    /// </summary>
    /// <returns>The wait for its end, see <see cref="SeeOffAsync"/>; done for an account that had no client.</returns>
    private Task Dismiss(Running running)
    {
        if (running.Client is null)
            return Task.CompletedTask;
        var farewell = SeeOffAsync(running);
        if (farewell.IsCompleted)
            return farewell;
        // Kept, so that a shutdown can wait for it.
        lock (_running)
            _leaving.Add(farewell);
        farewell.ContinueWith(done =>
        {
            lock (_running)
                _leaving.Remove(done);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return farewell;
    }

    /// <summary>
    /// Stops a client and waits for its end, <see cref="StopPatience"/> at most. Runs up to the wait in the
    /// caller, so the client is told to stop before this returns. Never fails.
    /// </summary>
    private async Task SeeOffAsync(Running running)
    {
        var ended = true;
        try
        {
            // What the client hooked to its stop signal runs on the pool, not here: a look must not be held
            // by it either.
            var signalled = running.Stop!.CancelAsync();
            await Task.WhenAll(signalled, running.Task).WaitAsync(StopPatience);
        }
        catch (TimeoutException)
        {
            ended = false;
        }
        catch (Exception)
        {
            // Something the client had hooked to its stop signal failed. The client itself has ended, and
            // what it does while it is being stopped is no problem of the account.
        }
        running.Stop!.Dispose();
        if (ended)
        {
            logger.LogInformation("Account {AccountId}: push connection stopped", running.AccountId);
            return;
        }
        logger.LogWarning("Account {AccountId}: the push connection did not stop in time and is left to end by itself", running.AccountId);
        _ = running.Task.ContinueWith(
            _ => logger.LogInformation("Account {AccountId}: push connection stopped after all", running.AccountId),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>
    /// Stops every client and forgets every pause and every problem. All clients are told to stop at once
    /// and waited for together, so a shutdown takes <see cref="StopPatience"/> at most, however many
    /// accounts there are.
    /// </summary>
    internal async Task StopAllAsync()
    {
        List<Running> all;
        List<string> waiting;
        lock (_running)
        {
            all = _running.Values.ToList();
            _running.Clear();
            waiting = _gaveUp.Keys.ToList();
            _gaveUp.Clear();
            _unbuilt.Clear();
        }
        foreach (var running in all)
        {
            state.Remove(running.AccountKey);
            _ = Dismiss(running);
        }
        foreach (var key in waiting)
            state.Remove(key);
        // Also the clients an earlier look told to stop and that are still closing.
        Task[] leaving;
        lock (_running)
            leaving = _leaving.ToArray();
        await Task.WhenAll(leaving);
    }

    /// <summary>What a client was started from. When it changes, the client is started again.</summary>
    private static string Stamp(AccountData account) => $"{account.Exchange}|{account.Region}|{account.Credentials}";

    /// <summary>The account to connect for every exchange account that has a claim held on it.</summary>
    private async Task<Dictionary<string, AccountData>> LoadWantedAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var keys = await db.Reservations.AsNoTracking()
            .Where(r => r.Active && r.Address != null)
            .Select(r => r.AccountKey).Distinct().ToListAsync(cancellationToken);
        if (keys.Count == 0)
            return new Dictionary<string, AccountData>(StringComparer.Ordinal);
        var rows = await db.Accounts.AsNoTracking()
            .Where(a => keys.Contains(a.AccountKey) && a.AuthFailedAt == null)
            .OrderByDescending(a => a.Enabled).ThenBy(a => a.Priority).ThenBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);
        var wanted = new Dictionary<string, AccountData>(StringComparer.Ordinal);
        foreach (var row in rows)
            wanted.TryAdd(row.AccountKey, row);
        return wanted;
    }
}
