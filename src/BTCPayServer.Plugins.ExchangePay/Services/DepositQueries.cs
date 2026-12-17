using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>Which deposits of a store to list.</summary>
public sealed record DepositFilter
{
    public string? AccountId { get; init; }
    /// <summary>
    /// Only deposits on this exchange account, through whichever of the store's account rows they were
    /// first read. A page names an account by this, because it shows a deposit's account by it.
    /// </summary>
    public string? AccountKey { get; init; }
    public string? Asset { get; init; }
    public string? InvoiceId { get; init; }
    /// <summary>
    /// Only the deposits this text names: the deposits of the invoice with exactly this id, and the deposit
    /// with exactly this id at the exchange on one of the store's accounts. Exact because each of the two
    /// is then one look into an index, however many deposits there are; a part of an id is not searched for.
    /// </summary>
    public string? Search { get; init; }
    public AttributionKind? Attribution { get; init; }
    /// <summary>True: only deposits that belong to an invoice. False: only deposits nobody owns.</summary>
    public bool? Owned { get; init; }
    public DepositState? State { get; init; }
    /// <summary>True: only deposits a person set aside. False: only the others.</summary>
    public bool? SetAside { get; init; }
    /// <summary>Only deposits that wait for this (<see cref="DepositOutlook.NeedOf"/>).</summary>
    public DepositNeed? Need { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public int Skip { get; init; }
    public int Take { get; init; } = 50;
}

/// <summary>
/// What the store's pages ask about the deposits read from its exchange accounts: lists and counts of
/// them, one deposit, what a deposit still waits for, and the invoices a person most likely means for
/// one. Everything here only reads; nothing here changes a deposit.
/// </summary>
public sealed class DepositQueries(IDbContextFactory<ExchangePayDbContext> dbFactory, TimeProvider time)
{
    public const int MaxPageSize = 200;
    /// <summary>
    /// The largest page of a list of deposits (<see cref="ListAsync"/>). A caller may ask for one deposit
    /// more than its page holds: that one tells it that another page follows, without counting the list.
    /// </summary>
    public const int MaxListPageSize = 500;

    /// <summary>
    /// The deposits a store may see, newest first: the ones credited to its invoices, and the ownerless ones
    /// on its exchange accounts.
    /// </summary>
    public async Task<IReadOnlyList<DepositData>> ListAsync(string storeId, DepositFilter? filter = null, CancellationToken cancellationToken = default)
    {
        filter ??= new DepositFilter();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = Filter(Visible(db, storeId), filter, await SearchedAccountsAsync(db, storeId, filter, cancellationToken));
        return await query
            .OrderByDescending(d => d.FirstSeen).ThenBy(d => d.Id)
            .Skip(Math.Max(0, filter.Skip)).Take(Math.Clamp(filter.Take, 1, MaxListPageSize + 1))
            .ToListAsync(cancellationToken);
    }

    public async Task<int> CountAsync(string storeId, DepositFilter? filter = null, CancellationToken cancellationToken = default)
    {
        filter ??= new DepositFilter();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await Filter(Visible(db, storeId), filter, await SearchedAccountsAsync(db, storeId, filter, cancellationToken))
            .CountAsync(cancellationToken);
    }

    /// <summary>
    /// The store's exchange accounts, read only for a search (<see cref="DepositFilter.Search"/>): the
    /// exchange's id of a deposit is unique within its account and indexed together with it, so the search
    /// names the accounts it looks in.
    /// </summary>
    private static async Task<string[]> SearchedAccountsAsync(ExchangePayDbContext db, string storeId, DepositFilter filter,
        CancellationToken cancellationToken) =>
        string.IsNullOrEmpty(filter.Search)
            ? []
            : await db.Accounts.AsNoTracking().Where(a => a.StoreId == storeId).Select(a => a.AccountKey).Distinct().ToArrayAsync(cancellationToken);

    /// <summary>
    /// Deposits on the store's accounts that no invoice owns and no person set aside: the list a person
    /// decides from.
    /// </summary>
    public Task<IReadOnlyList<DepositData>> ListUnmatchedAsync(string storeId, int skip = 0, int take = 50, CancellationToken cancellationToken = default) =>
        ListAsync(storeId, new DepositFilter { Owned = false, SetAside = false, Skip = skip, Take = take }, cancellationToken);

    public async Task<DepositData?> GetAsync(string storeId, string depositId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await Visible(db, storeId).FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
    }

    internal static IQueryable<DepositData> Visible(ExchangePayDbContext db, string storeId)
    {
        var keys = db.Accounts.Where(a => a.StoreId == storeId).Select(a => a.AccountKey);
        return db.Deposits.AsNoTracking()
            .Where(d => d.StoreId == storeId || (d.StoreId == null && keys.Contains(d.AccountKey)));
    }

    /// <param name="searchedAccounts">The exchange accounts a search looks in (<see cref="SearchedAccountsAsync"/>).</param>
    private static IQueryable<DepositData> Filter(IQueryable<DepositData> query, DepositFilter filter, string[]? searchedAccounts = null)
    {
        if (filter.AccountId is { } accountId)
            query = query.Where(d => d.AccountId == accountId);
        if (filter.AccountKey is { } accountKey)
            query = query.Where(d => d.AccountKey == accountKey);
        if (!string.IsNullOrEmpty(filter.Search))
        {
            var text = filter.Search;
            var keys = searchedAccounts ?? [];
            // Both sides are equalities on the first columns of an index (the invoice id; the account
            // with the exchange's id), so PostgreSQL looks both up and reads no other deposit.
            query = query.Where(d => d.InvoiceId == text || (keys.Contains(d.AccountKey) && d.DepositId == text));
        }
        if (filter.Asset is { } asset)
        {
            asset = asset.ToUpperInvariant();
            query = query.Where(d => d.Asset == asset);
        }
        if (filter.InvoiceId is { } invoiceId)
            query = query.Where(d => d.InvoiceId == invoiceId);
        if (filter.Attribution is { } attribution)
            query = query.Where(d => d.Attribution == attribution);
        if (filter.Owned is { } owned)
            query = owned ? query.Where(d => d.InvoiceId != null) : query.Where(d => d.InvoiceId == null);
        if (filter.State is { } state)
            query = query.Where(d => d.State == state);
        if (filter.SetAside is { } setAside)
            query = setAside ? query.Where(d => d.SetAsideAt != null) : query.Where(d => d.SetAsideAt == null);
        // The same three answers as DepositOutlook.NeedOf, asked of the database.
        query = filter.Need switch
        {
            DepositNeed.Payment => query.Where(d => d.InvoiceId != null && d.PaymentId == null &&
                                                    (d.State == DepositState.Settled || d.State == DepositState.Failed)),
            DepositNeed.Read => query.Where(DepositService.PaymentCanChange),
            DepositNeed.Nothing => query.Where(d => d.InvoiceId == null ||
                                                    (d.PaymentId != null &&
                                                     ((d.State == DepositState.Settled && d.PaymentStatus == nameof(RecordedPaymentStatus.Settled)) ||
                                                      (d.State == DepositState.Failed && d.PaymentStatus == nameof(RecordedPaymentStatus.Unaccounted))))),
            _ => query
        };
        if (filter.From is { } from)
        {
            from = from.ToUniversalTime();
            query = query.Where(d => d.FirstSeen >= from);
        }
        if (filter.To is { } to)
        {
            to = to.ToUniversalTime();
            query = query.Where(d => d.FirstSeen <= to);
        }
        return query;
    }

    /// <summary>
    /// What each of the given deposits still waits for and what the server does about it by itself
    /// (<see cref="DepositOutlook"/>), by deposit row id. Asks the database only when one of them waits
    /// for something: which of their exchange accounts have a key that works, and what the watcher reads
    /// those accounts for on behalf of invoices.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, DepositOutlook>> OutlookAsync(IReadOnlyCollection<DepositData> rows,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var now = time.GetUtcNow();
        var usable = new HashSet<string>(StringComparer.Ordinal);
        var reads = new Dictionary<string, InvoiceReads>(StringComparer.Ordinal);
        var keys = rows.Where(d => DepositOutlook.NeedOf(d) != DepositNeed.Nothing).Select(d => d.AccountKey)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (keys.Length > 0)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            // The same two questions the watcher asks when it decides which accounts to read.
            usable.UnionWith(await db.Accounts.AsNoTracking()
                .Where(a => keys.Contains(a.AccountKey) && a.AuthFailedAt == null)
                .Select(a => a.AccountKey).Distinct().ToListAsync(cancellationToken));
            var groups = await db.Reservations.AsNoTracking()
                .Where(r => keys.Contains(r.AccountKey) && r.Address != null && (r.Active || r.LateUntil > now))
                .GroupBy(r => new { r.AccountKey, r.Asset })
                .Select(g => new { g.Key.AccountKey, g.Key.Asset, From = g.Min(r => r.From) })
                .ToListAsync(cancellationToken);
            foreach (var account in groups.GroupBy(g => g.AccountKey, StringComparer.Ordinal))
                reads[account.Key] = new InvoiceReads(account.Select(g => g.Asset).ToHashSet(StringComparer.Ordinal), account.Min(g => g.From));
        }
        var result = new Dictionary<string, DepositOutlook>(StringComparer.Ordinal);
        foreach (var row in rows)
            result[row.Id] = DepositOutlook.Of(row, now, usable.Contains(row.AccountKey), reads.GetValueOrDefault(row.AccountKey));
        return result;
    }

    /// <summary>
    /// How many of the store's deposits that wait for <paramref name="need"/> the watcher does nothing for
    /// by itself: the ones whose <see cref="DepositOutlook.Until"/> is null, counted by the database. A read
    /// of the account for an invoice can still return such a deposit (<see cref="DepositOutlook.WithInvoiceReads"/>).
    /// </summary>
    public async Task<int> CountLeftAloneAsync(string storeId, DepositNeed need, CancellationToken cancellationToken = default)
    {
        if (need is not (DepositNeed.Payment or DepositNeed.Read))
            return 0;
        // DepositOutlook.Of, which says what the watcher does: both of its bounds count from the first read.
        var now = time.GetUtcNow();
        var since = now - DepositFollowPolicy.FollowLimit;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var waiting = Filter(Visible(db, storeId), new DepositFilter { Need = need });
        // A missing payment is written from what is stored: no key is needed for that.
        if (need == DepositNeed.Payment)
            return await waiting.Where(d => d.FirstSeen <= since).CountAsync(cancellationToken);
        var reach = now - DepositFollowPolicy.FollowReach;
        // An account is read while any store has a key for it that the exchange did not refuse.
        var usable = db.Accounts.Where(a => a.AuthFailedAt == null).Select(a => a.AccountKey);
        return await waiting
            .Where(d => !(d.FirstSeen > since && d.Timestamp >= reach && usable.Contains(d.AccountKey)))
            .CountAsync(cancellationToken);
    }

    /// <summary>How far back from a deposit an invoice may have asked for it and still be suggested.</summary>
    public static readonly TimeSpan CandidateReach = TimeSpan.FromDays(7);

    /// <summary>
    /// The reservations of the store's invoices that asked for the deposit's asset in the days before it
    /// arrived, newest first and one per invoice: the invoices a person most likely means. A suggestion,
    /// never a decision.
    /// </summary>
    public async Task<IReadOnlyList<ReservationData>> FindCandidatesAsync(string storeId, DepositData deposit, int take = 10,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deposit);
        var arrived = DepositAttributor.Effective(deposit.ToFacts());
        var from = arrived - CandidateReach;
        var to = arrived + DepositAttributor.ClockSkew;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Reservations.AsNoTracking()
            .Where(r => r.StoreId == storeId && r.Asset == deposit.Asset && r.Address != null && r.From >= from && r.From <= to)
            .OrderByDescending(r => r.From).ThenBy(r => r.Id)
            .Take(MaxPageSize)
            .ToListAsync(cancellationToken);
        return rows
            .GroupBy(r => r.InvoiceId, StringComparer.Ordinal)
            // The reservation on the account the deposit arrived in says most about the invoice.
            .Select(g => g.OrderByDescending(r => r.AccountKey == deposit.AccountKey).ThenByDescending(r => r.From).First())
            .OrderByDescending(r => r.From).ThenBy(r => r.Id, StringComparer.Ordinal)
            .Take(Math.Clamp(take, 1, MaxPageSize))
            .ToArray();
    }

    /// <summary>The assets invoices of the store have asked for through this plugin, each named once.</summary>
    public async Task<IReadOnlyList<string>> ReservedAssetsAsync(string storeId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // Asked one asset at a time, each time for the first one after the asset found last: every answer
        // is one look into an index, so this costs as much as the store has assets. "Which assets" asked in
        // one statement goes through every reservation the store ever had, and this is asked for every look
        // at the deposits.
        var assets = new List<string>();
        var found = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var query = db.Reservations.AsNoTracking().Where(r => r.StoreId == storeId);
            if (assets.Count > 0)
            {
                var last = assets[^1];
                query = query.Where(r => string.Compare(r.Asset, last) > 0);
            }
            var next = await query.OrderBy(r => r.Asset).Select(r => r.Asset).FirstOrDefaultAsync(cancellationToken);
            // An asset named twice would mean the database orders texts in a way that cannot be walked: stop then.
            if (next is null || !found.Add(next))
                return assets;
            assets.Add(next);
        }
    }
}
