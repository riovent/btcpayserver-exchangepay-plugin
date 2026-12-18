using System.Collections.Concurrent;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// Reads the assets and networks of the accounts in use again once what is stored got old, so that a network
/// an exchange paused or added shows on the pages and at checkout without anybody pressing Refresh, and so
/// that a transfer to a main account is planned from what its exchange offers now. One account at a time,
/// and slowly where an exchange needs many calls: nobody waits for it. Once a day it also reads again what
/// the exchange lets each of these accounts and its key do.
/// </summary>
public sealed class CatalogueRefresher(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    AccountService accounts,
    CatalogueReader catalogueReader,
    StoreSettingsService storeSettings,
    IStoreGateway stores,
    TimeProvider time,
    ILogger<CatalogueRefresher> logger) : BackgroundService, IBackgroundCatalogueReads
{
    /// <summary>How often the refresher looks for catalogues that got old.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(5);
    /// <summary>
    /// A catalogue older than this is read again. What a store has until it, an exchange or an account is
    /// given another time (<see cref="ExchangePayStoreSettings.CatalogueMaxAgeMinutes"/>).
    /// </summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(ExchangePayStoreSettings.DefaultCatalogueMaxAgeMinutes);
    /// <summary>What an account's key may do is read again when the stored answer is older than this.</summary>
    public static readonly TimeSpan CapabilitiesMaxAge = TimeSpan.FromDays(1);
    /// <summary>The server is left alone while it starts.</summary>
    public static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);
    /// <summary>The wait after a first failed read. It doubles with every further failure.</summary>
    public static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MaxRetry = TimeSpan.FromHours(6);

    private sealed record Failure(int Count, DateTimeOffset At, DateTimeOffset NotBefore);

    private readonly ConcurrentDictionary<string, Failure> _failures = new(StringComparer.Ordinal);
    // The daily read of what a key may do waits after its own failures only. It must never hold back the
    // assets and networks, which checkout shows.
    private readonly ConcurrentDictionary<string, Failure> _capabilityFailures = new(StringComparer.Ordinal);
    // A store BTCPay Server cannot be asked about is asked about again in every pass.
    private readonly FaultLog _storeFaults = new(time);

    /// <summary>When the account is tried again after a failed read. Null when nothing holds it back.</summary>
    internal DateTimeOffset? NotBefore(string accountId) =>
        _failures.TryGetValue(accountId, out var failure) ? failure.NotBefore : null;

    /// <inheritdoc />
    public BackgroundFailures? FailuresOf(string accountId) =>
        _failures.TryGetValue(accountId, out var failure) ? new BackgroundFailures(failure.Count, failure.At) : null;

    /// <summary>When the account is asked again what its key may do after a failed read. Null when nothing holds it back.</summary>
    internal DateTimeOffset? CapabilitiesNotBefore(string accountId) =>
        _capabilityFailures.TryGetValue(accountId, out var failure) ? failure.NotBefore : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, time, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Looking for assets and networks that have to be read again failed");
            }
            try
            {
                await Task.Delay(Tick, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Remembers one more failed read in a row and returns how long the next try waits.</summary>
    private TimeSpan NoteFailure(ConcurrentDictionary<string, Failure> failures, string accountId, Failure? earlier)
    {
        var count = (earlier?.Count ?? 0) + 1;
        var wait = TimeSpan.FromTicks(Math.Min(MaxRetry.Ticks, FirstRetry.Ticks * (1L << Math.Min(count - 1, 10))));
        var now = time.GetUtcNow();
        failures[accountId] = new Failure(count, now, now + wait);
        return wait;
    }

    /// <summary>One pass over the accounts. Returns how many catalogue reads it asked for.</summary>
    internal async Task<int> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        List<(string Id, string StoreId, string Exchange, DateTimeOffset? CatalogueAt, DateTimeOffset? CapabilitiesAt)> inUse;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            // The accounts a payer can be sent to, and the main accounts: the route of a transfer to a main
            // account is planned from its catalogue. A disabled account, or one whose key was refused, is
            // not called for housekeeping.
            inUse = (await db.Accounts.AsNoTracking()
                    .Where(a => a.Enabled && a.AuthFailedAt == null)
                    .Select(a => new { a.Id, a.StoreId, a.Exchange, a.CatalogueAt, a.CapabilitiesAt })
                    .ToListAsync(cancellationToken))
                .Select(a => (a.Id, a.StoreId, a.Exchange, a.CatalogueAt, a.CapabilitiesAt))
                .ToList();
        }

        // What is remembered about accounts that are gone, were disabled or lost their key is dropped.
        var known = inUse.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _failures.Keys)
        {
            if (!known.Contains(id))
                _failures.TryRemove(id, out _);
        }
        foreach (var id in _capabilityFailures.Keys)
        {
            if (!known.Contains(id))
                _capabilityFailures.TryRemove(id, out _);
        }

        var asked = 0;
        var storeExists = new Dictionary<string, bool>(StringComparer.Ordinal);
        var unknownStores = new HashSet<string>(StringComparer.Ordinal);
        // Never read first, then the oldest.
        foreach (var account in inUse.OrderBy(a => a.CatalogueAt ?? DateTimeOffset.MinValue).ThenBy(a => a.Id, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The clock is read for every account: a slow read before this one may have taken minutes.
            var now = time.GetUtcNow();
            _failures.TryGetValue(account.Id, out var failure);
            _capabilityFailures.TryGetValue(account.Id, out var capabilityFailure);
            // How old the assets and networks may get is the store's to say, for an exchange or one account too.
            var maxAge = (await storeSettings.GetForAccountAsync(account.StoreId, account.Exchange, account.Id, cancellationToken)).CatalogueMaxAge;
            var catalogueDue = (account.CatalogueAt is not { } readAt || now - readAt >= maxAge) &&
                               (failure is null || now >= failure.NotBefore);
            // An account that was never asked what its key may do, as every account from before this was
            // stored, is asked in the first pass.
            var capabilitiesDue = (account.CapabilitiesAt is not { } checkedAt || now - checkedAt >= CapabilitiesMaxAge) &&
                                  (capabilityFailure is null || now >= capabilityFailure.NotBefore);
            if (!catalogueDue && !capabilitiesDue)
                continue;
            if (!storeExists.TryGetValue(account.StoreId, out var exists))
            {
                try
                {
                    exists = await stores.FindAsync(account.StoreId, cancellationToken) is not null;
                }
                // A question that gives up by itself is not answered either. Only the server stopping ends the pass.
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Whether the store still exists is not known. Its accounts wait for the next pass; the
                    // accounts of the other stores are read as always.
                    exists = false;
                    unknownStores.Add(account.StoreId);
                    if (_storeFaults.IsNews(account.StoreId))
                        logger.LogError(ex, "Store {StoreId}: BTCPay Server could not be asked whether it still exists, so the assets and networks of its accounts are not read again for now. It is tried again with every pass and logged again after an hour if it lasts.",
                            account.StoreId);
                }
                storeExists[account.StoreId] = exists;
            }
            // The account of a store that was deleted is left alone.
            if (!exists)
                continue;

            var catalogueFailed = false;
            if (catalogueDue)
            {
                asked++;
                if (await catalogueReader.ReadInBackgroundAsync(account.Id, cancellationToken) is null)
                    _failures.TryRemove(account.Id, out _);
                else
                {
                    catalogueFailed = true;
                    var wait = NoteFailure(_failures, account.Id, failure);
                    // The reader logged what went wrong. Here only when it is tried again.
                    logger.LogInformation("Account {AccountId}: its assets and networks are read again in {Wait}", account.Id, wait);
                }
            }
            // An exchange that has just failed is not asked a second question in the same pass.
            if (capabilitiesDue && !catalogueFailed)
            {
                if (await accounts.RefreshCapabilitiesInBackgroundAsync(account.Id, cancellationToken) is null)
                    _capabilityFailures.TryRemove(account.Id, out _);
                else
                {
                    var wait = NoteFailure(_capabilityFailures, account.Id, capabilityFailure);
                    logger.LogInformation("Account {AccountId}: what its key may do is read again in {Wait}", account.Id, wait);
                }
            }
        }
        _storeFaults.KeepOnly(unknownStores);
        return asked;
    }
}
