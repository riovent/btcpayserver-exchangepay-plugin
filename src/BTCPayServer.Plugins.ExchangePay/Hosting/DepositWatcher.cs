using System.Collections.Concurrent;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Matching;
using ExchangePay.Core.Push;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>Which exchange accounts have a push connection right now. Written by the push hub, read by the watcher.</summary>
public sealed class PushState
{
    private sealed record Entry(IDepositPushClient Client, ExchangeCredentials? Credentials);

    private readonly ConcurrentDictionary<string, Entry> _clients = new(StringComparer.Ordinal);
    /// <summary>
    /// What the last client of an account ended with, or what stood in the way of building one. Kept until a
    /// connection works again.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _ended = new(StringComparer.Ordinal);

    public bool IsConnected(string accountKey) => _clients.TryGetValue(accountKey, out var entry) && entry.Client.IsConnected;

    /// <summary>
    /// The last problem of an account's push connection, safe to log and to show. A client has to hand its
    /// text out ready to be shown (<see cref="IDepositPushClient.LastError"/>), and the clients of the
    /// exchanges do. A client is whatever the factory builds, though, so the text is cleaned here once more:
    /// it is handed out only without any part of the account's key, on one line and cut to a sane length.
    /// Null when all is well, or when the account has no push connection.
    /// </summary>
    public string? LastError(string accountKey)
    {
        if (_clients.TryGetValue(accountKey, out var entry))
        {
            if (entry.Client.LastError is { Length: > 0 } text)
                return ErrorText.Redact(text, entry.Credentials);
            if (entry.Client.IsConnected)
                return null;
        }
        return _ended.TryGetValue(accountKey, out var ended) ? ended : null;
    }

    internal void Set(string accountKey, IDepositPushClient client, ExchangeCredentials? credentials) =>
        _clients[accountKey] = new Entry(client, credentials);

    /// <summary>
    /// The account's client gave up, or none could be built. <paramref name="error"/> is already free of
    /// credentials.
    /// </summary>
    internal void Ended(string accountKey, string error) => _ended[accountKey] = error;

    /// <summary>A connection of the account works: what an earlier client ended with is history.</summary>
    internal void Working(string accountKey) => _ended.TryRemove(accountKey, out _);

    /// <summary>Takes the client away. With <paramref name="forget"/> the account's last problem goes too.</summary>
    internal void Remove(string accountKey, bool forget = true)
    {
        _clients.TryRemove(accountKey, out _);
        if (forget)
            _ended.TryRemove(accountKey, out _);
    }
}

/// <summary>A stretch of an account's deposit history: the assets to ask for and where the stretch begins.</summary>
internal sealed record ReadWindow(IReadOnlyList<string> Assets, DateTimeOffset From);

/// <summary>An exchange account whose deposit history has to be read.</summary>
/// <param name="Assets">The assets invoices wait for or can still be paid late with. Empty when no invoice can be paid on the account any more.</param>
/// <param name="Waiting">True while an invoice holds a claim on the account. False: only late payments can still come.</param>
/// <param name="From">Start of the oldest reservation that can still get a payment.</param>
/// <param name="Interval">Time between two reads.</param>
internal sealed record WatchTarget(string AccountKey, IReadOnlyList<string> Assets, DateTimeOffset From, bool Waiting, TimeSpan Interval)
{
    /// <summary>
    /// The account's credited deposits whose payment can still change, as far as the read for
    /// <see cref="Assets"/> does not return them anyway: their assets and the arrival of the oldest one.
    /// Read every <see cref="DepositFollowPolicy.FollowInterval"/>. Null when there is none.
    /// </summary>
    public ReadWindow? Unfinished { get; init; }

    /// <summary>What one read asks for: the stretch invoices need, widened to the unfinished deposits when they are due.</summary>
    public ReadWindow Window(bool withUnfinished)
    {
        if (!withUnfinished || Unfinished is not { } unfinished)
            return new ReadWindow(Assets, From);
        if (Assets.Count == 0)
            return unfinished;
        return new ReadWindow(
            Assets.Union(unfinished.Assets, StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToArray(),
            unfinished.From < From ? unfinished.From : From);
    }
}

/// <summary>
/// Reads the deposit history of exchange accounts, but only of those an invoice is waiting on or could
/// still be paid late on, and of those with a credited deposit the exchange has not finished. What a read
/// finds is handled by <see cref="DepositService"/>. It also makes up for payments that could not be
/// written when their deposit got its owner.
/// </summary>
public sealed class DepositWatcher(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    IAccountHistoryReader reader,
    DepositService deposits,
    StoreSettingsService storeSettings,
    PushState push,
    TimeProvider time,
    ILogger<DepositWatcher> logger) : BackgroundService, IDepositReadRequests
{
    /// <summary>How often the watcher looks for reads that are due.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(2);
    /// <summary>
    /// With a push connection the history is only read as a safety net. What a store has until it, an
    /// exchange or an account is given another time (<see cref="ExchangePayStoreSettings.PushedPollSeconds"/>).
    /// </summary>
    public static readonly TimeSpan PushedInterval = TimeSpan.FromSeconds(ExchangePayStoreSettings.DefaultPushedPollSeconds);
    /// <summary>
    /// Accounts that only have released reservations inside their late window. What a store has until it,
    /// an exchange or an account is given another time (<see cref="ExchangePayStoreSettings.LatePollSeconds"/>).
    /// </summary>
    public static readonly TimeSpan LateInterval = TimeSpan.FromSeconds(ExchangePayStoreSettings.DefaultLatePollSeconds);
    /// <summary>Between two reads of an account with a waiting invoice when nothing says how long: never the case in practice.</summary>
    private static readonly TimeSpan FallbackInterval = TimeSpan.FromSeconds(15);
    /// <summary>
    /// How many accounts the watcher reads at the same moment. A read keeps two of the server's database
    /// connections while it runs, one of them for as long as its exchange takes to answer, and the pool
    /// they come from is BTCPay Server's own, 100 connections unless the server was given another number.
    /// Sixteen reads are 32 connections at most, a third of that pool. After a restart every watched
    /// account is due in the same look; with more accounts than this the others wait for their turn here
    /// and are read moments later.
    /// </summary>
    public const int MaxReadsAtOnce = 16;
    /// <summary>
    /// How long the list of unfinished deposits is kept before it is loaded again. It only changes when an
    /// account is read (the watcher's own reads drop it) or a person acts on a page.
    /// </summary>
    internal static readonly TimeSpan UnfinishedListAge = TimeSpan.FromSeconds(30);
    /// <summary>
    /// The longest wait between two tries to write the payment of a deposit that has an owner and no
    /// payment. The first tries are <see cref="DepositFollowPolicy.FollowInterval"/> apart; every failed try doubles the wait
    /// up to this. A write that keeps failing has a cause time alone rarely cures (the invoice was
    /// deleted, its payment method was removed), so it is not worth a try every ten minutes.
    /// </summary>
    public static readonly TimeSpan MaxOwedRetry = TimeSpan.FromHours(6);
    /// <summary>How many such payments one pass tries at most. The rest follows in the next passes.</summary>
    internal const int OwedBatch = 50;
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MinRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinRateLimitWait = TimeSpan.FromSeconds(60);

    private sealed class KeyState
    {
        public bool Reading;
        /// <summary>The read that is under way while <see cref="Reading"/> is true.</summary>
        public Task? Read;
        public int Failures;
        public DateTimeOffset NotBefore = DateTimeOffset.MinValue;
        /// <summary>When the unfinished deposits were last read. Null after a start: they are read at once.</summary>
        public DateTimeOffset? LastFollow;
        public readonly List<DateTimeOffset> Hints = [];
    }

    /// <summary>A group of credited deposits the exchange has not finished. Arrived is the earliest of them.</summary>
    private sealed record UnfinishedGroup(string AccountKey, string Asset, DateTimeOffset Arrived);
    private sealed record UnfinishedList(DateTimeOffset LoadedAt, IReadOnlyList<UnfinishedGroup> Groups);

    /// <summary>A payment that could not be written: how often it was tried and when it is tried next.</summary>
    private sealed record OwedTry(int Count, DateTimeOffset NotBefore);

    private readonly ConcurrentDictionary<string, KeyState> _states = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _wake = new(0);
    private readonly SemaphoreSlim _readTurns = new(MaxReadsAtOnce, MaxReadsAtOnce);
    private volatile UnfinishedList? _unfinished;
    // Touched only by the pass that holds _owedGate.
    private readonly Dictionary<string, OwedTry> _owedTries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _owedGate = new(1, 1);
    /// <summary>When the payments that were never written are looked at next. Null after a start: at once.</summary>
    private DateTimeOffset? _owedNext;
    /// <summary>The pass over those payments that the watcher's own look started last. Touched only by the looks, which come one after the other.</summary>
    private Task? _owedPass;

    /// <summary>
    /// Asks for a read of an account outside the timer, because a push or a webhook said something arrived.
    /// Ignored when the account is not being read anyway (no invoice waits on it and no credited deposit
    /// is followed there): a hint never credits anything by itself.
    /// </summary>
    public void RequestRead(string accountKey, TimeSpan delay)
    {
        var state = _states.GetOrAdd(accountKey, _ => new KeyState());
        lock (state)
        {
            // A burst of pushes is one reason to read, not many.
            if (state.Hints.Count < 4)
                state.Hints.Add(time.GetUtcNow() + (delay > TimeSpan.Zero ? delay : TimeSpan.Zero));
        }
        if (delay <= TimeSpan.Zero && _wake.CurrentCount == 0)
            _wake.Release();
    }

    /// <summary>Forgets failures, for example after an account was saved again.</summary>
    public void ResetBackoff()
    {
        foreach (var state in _states.Values)
        {
            lock (state)
            {
                state.Failures = 0;
                state.NotBefore = DateTimeOffset.MinValue;
            }
        }
    }

    /// <summary>When the account may be read again after a failure. Null when nothing holds it back.</summary>
    internal DateTimeOffset? NotBefore(string accountKey)
    {
        if (!_states.TryGetValue(accountKey, out var state))
            return null;
        lock (state)
            return state.NotBefore == DateTimeOffset.MinValue ? null : state.NotBefore;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await LookAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Looking for deposit reads that are due failed");
            }
            try
            {
                await _wake.WaitAsync(Tick, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>What one look of the watcher started: the reads that were due, and the pass over the payments that were never written.</summary>
    /// <param name="Owed">The pass this look started, or the one that was still at work.</param>
    internal sealed record Look(IReadOnlyList<Task> Reads, Task Owed);

    /// <summary>
    /// What the watcher does every <see cref="Tick"/>. It waits for nothing it starts: one slow exchange
    /// must not hold up the reads of the others, and neither must BTCPay Server's database, which every
    /// payment of the pass below is written to. The reads are started first, and the pass lets the read
    /// of an account go first (<see cref="WriteOwedPaymentsAsync"/>).
    /// </summary>
    internal async Task<Look> LookAsync(CancellationToken cancellationToken = default)
    {
        var reads = await StartDueReadsAsync(cancellationToken);
        // Not reached in a look whose search for reads failed: the database that just could not be asked
        // would be asked again, for a second error about the same fault.
        if (_owedPass is not { IsCompleted: false })
            _owedPass = OwedPassAsync(cancellationToken);
        return new Look(reads, _owedPass);
    }

    private async Task OwedPassAsync(CancellationToken cancellationToken)
    {
        // The caller does not wait for this.
        await Task.Yield();
        try
        {
            await WriteOwedPaymentsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Looking for deposits whose payment was never written failed");
        }
    }

    /// <summary>
    /// One look that waits for the reads it started and then for the pass over the payments that were
    /// never written. The same order the watcher keeps for every account by itself: a read first, the
    /// pass after it. For tests.
    /// </summary>
    internal async Task<int> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var reads = await StartDueReadsAsync(cancellationToken);
        await Task.WhenAll(reads);
        await WriteOwedPaymentsAsync(cancellationToken);
        return reads.Count;
    }

    /// <summary>
    /// Waits for what the looks started and did not wait for: the reads that are under way and the pass
    /// over the payments that were never written. For tests that run the watcher as the server does. A
    /// test that ends while such work goes on leaves it writing, into the settlement ledger too, while
    /// the next test empties the tables.
    /// </summary>
    internal async Task StartedWorkAsync()
    {
        var work = new List<Task>();
        foreach (var state in _states.Values)
        {
            lock (state)
            {
                if (state.Read is { } read)
                    work.Add(read);
            }
        }
        if (_owedPass is { } pass)
            work.Add(pass);
        await Task.WhenAll(work);
    }

    /// <summary>
    /// Writes the payments of deposits that belong to an invoice, are final at the exchange and have no
    /// payment on record. Such a deposit is not returned by any read once its invoice is no longer
    /// watched, and it needs none: everything the payment says is stored. Bounded like the follow of
    /// unfinished deposits: a look every <see cref="DepositFollowPolicy.FollowInterval"/>, for <see cref="DepositFollowPolicy.FollowLimit"/> from
    /// the day the deposit was first seen; after that the deposit's page still offers the write. A try
    /// that fails is repeated after <see cref="DepositFollowPolicy.FollowInterval"/>, doubling to <see cref="MaxOwedRetry"/>.
    /// A deposit whose account is being read at the moment waits for that read: the read returns what
    /// the exchange says now, which can be more than what is stored (the exchange took the deposit
    /// back), and it writes the payment itself when it returns the deposit. Written from what is stored
    /// a moment earlier, the payment would count on its invoice until the read corrected it. What the
    /// read leaves is written here, after it.
    /// </summary>
    /// <returns>How many deposits have their payment on record now: written, or found on the invoice and noted.</returns>
    internal async Task<int> WriteOwedPaymentsAsync(CancellationToken cancellationToken = default)
    {
        // One pass at a time; a second caller has nothing to add.
        if (!await _owedGate.WaitAsync(0, cancellationToken))
            return 0;
        try
        {
            var now = time.GetUtcNow();
            // A clock that was set back must not put the next look off for longer than one interval.
            if (_owedNext is { } next && now < next && next - now <= DepositFollowPolicy.FollowInterval)
                return 0;
            // Set before the look: a database that cannot be reached is asked again after a short wait,
            // not on every pass of the watcher.
            _owedNext = now + MinRetry;
            var owed = await deposits.ListOwedAsync(now - DepositFollowPolicy.FollowLimit, cancellationToken);
            _owedNext = now + DepositFollowPolicy.FollowInterval;

            var known = owed.Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var id in _owedTries.Keys.Where(id => !known.Contains(id)).ToArray())
                _owedTries.Remove(id);

            int tried = 0, written = 0, found = 0;
            foreach (var deposit in owed)
            {
                if (_owedTries.TryGetValue(deposit.Id, out var before) && now < before.NotBefore && before.NotBefore - now <= MaxOwedRetry)
                    continue;
                if (ReadUnderWay(deposit.AccountKey) is { } read)
                {
                    // The read goes first. It ends by itself, also when the exchange does not answer.
                    await read.WaitAsync(cancellationToken);
                }
                if (++tried > OwedBatch)
                {
                    // More are waiting than one pass takes: the next pass comes sooner.
                    _owedNext = now + MinRetry;
                    break;
                }
                PaymentWriteOutcome outcome;
                try
                {
                    outcome = (await deposits.WriteOwedPaymentAsync(deposit.Id, cancellationToken)).Outcome;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // A try that failed, like one that ended with an answer: the deposits come oldest
                    // first, so a pass that stopped here would stop here again every time and never
                    // reach the ones behind it.
                    logger.LogError(ex, "Deposit {Id}: writing its missing payment broke off. It is tried again later.", deposit.Id);
                    outcome = PaymentWriteOutcome.Failed;
                }
                if (outcome is PaymentWriteOutcome.InvoiceUnavailable or PaymentWriteOutcome.Conflict or PaymentWriteOutcome.NotNoted or
                    PaymentWriteOutcome.Failed)
                {
                    var count = (before?.Count ?? 0) + 1;
                    _owedTries[deposit.Id] = new OwedTry(count, now + OwedRetry(count));
                    continue;
                }
                // Written, or no longer waiting for this (a read wrote it, the exchange took the deposit back up).
                _owedTries.Remove(deposit.Id);
                if (outcome == PaymentWriteOutcome.Written)
                    written++;
                else if (outcome == PaymentWriteOutcome.Found)
                    found++;
            }
            if (written > 0)
                logger.LogInformation("{Count} payment(s) written for deposits that belonged to an invoice and had none on record", written);
            if (found > 0)
                logger.LogInformation("{Count} payment(s) that were on their invoice already noted on their deposits", found);
            return written + found;
        }
        finally
        {
            _owedGate.Release();
        }
    }

    /// <summary>The read of the account that this watcher started and that is under way. Null when there is none.</summary>
    private Task? ReadUnderWay(string accountKey)
    {
        if (!_states.TryGetValue(accountKey, out var state))
            return null;
        lock (state)
            return state.Reading ? state.Read : null;
    }

    /// <summary>The wait before the next try after a payment could not be written <paramref name="failures"/> times in a row.</summary>
    internal static TimeSpan OwedRetry(int failures)
    {
        var wait = DepositFollowPolicy.FollowInterval;
        for (var i = 1; i < failures && wait < MaxOwedRetry; i++)
            wait += wait;
        return wait < MaxOwedRetry ? wait : MaxOwedRetry;
    }

    internal async Task<IReadOnlyList<Task>> StartDueReadsAsync(CancellationToken cancellationToken)
    {
        var targets = await LoadTargetsAsync(cancellationToken);
        var now = time.GetUtcNow();
        var started = new List<Task>();
        foreach (var target in targets)
        {
            var state = _states.GetOrAdd(target.AccountKey, _ => new KeyState());
            bool withUnfinished;
            Task read;
            lock (state)
            {
                if (state.Reading)
                    continue;
                var hinted = state.Hints.RemoveAll(h => h <= now) > 0;
                if (now < state.NotBefore)
                    continue;
                var followDue = target.Unfinished is not null &&
                                (state.LastFollow is not { } last || now - last >= DepositFollowPolicy.FollowInterval || last > now);
                if (!hinted && !followDue && !IsDue(target, now))
                    continue;
                // An account that is read for nothing else has only the unfinished deposits to ask about.
                withUnfinished = followDue || target.Assets.Count == 0;
                state.Reading = true;
                // Returns at once: the read begins by giving up its caller's thread.
                state.Read = read = ReadAsync(target, withUnfinished, state, cancellationToken);
            }
            started.Add(read);
        }

        // Hints for accounts nothing waits on are dropped, and so is the state of accounts that are done.
        var watched = targets.Select(t => t.AccountKey).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, state) in _states)
        {
            if (watched.Contains(key))
                continue;
            lock (state)
            {
                if (!state.Reading)
                    _states.TryRemove(new KeyValuePair<string, KeyState>(key, state));
            }
        }
        return started;
    }

    private bool IsDue(WatchTarget target, DateTimeOffset now)
    {
        foreach (var asset in target.Assets)
        {
            // An asset that was never read is due at once: that is the case after a restart.
            if (reader.LastRead(target.AccountKey, asset) is not { } last || now - last >= target.Interval || last > now)
                return true;
        }
        return false;
    }

    private async Task ReadAsync(WatchTarget target, bool withUnfinished, KeyState state, CancellationToken cancellationToken)
    {
        // Nothing of the read runs under the caller's lock; everything below runs on its own.
        await Task.Yield();
        var entered = false;
        try
        {
            // The account counts as being read while it waits for its turn: no second read of it is
            // started, and a hint that arrives meanwhile is kept for the look after this read.
            await _readTurns.WaitAsync(cancellationToken);
            entered = true;
            // Taken with the turn: the read reaches up to the moment it really begins.
            var now = time.GetUtcNow();
            var window = target.Window(withUnfinished);
            var result = await reader.ReadAsync(HistoryRead.Covering(target.AccountKey, window.From, now, window.Assets), cancellationToken);
            lock (state)
            {
                state.Failures = 0;
                state.NotBefore = DateTimeOffset.MinValue;
                if (withUnfinished)
                    state.LastFollow = now;
            }
            if (result.Summary.PaymentsAdded > 0 || result.Summary.PaymentsUpdated > 0)
                logger.LogInformation("Account {AccountKey}: {Added} payment(s) recorded, {Updated} updated",
                    target.AccountKey, result.Summary.PaymentsAdded, result.Summary.PaymentsUpdated);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            var rateLimited = ex is ExchangeApiException { IsRateLimited: true };
            TimeSpan wait;
            lock (state)
            {
                state.Failures++;
                wait = Backoff(target.Interval, state.Failures, rateLimited);
                state.NotBefore = time.GetUtcNow() + wait;
            }
            // An authentication failure is noted on the account by the reader; the account then drops out of
            // the list of accounts to read until its key is saved again.
            logger.LogWarning("Account {AccountKey}: reading deposits failed ({Error}). Next try in {Seconds} s",
                target.AccountKey, ErrorText.Describe(ex), (int)wait.TotalSeconds);
        }
        finally
        {
            if (entered)
                _readTurns.Release();
            // What was read may have finished a deposit or credited a new one that is not final.
            _unfinished = null;
            lock (state)
                state.Reading = false;
        }
    }

    /// <summary>How long to leave an account alone after its n-th failure in a row.</summary>
    internal static TimeSpan Backoff(TimeSpan interval, int failures, bool rateLimited)
    {
        var start = rateLimited
            ? Max(interval + interval, MinRateLimitWait)
            : Max(interval, MinRetry);
        var factor = Math.Pow(2, Math.Clamp(failures - 1, 0, 10));
        var wait = TimeSpan.FromSeconds(Math.Min(start.TotalSeconds * factor, MaxBackoff.TotalSeconds));
        return wait;
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    /// <summary>
    /// The accounts to read: those with a claim held on them, those a late payment can still come to, and
    /// those with a credited deposit the exchange has not finished.
    /// </summary>
    internal async Task<IReadOnlyList<WatchTarget>> LoadTargetsAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var groups = await db.Reservations.AsNoTracking()
            .Where(r => r.Address != null && (r.Active || r.LateUntil > now))
            .GroupBy(r => new { r.AccountKey, r.Asset })
            .Select(g => new { g.Key.AccountKey, g.Key.Asset, From = g.Min(r => r.From), Active = g.Count(r => r.Active) })
            .ToListAsync(cancellationToken);
        var unfinished = (await LoadUnfinishedAsync(db, now, cancellationToken))
            .ToLookup(u => u.AccountKey, StringComparer.Ordinal);
        if (groups.Count == 0 && unfinished.Count == 0)
            return [];

        var keys = groups.Select(g => g.AccountKey).Concat(unfinished.Select(u => u.Key)).Distinct(StringComparer.Ordinal).ToArray();
        // An account whose key the exchange rejected is left alone until the key is saved again.
        var usable = (await db.Accounts.AsNoTracking()
                .Where(a => keys.Contains(a.AccountKey) && a.AuthFailedAt == null)
                .Select(a => a.AccountKey).Distinct().ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        // Who waits on each exchange account, or can still be paid late on it: one exchange account can be
        // connected to several stores, and each of them, its exchange or the account itself can have times
        // of its own. The shortest of them is the one the exchange account is read at.
        var holders = (await db.Reservations.AsNoTracking()
                .Where(r => r.Address != null && (r.Active || r.LateUntil > now) && keys.Contains(r.AccountKey))
                .Select(r => new { r.AccountKey, r.StoreId, r.AccountId, r.Active }).Distinct().ToListAsync(cancellationToken))
            .ToLookup(x => x.AccountKey, StringComparer.Ordinal);
        var reserved = groups.ToLookup(g => g.AccountKey, StringComparer.Ordinal);

        var targets = new List<WatchTarget>();
        foreach (var key in keys)
        {
            if (!usable.Contains(key))
                continue;
            var account = reserved[key].ToArray();
            if (account.Length == 0)
            {
                targets.Add(new WatchTarget(key, [], unfinished[key].Min(u => u.Arrived), false, DepositFollowPolicy.FollowInterval)
                {
                    Unfinished = ToWindow(unfinished[key])
                });
                continue;
            }

            var waiting = account.Any(g => g.Active > 0);
            var exchangeId = AccountService.ExchangeOfKey(key);
            var pushed = waiting && push.IsConnected(key);
            TimeSpan? shortest = null;
            foreach (var holder in holders[key])
            {
                // While an invoice waits, only the ones that wait count; after that, the ones a late payment can come to.
                if (holder.Active != waiting)
                    continue;
                var own = await storeSettings.GetForAccountAsync(holder.StoreId, exchangeId, holder.AccountId, cancellationToken);
                var wanted = !waiting ? own.LatePollInterval : pushed ? own.PushedPollInterval : own.PollInterval;
                if (shortest is null || wanted < shortest)
                    shortest = wanted;
            }
            // Never more often than the exchange allows, whatever anyone asked for.
            var minimum = ExchangeRegistry.Find(exchangeId)?.MinPollInterval ?? TimeSpan.FromSeconds(10);
            var interval = Max(shortest ?? (!waiting ? LateInterval : pushed ? PushedInterval : FallbackInterval), minimum);
            var assets = account.Select(g => g.Asset).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToArray();
            var from = account.Min(g => g.From);
            // The read for the invoices starts the clock tolerance and a margin before the oldest of them, so
            // it returns a deposit of one of its assets that is dated inside that tolerance or later: that is
            // how the deposit was found. Only the other unfinished deposits need the wider, slower read.
            var covered = from - DepositAttributor.ClockSkew;
            var beyond = unfinished[key].Where(u => u.Arrived < covered || !assets.Contains(u.Asset, StringComparer.Ordinal)).ToArray();
            targets.Add(new WatchTarget(key, assets, from, waiting, interval)
            {
                Unfinished = beyond.Length == 0 ? null : ToWindow(beyond)
            });
        }
        return targets;
    }

    private static ReadWindow ToWindow(IEnumerable<UnfinishedGroup> groups)
    {
        var list = groups.ToArray();
        return new ReadWindow(
            list.Select(u => u.Asset).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToArray(),
            list.Min(u => u.Arrived));
    }

    /// <summary>
    /// The deposits that belong to an invoice and whose payment can still change
    /// (<see cref="DepositService.PaymentCanChange"/>): the exchange has not finished them, or it has and
    /// the payment on record is not the one their state calls for. A deposit nobody owns is not among
    /// them (nothing was credited, a person decides about it), and neither is one that was first seen
    /// longer ago than <see cref="DepositFollowPolicy.FollowLimit"/> or that the exchange dates further back
    /// than <see cref="DepositFollowPolicy.FollowReach"/>.
    /// </summary>
    private async Task<IReadOnlyList<UnfinishedGroup>> LoadUnfinishedAsync(ExchangePayDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Looked up on every pass of the watcher, loaded far less often.
        if (_unfinished is { } known && now >= known.LoadedAt && now - known.LoadedAt < UnfinishedListAge)
            return known.Groups;

        var since = now - DepositFollowPolicy.FollowLimit;
        var reach = now - DepositFollowPolicy.FollowReach;
        var rows = await db.Deposits.AsNoTracking()
            .Where(DepositService.PaymentCanChange)
            .Where(d => d.FirstSeen > since && d.Timestamp >= reach)
            .GroupBy(d => new { d.AccountKey, d.Asset })
            .Select(g => new { g.Key.AccountKey, g.Key.Asset, Timestamp = g.Min(d => d.Timestamp), FirstSeen = g.Min(d => d.FirstSeen) })
            .ToListAsync(cancellationToken);
        // A deposit is asked for from the earlier of the exchange's time and the time it was first seen,
        // like a read a person asks for on the deposit's page.
        var groups = rows
            .Select(r => new UnfinishedGroup(r.AccountKey, r.Asset, r.Timestamp < r.FirstSeen ? r.Timestamp : r.FirstSeen))
            .ToArray();
        _unfinished = new UnfinishedList(now, groups);
        return groups;
    }
}
