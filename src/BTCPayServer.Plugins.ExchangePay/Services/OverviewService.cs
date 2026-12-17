using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Reservations;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// A deposit that belongs to an invoice of the store and waits for a read of its exchange account
/// (<see cref="DepositNeed.Read"/>): what the invoice gets for it can still change, because the exchange
/// has not finished the deposit, or it has and the payment on record has not followed. The deposits page
/// lists the same deposits as its list of the unfinished ones.
/// </summary>
public sealed record UnfinishedDeposit
{
    public required string Id { get; init; }
    public required string ExchangeName { get; init; }
    /// <summary>The label of the store's account the deposit is on. Null when the store no longer has that account.</summary>
    public string? AccountLabel { get; init; }
    public required string Asset { get; init; }
    public required decimal Amount { get; init; }
    /// <summary>How the deposit stands at the exchange.</summary>
    public DepositState State { get; init; }
    /// <summary>
    /// The exchange has finished the deposit, as received (<see cref="DepositState.Settled"/>) or as rejected
    /// or returned (<see cref="DepositState.Failed"/>); the invoice's payment still says something else.
    /// </summary>
    public bool PaymentBehind { get; init; }
    public required string InvoiceId { get; init; }
    public DateTimeOffset FirstSeen { get; init; }
    /// <summary>
    /// What the server does about it by itself: the answer the deposits page gives for the same deposit
    /// (<see cref="DepositQueries.OutlookAsync"/>).
    /// </summary>
    public required DepositOutlook Outlook { get; init; }
    /// <summary>The watcher reads the deposit's account for the sake of this deposit.</summary>
    public bool Followed => Outlook.Until is not null;
}

/// <summary>The deposits of a store a person may want to look at.</summary>
/// <param name="Waiting">Deposits no invoice was credited with and nobody set aside.</param>
/// <param name="Unwritten">
/// Deposits of an invoice that are final at the exchange and have no payment on record
/// (<see cref="DepositNeed.Payment"/>). The number of the deposits page's list of the payments not written.
/// </param>
/// <param name="UnwrittenLeftAlone">
/// Of <paramref name="Unwritten"/>: the ones the watcher no longer tries to write the payment of from what
/// is stored. A read of the account for an invoice that returns such a deposit still tries.
/// </param>
/// <param name="Unfinished">
/// Deposits of an invoice that wait for a read of their account: see <see cref="UnfinishedDeposit"/>. The
/// number of the deposits page's list of the unfinished ones.
/// </param>
/// <param name="NotFollowed">
/// Of <paramref name="Unfinished"/>: the ones the watcher makes no read for (<see cref="UnfinishedDeposit.Followed"/>
/// is false). A read of the account for an invoice may still return such a deposit.
/// </param>
/// <param name="Newest">The newest of <paramref name="Unfinished"/>, at most <see cref="OverviewService.MaxUnfinishedListed"/>.</param>
public sealed record DepositsOverview(int Waiting, int Unwritten, int UnwrittenLeftAlone, int Unfinished, int NotFollowed,
    IReadOnlyList<UnfinishedDeposit> Newest);

/// <summary>How the push connection of an account stands, in the words a page needs.</summary>
public enum PushConnection
{
    /// <summary>No invoice waits on the account: no connection is kept.</summary>
    Idle,
    /// <summary>The account's key was refused or can't be read: no connection is tried until the key is saved again.</summary>
    Off,
    Connected,
    /// <summary>A client runs and has no connection right now; it keeps trying.</summary>
    Connecting,
    /// <summary>The client gave up; a new one is started later.</summary>
    Paused,
    /// <summary>An invoice waits on the account, but no connection could be set up.</summary>
    Unavailable
}

/// <summary>The push connection of an account. Only there for an account whose exchange has one.</summary>
/// <param name="Problem">The last problem, as <see cref="IPushConnections.LastError"/> hands it out: without any part of a key.</param>
/// <param name="EndedInARow">With <see cref="PushConnection.Paused"/>: how often in a row a client gave up.</param>
/// <param name="NextStart">With <see cref="PushConnection.Paused"/>: when the next client is started at the earliest, once that is known.</param>
public sealed record PushStatus(PushConnection Connection, string? Problem, int EndedInARow, DateTimeOffset? NextStart);

/// <summary>One exchange account of a store as the overview shows it. Nothing of its key but the fact that it is usable.</summary>
public sealed record AccountStatus
{
    public required string Id { get; init; }
    public required string ExchangeName { get; init; }
    public required string Label { get; init; }
    public bool Enabled { get; init; }
    /// <summary>The exchange refused the key; the account is not read until the key is saved again.</summary>
    public bool KeyRefused { get; init; }
    /// <summary>The stored key can't be read on this server any more.</summary>
    public bool KeyUnreadable { get; init; }
    /// <summary>When the assets and networks of the account were last read.</summary>
    public DateTimeOffset? CatalogueAt { get; init; }
    /// <summary>The server reads the assets and networks again by itself: it does for an account payers can be sent to.</summary>
    public bool CatalogueKept { get; init; }
    /// <summary>The last problem is that the assets and networks could not be read.</summary>
    public bool CatalogueFailed { get; init; }
    /// <summary>When the deposit history was last read.</summary>
    public DateTimeOffset? LastReadAt { get; init; }
    /// <summary>The last problem of the account, as the account service stored it: free of key text.</summary>
    public string? LastError { get; init; }
    public DateTimeOffset? LastErrorAt { get; init; }
    /// <summary>Null when the account's exchange has no push connection.</summary>
    public PushStatus? Push { get; init; }
}

/// <summary>A claim an invoice of the store holds.</summary>
/// <param name="NetworkName">Set when the claim is for one network only.</param>
/// <param name="Amount">Set when the claim is for one amount only.</param>
public sealed record HeldClaim(string InvoiceId, string? NetworkName, decimal? Amount);

/// <summary>
/// Why no new invoice of the store is sent to an account something is still held on. An invoice keeps the
/// account it got until it ends, whatever happens to the account in the meantime.
/// </summary>
public enum HeldAccountLimit
{
    /// <summary>A new invoice can be sent to it: it is one of the accounts <see cref="AssetLoad.Accounts"/> counts.</summary>
    None,
    /// <summary>The store no longer has the account.</summary>
    Removed,
    Disabled,
    /// <summary>The exchange refused the account's key.</summary>
    KeyRefused,
    /// <summary>The account receives, and does not take the asset on a network the store accepts.</summary>
    AssetNotTaken,
    /// <summary>The account is not one payers are sent to.</summary>
    NotReceiving
}

/// <summary>What is held on one account for one asset right now.</summary>
/// <param name="AccountId">Null when the claims are on an account the store no longer has.</param>
/// <param name="Own">
/// The claims of this store's invoices, the ones held longest first: at most
/// <see cref="OverviewService.MaxHeldListed"/> of them, however many there are.
/// </param>
/// <param name="OtherStore">Another store that connected the same exchange account holds a claim. Nothing more is known here.</param>
/// <param name="Limit">Why no new invoice is sent to the account, when none is.</param>
public sealed record AccountLoad(string? AccountId, string Label, string ExchangeName, IReadOnlyList<HeldClaim> Own, bool OtherStore,
    HeldAccountLimit Limit = HeldAccountLimit.None)
{
    /// <summary>How many claims this store's invoices hold on the account for the asset: all of them, counted.</summary>
    public int OwnCount { get; init; }
}

/// <summary>How busy the store's accounts are for one asset.</summary>
public sealed record AssetLoad
{
    public required string Asset { get; init; }
    /// <summary>The accounts a payer of the asset can be sent to: they receive, and take it on a network the store accepts.</summary>
    public int Accounts { get; init; }
    /// <summary>Of <see cref="Accounts"/>: the ones something is held on for the asset.</summary>
    public int Waiting { get; init; }
    /// <summary>The invoices of this store that hold a claim for the asset.</summary>
    public int Invoices { get; init; }
    /// <summary>
    /// The networks no account is free on for a new invoice of this store, by name. Empty when a payer gets
    /// an address on every network, and also when there is no account at all.
    /// </summary>
    public IReadOnlyList<string> BusyNetworks { get; init; } = [];
    /// <summary>No account is free on any network: an invoice that holds none gets no address for the asset.</summary>
    public bool Full { get; init; }
    /// <summary>
    /// A payer of the asset has several networks to choose from. Only then does the payer read the plugin's
    /// own answer when no account is free: it comes back from the choice of a network. With a single
    /// network BTCPay Server asks for the address while it opens the asset, writes the answer to the
    /// invoice's log and shows the payer no address.
    /// </summary>
    public bool SeveralNetworks { get; init; }
    /// <summary>
    /// Exact amounts only: the highest amount step an invoice of the store was moved to, counted from 1 (the
    /// plain amount). Null when no invoice of the store waits with an exact amount.
    /// </summary>
    public int? HighestStep { get; init; }
    /// <summary>
    /// Exact amounts only: the most amount steps an account that takes the asset allows. The store's number,
    /// or a higher one that an exchange or an account has of its own.
    /// </summary>
    public int MaxAmountSlots { get; init; }
    /// <summary>
    /// The accounts something is held on, the store's own order first. <see cref="Waiting"/> of them are
    /// among <see cref="Accounts"/>; the others carry the reason why no new invoice is sent to them.
    /// </summary>
    public IReadOnlyList<AccountLoad> Held { get; init; } = [];
}

/// <summary>What the store's invoices hold, read with the settings the next invoice would get.</summary>
/// <param name="Scope">The store's rule for what an invoice holds.</param>
/// <param name="MaxAmountSlots">The store's number of amount steps.</param>
/// <param name="OwnRules">
/// True when the rule or the number of steps that holds for an account that receives is not the store's,
/// because the account or its exchange has one of its own that does something else there: what the page
/// says about the store's does not hold for every account then.
/// </param>
public sealed record LoadOverview(MatchMode Mode, LockScope Scope, int MaxAmountSlots, IReadOnlyList<AssetLoad> Assets)
{
    public bool OwnRules { get; init; }
}

/// <summary>
/// What the overview page of a store reads: nothing here writes, asks an exchange or changes what a
/// background service does.
/// </summary>
public sealed class OverviewService(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    DepositQueries deposits,
    IPushConnections push)
{
    /// <summary>How many unfinished deposits the page lists. The count beside the list is always the whole number.</summary>
    public const int MaxUnfinishedListed = 20;
    /// <summary>
    /// How many of its invoices the page names for one account and one asset. A busy store has hundreds
    /// of invoices open at once; the number beside the names is always the whole number.
    /// </summary>
    public const int MaxHeldListed = 5;

    // ---- Deposits --------------------------------------------------------------------------------

    public async Task<DepositsOverview> DepositsAsync(string storeId, IReadOnlyList<AccountView> accounts, CancellationToken cancellationToken = default)
    {
        // Every number is counted by the list of the deposits page that it leads to, so the number here is
        // the number there.
        var waiting = await deposits.CountAsync(storeId, new DepositFilter { Owned = false, SetAside = false }, cancellationToken);
        // The ones the watcher leaves alone are counted for what they are, not as what is left of two numbers
        // read one after the other, and a part is never shown larger than the whole: deposits arrive
        // between two readings.
        var unwritten = await deposits.CountAsync(storeId, new DepositFilter { Need = DepositNeed.Payment }, cancellationToken);
        var unwrittenLeftAlone = unwritten == 0
            ? 0
            : Math.Min(unwritten, await deposits.CountLeftAloneAsync(storeId, DepositNeed.Payment, cancellationToken));
        var unfinished = new DepositFilter { Need = DepositNeed.Read, Take = MaxUnfinishedListed };
        var count = await deposits.CountAsync(storeId, unfinished, cancellationToken);
        if (count == 0)
            return new DepositsOverview(waiting, unwritten, unwrittenLeftAlone, 0, 0, []);

        var notFollowed = await deposits.CountLeftAloneAsync(storeId, DepositNeed.Read, cancellationToken);
        var rows = await deposits.ListAsync(storeId, unfinished, cancellationToken);
        var outlooks = await deposits.OutlookAsync(rows, cancellationToken);

        var byKey = ByKey(accounts);
        return new DepositsOverview(waiting, unwritten, unwrittenLeftAlone, count, Math.Min(count, notFollowed), rows.Select(d =>
        {
            byKey.TryGetValue(d.AccountKey, out var account);
            var exchangeId = d.AccountKey.Split(':')[0];
            return new UnfinishedDeposit
            {
                Id = d.Id,
                ExchangeName = account?.ExchangeName ?? ExchangeRegistry.Find(exchangeId)?.DisplayName ?? exchangeId,
                AccountLabel = account?.Label,
                Asset = d.Asset,
                Amount = d.Amount,
                State = d.State,
                PaymentBehind = d.State is DepositState.Settled or DepositState.Failed,
                InvoiceId = d.InvoiceId!,
                FirstSeen = d.FirstSeen,
                Outlook = outlooks[d.Id]
            };
        }).ToArray());
    }

    // ---- Accounts --------------------------------------------------------------------------------

    /// <summary>Reads no database and no exchange: what the account service returned, and what the push hub knows.</summary>
    public IReadOnlyList<AccountStatus> Accounts(IReadOnlyList<AccountView> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        return accounts.Select(account => new AccountStatus
        {
            Id = account.Id,
            ExchangeName = account.ExchangeName,
            Label = account.Label,
            Enabled = account.Enabled,
            KeyRefused = account.AuthFailedAt is not null,
            KeyUnreadable = account.ApiKeyHint is null,
            CatalogueAt = account.CatalogueAt,
            CatalogueKept = account.CanReceive,
            CatalogueFailed = account.LastError is { } error && error.StartsWith(CatalogueReader.ErrorPrefix, StringComparison.Ordinal),
            LastReadAt = account.LastReadAt,
            LastError = string.IsNullOrWhiteSpace(account.LastError) ? null : account.LastError,
            LastErrorAt = account.LastErrorAt,
            Push = Push(account)
        }).ToArray();
    }

    private PushStatus? Push(AccountView account)
    {
        if (!HasPush(account))
            return null;
        // The push hub leaves such an account alone, whether an invoice waits on it or not.
        if (account.AuthFailedAt is not null)
            return new PushStatus(PushConnection.Off, null, 0, null);
        var snapshot = push.Snapshot(account.AccountKey);
        // The only text about the connection a page gets: it is handed out without key text.
        var problem = push.LastError(account.AccountKey);
        var connection = snapshot.Phase switch
        {
            PushPhase.Running => push.IsConnected(account.AccountKey) ? PushConnection.Connected : PushConnection.Connecting,
            PushPhase.Paused => PushConnection.Paused,
            PushPhase.Unavailable => PushConnection.Unavailable,
            _ => PushConnection.Idle
        };
        return new PushStatus(connection, problem, connection == PushConnection.Paused ? snapshot.EndedInARow : 0,
            connection == PushConnection.Paused ? snapshot.NextStart : null);
    }

    /// <summary>True when the exchange pushes deposits and has an address for that in the account's region.</summary>
    internal static bool HasPush(AccountView account)
    {
        if (ExchangeRegistry.Find(account.Exchange) is not { CreatePushClient: not null } descriptor)
            return false;
        try
        {
            return descriptor.ResolveRegion(account.Region).WebSocketBase is not null;
        }
        catch (ArgumentException)
        {
            // A region this version does not know: nothing can be connected for it.
            return false;
        }
    }

    // ---- Load ------------------------------------------------------------------------------------

    /// <param name="accounts">Every account of the store, in the store's order.</param>
    /// <param name="assets">The store's assets as <see cref="StoreAssets.Describe"/> gives them.</param>
    /// <param name="names">What the store calls its networks.</param>
    public async Task<LoadOverview> LoadAsync(string storeId, ExchangePayStoreSettings settings, IReadOnlyList<AccountView> accounts,
        IReadOnlyList<StoreAsset> assets, NameBook names, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(names);
        var keys = accounts.Select(a => a.AccountKey).Distinct(StringComparer.Ordinal).ToArray();
        List<HeldShape> shapes;
        Dictionary<string, int> invoices;
        List<ListedClaim> listed;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            // A claim is on the exchange account, whichever store's invoice holds it: the same rows the
            // reservation service looks at before it hands out an account. And the store's own claims on an
            // account it has since removed are still its claims.
            // What the page says about them depends on what kinds of claims there are and how many, not on
            // each of them, so the database counts them by kind: the answer is as long as the store has
            // accounts, assets and networks, however many invoices are open.
            shapes = await db.Reservations.AsNoTracking()
                .Where(r => r.Active && (keys.Contains(r.AccountKey) || r.StoreId == storeId))
                .GroupBy(r => new { r.AccountKey, r.Asset, r.ClaimNetworkId, EveryAmount = r.ClaimAmount == null, Own = r.StoreId == storeId, r.Mode })
                .Select(g => new HeldShape(g.Key.AccountKey, g.Key.Asset, g.Key.ClaimNetworkId, g.Key.EveryAmount, g.Key.Own, g.Key.Mode,
                    g.Count(), g.Max(r => r.AmountSlot)))
                .ToListAsync(cancellationToken);
            invoices = (await db.Reservations.AsNoTracking()
                    .Where(r => r.Active && r.StoreId == storeId)
                    .GroupBy(r => r.Asset)
                    .Select(g => new { Asset = g.Key, Invoices = g.Select(r => r.InvoiceId).Distinct().Count() })
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => x.Asset, x => x.Invoices, StringComparer.OrdinalIgnoreCase);
            // The invoices the page names: for each account and asset the few that have held their claim longest.
            var own = db.Reservations.AsNoTracking().Where(r => r.Active && r.StoreId == storeId);
            listed = await own.Select(r => new { r.AccountKey, r.Asset }).Distinct()
                .SelectMany(on => own.Where(r => r.AccountKey == on.AccountKey && r.Asset == on.Asset)
                    .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Take(MaxHeldListed))
                .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
                .Select(r => new ListedClaim(r.AccountKey, r.Asset, r.InvoiceId, r.ClaimNetworkId, r.NetworkId, r.Chain, r.ClaimAmount))
                .ToListAsync(cancellationToken);
        }

        var byKey = ByKey(accounts);
        var receiving = accounts.Where(a => a.CanReceive).ToArray();
        // What holds for each account that receives: the store's values, its exchange's or its own.
        var forAccount = receiving.ToDictionary(a => a.Id, a => settings.EffectiveFor(a.Exchange, a.Id), StringComparer.Ordinal);
        var shown = assets.Where(a => a.Accepted).Select(a => a.Asset.Code)
            .Concat(shapes.Where(c => c.Own).Select(c => c.Asset))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var result = new List<AssetLoad>();
        // The store's assets first and in their order, then whatever else its invoices still hold.
        foreach (var code in assets.Select(a => a.Asset.Code).Where(c => shown.Contains(c, StringComparer.OrdinalIgnoreCase))
                     .Concat(shown.Where(c => !assets.Any(a => string.Equals(a.Asset.Code, c, StringComparison.OrdinalIgnoreCase)))))
        {
            var asset = assets.FirstOrDefault(a => string.Equals(a.Asset.Code, code, StringComparison.OrdinalIgnoreCase));
            var claims = shapes.Where(c => string.Equals(c.Asset, code, StringComparison.OrdinalIgnoreCase)).ToArray();
            var payable = asset is { Accepted: true } ? asset.Payable : [];
            // One exchange account connected twice is still one account a payer can be sent to.
            var takers = receiving
                .Where(a => payable.Any(n => NetworkOptions.Find(a.Catalogue, code, n.Id) is not null))
                .DistinctBy(a => a.AccountKey, StringComparer.Ordinal)
                .ToArray();

            var busy = new List<string>();
            foreach (var network in payable)
            {
                var onNetwork = takers.Where(a => NetworkOptions.Find(a.Catalogue, code, network.Id) is not null).ToArray();
                if (onNetwork.Length > 0 && onNetwork.All(a => !IsFree(a, code, network.Id, forAccount[a.Id], claims)))
                    busy.Add(network.Name);
            }

            var exact = claims.Where(c => c.Own && c.Mode == MatchMode.ExactAmount).ToArray();
            result.Add(new AssetLoad
            {
                Asset = code,
                Accounts = takers.Length,
                Waiting = takers.Count(a => claims.Any(c => c.AccountKey == a.AccountKey)),
                Invoices = invoices.GetValueOrDefault(code),
                BusyNetworks = busy,
                Full = payable.Count > 0 && takers.Length > 0 && busy.Count == payable.Count,
                SeveralNetworks = payable.Count > 1,
                HighestStep = exact.Length > 0 ? exact.Max(c => c.HighestSlot) + 1 : null,
                MaxAmountSlots = takers.Length == 0 ? settings.MaxAmountSlots : takers.Max(a => forAccount[a.Id].MaxAmountSlots),
                Held = claims.GroupBy(c => c.AccountKey, StringComparer.Ordinal)
                    .Select(group =>
                    {
                        byKey.TryGetValue(group.Key, out var account);
                        var exchangeId = group.Key.Split(':')[0];
                        return (Account: account, Load: new AccountLoad(
                            account?.Id,
                            account?.Label ?? "",
                            account?.ExchangeName ?? ExchangeRegistry.Find(exchangeId)?.DisplayName ?? exchangeId,
                            listed.Where(r => r.AccountKey == group.Key && string.Equals(r.Asset, code, StringComparison.OrdinalIgnoreCase))
                                .Select(r => new HeldClaim(r.InvoiceId,
                                    r.ClaimNetworkId is null ? null : names.Network(r.NetworkId, r.Chain),
                                    r.ClaimAmount))
                                .ToArray(),
                            group.Any(c => !c.Own),
                            takers.Any(a => a.AccountKey == group.Key) ? HeldAccountLimit.None : Limit(accounts, group.Key))
                        {
                            OwnCount = group.Where(c => c.Own).Sum(c => c.Count)
                        });
                    })
                    .OrderBy(x => x.Account is null ? int.MaxValue : x.Account.Priority)
                    .ThenBy(x => x.Load.Label, StringComparer.OrdinalIgnoreCase)
                    .Select(x => x.Load)
                    .ToArray()
            });
        }
        return new LoadOverview(settings.Mode, settings.LockScope, settings.MaxAmountSlots, result)
        {
            // A rule that comes to the same for the account's exchange is not one of its own here: the
            // sentence about the store's rule holds for that account as it stands.
            OwnRules = receiving.Any(a => ScopeFor(a, forAccount[a.Id]) != ScopeFor(a, settings) ||
                                          (settings.Mode == MatchMode.ExactAmount && forAccount[a.Id].MaxAmountSlots != settings.MaxAmountSlots))
        };
    }

    /// <summary>
    /// The active claims of one kind on one exchange account for one asset, counted by the database.
    /// </summary>
    /// <param name="ClaimNetworkId">The network the claims are for. Null: every network.</param>
    /// <param name="EveryAmount">True when the claims are for every amount, false when each is for one amount.</param>
    /// <param name="Own">True for the claims of this store's invoices.</param>
    /// <param name="HighestSlot">The highest amount step among them, counted from 0.</param>
    private sealed record HeldShape(string AccountKey, string Asset, string? ClaimNetworkId, bool EveryAmount, bool Own, MatchMode Mode,
        int Count, int HighestSlot);

    /// <summary>A claim of one of the store's invoices that the page names.</summary>
    private sealed record ListedClaim(string AccountKey, string Asset, string InvoiceId, string? ClaimNetworkId, string NetworkId, string Chain,
        decimal? ClaimAmount);

    /// <summary>
    /// Why no new invoice is sent to an exchange account that is not among the ones that take the asset. One
    /// exchange account connected twice is one account here too: what holds for the best of the two counts.
    /// </summary>
    private static HeldAccountLimit Limit(IReadOnlyList<AccountView> accounts, string accountKey)
    {
        var same = accounts.Where(a => a.AccountKey == accountKey).ToArray();
        if (same.Length == 0)
            return HeldAccountLimit.Removed;
        if (same.Any(a => a.CanReceive))
            return HeldAccountLimit.AssetNotTaken;
        if (!same.Any(a => a.Enabled))
            return HeldAccountLimit.Disabled;
        return same.Any(a => a.Enabled && a.Role == AccountRole.Receive) ? HeldAccountLimit.KeyRefused : HeldAccountLimit.NotReceiving;
    }

    /// <summary>
    /// Whether the next invoice of the store could get this account for the asset on the network, by the
    /// rules the allocator applies. With exact amounts only a claim on every amount keeps an account
    /// from taking one more invoice; which amount the next invoice asks for is not known here.
    /// </summary>
    /// <param name="settings">The settings as they hold for this account.</param>
    private static bool IsFree(AccountView account, string asset, string networkId, ExchangePayStoreSettings settings,
        IReadOnlyCollection<HeldShape> claims)
    {
        var wanted = Claim.Create(account.AccountKey, asset, networkId, MatchMode.ReservedAddress, ScopeFor(account, settings), null);
        // The wanted claim is for every amount, so a held claim for one amount stands in its way whatever
        // that amount is: the kind of the claims is all that is asked of them here.
        var held = settings.Mode == MatchMode.ExactAmount ? claims.Where(c => c.EveryAmount) : claims;
        return !held.Any(c => wanted.Overlaps(new Claim { AccountKey = c.AccountKey, Asset = c.Asset, NetworkId = c.ClaimNetworkId }));
    }

    /// <summary>
    /// What an invoice holds on the account under the given settings: one network only where the settings
    /// say so and the account's exchange names the network of every deposit, the whole asset elsewhere.
    /// </summary>
    private static LockScope ScopeFor(AccountView account, ExchangePayStoreSettings settings) =>
        SlotAllocator.EffectiveScope(new SlotCandidate
        {
            AccountKey = account.AccountKey,
            AccountRef = account.Id,
            NetworkScopeAllowed = ExchangeRegistry.Find(account.Exchange)?.NetworkKnownForEveryDeposit ?? false
        }, settings.LockScope);

    /// <summary>The store's accounts by exchange account. Connected twice, the first in the store's order stands for it.</summary>
    private static Dictionary<string, AccountView> ByKey(IReadOnlyList<AccountView> accounts)
    {
        var result = new Dictionary<string, AccountView>(StringComparer.Ordinal);
        foreach (var account in accounts)
            result.TryAdd(account.AccountKey, account);
        return result;
    }
}
