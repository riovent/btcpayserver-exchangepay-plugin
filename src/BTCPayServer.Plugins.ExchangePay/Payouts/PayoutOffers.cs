using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Payouts;

/// <summary>
/// The list behind the payout handlers' <c>IsSupported</c> and <c>GetMinimumPayoutAmount</c>:
/// BTCPay asks both while it renders pages and handles claims, so they are answered from
/// memory. The list is built from the plugin's database every 30 seconds and at once after a store's
/// accounts were saved. It is only an offer: whether a payout can be sent is decided on the Send page.
/// </summary>
public sealed class PayoutOffers : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private sealed record Snapshot(
        IReadOnlyDictionary<string, IReadOnlySet<string>> AssetsByStore,
        IReadOnlyDictionary<(string Asset, string Network), decimal> Minimums)
    {
        public static readonly Snapshot Empty = new(
            new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal),
            new Dictionary<(string, string), decimal>());
    }

    private readonly IDbContextFactory<ExchangePayDbContext> _dbFactory;
    private readonly AccountCatalogues _catalogues;
    private readonly RemovalState _removal;
    private readonly TimeProvider _time;
    private readonly ILogger<PayoutOffers> _logger;
    private readonly WakeSignal _signal = new();
    private volatile Snapshot _snapshot = Snapshot.Empty;

    public PayoutOffers(IDbContextFactory<ExchangePayDbContext> dbFactory, AccountService accounts, AccountCatalogues catalogues,
        RemovalState removal, TimeProvider time, ILogger<PayoutOffers> logger)
    {
        _dbFactory = dbFactory;
        _catalogues = catalogues;
        _removal = removal;
        _time = time;
        _logger = logger;
        accounts.Changed += _ => Raise();
    }

    /// <summary>When the list was last built; null before the first build.</summary>
    public DateTimeOffset? BuiltAt { get; private set; }

    /// <summary>
    /// True when an account of the store may offer payouts in the asset. Never once the plugin's data is
    /// being removed: the list in memory outlives the accounts it was built from.
    /// </summary>
    public bool IsOffered(string storeId, string asset) =>
        !_removal.Begun && _snapshot.AssetsByStore.TryGetValue(storeId, out var assets) && assets.Contains(asset);

    /// <summary>
    /// The smallest stored withdrawal minimum for the asset on the network among all paying accounts on the
    /// server. 0 when no account pays on the network, and 0 as soon as one paying account has no minimum
    /// stored for it: what that account can send is not known, and BTCPay cancels a claim below this
    /// answer, so it is never higher than what some account can send.
    /// </summary>
    public decimal MinimumFor(string asset, string networkId) =>
        _snapshot.Minimums.TryGetValue((asset, networkId), out var minimum) ? minimum : 0m;

    /// <summary>
    /// Whether an account may pay payouts at all, by what is stored: enabled, a receiving account with
    /// "pay payouts" and "may withdraw" on, a key that passes the check for withdrawing, a client that
    /// withdraws through the exchange's API, and an exchange whose fee mode is known.
    /// <para>
    /// A key the exchange refused does not end the offer. BTCPay shows the payouts of a store only for
    /// the methods the store is offered, so an offer that ended with the refusal would take the payouts that
    /// wait out of BTCPay's page until the key is repaired. The Send page refuses such an account and says
    /// why (<see cref="PayoutPlanner.WhyNotPaying"/>).
    /// </para>
    /// </summary>
    public static bool Pays(AccountData account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account is { Enabled: true, Role: AccountRole.Receive, PayPayouts: true, MayWithdraw: true } &&
               AccountService.CheckStoredKey(account).Ok &&
               AccountCapabilities.Parse(account.Capabilities) is { SupportsWithdrawal: true } &&
               ExchangeRegistry.Find(account.Exchange)?.WithdrawFeeMode is WithdrawFeeMode.OnTop or WithdrawFeeMode.FromAmount;
    }

    /// <summary>Builds the list again from the database.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var candidates = await db.Accounts.AsNoTracking()
            .Where(a => a.Enabled && a.PayPayouts && a.MayWithdraw && a.Role == AccountRole.Receive)
            .ToListAsync(cancellationToken);

        var assetsByStore = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var minimums = new Dictionary<(string, string), decimal>();
        var paying = candidates.Where(Pays).ToList();
        var lists = await _catalogues.OfAsync(db, paying.Select(a => a.Id), cancellationToken);
        foreach (var account in paying)
        {
            foreach (var network in lists[account.Id].Where(n => n.WithdrawEnabled))
            {
                if (!assetsByStore.TryGetValue(account.StoreId, out var assets))
                    assetsByStore[account.StoreId] = assets = new HashSet<string>(StringComparer.Ordinal);
                assets.Add(network.Asset);
                // Not every exchange names a minimum. An account without one counts as one that can send
                // any amount: the Send page decides with a live read.
                var min = network.WithdrawMin is { } stored && stored > 0m ? stored : 0m;
                var key = (network.Asset, network.NetworkId);
                minimums[key] = minimums.TryGetValue(key, out var known) ? Math.Min(known, min) : min;
            }
        }

        // A store keeps the method of every asset a withdrawal of it is still on its way in, whatever became
        // of the account meanwhile: BTCPay shows a store's payouts only for the methods it is offered, and
        // a payout that is being paid has to stay on its page.
        var onTheirWay = await db.PayoutWithdrawals.AsNoTracking()
            .Where(w => w.State == PayoutWithdrawalState.Created || w.State == PayoutWithdrawalState.Queued ||
                        w.State == PayoutWithdrawalState.Sending || w.State == PayoutWithdrawalState.Accepted ||
                        w.State == PayoutWithdrawalState.Unknown || w.State == PayoutWithdrawalState.Duplicate)
            .Select(w => new { w.StoreId, w.Asset }).Distinct().ToListAsync(cancellationToken);
        foreach (var open in onTheirWay)
        {
            if (!assetsByStore.TryGetValue(open.StoreId, out var assets))
                assetsByStore[open.StoreId] = assets = new HashSet<string>(StringComparer.Ordinal);
            assets.Add(open.Asset);
        }

        _snapshot = new Snapshot(
            assetsByStore.ToDictionary(p => p.Key, p => (IReadOnlySet<string>)p.Value, StringComparer.Ordinal),
            minimums);
        BuiltAt = _time.GetUtcNow();
    }

    /// <summary>Asks for a build at once, for a change made in this process.</summary>
    public void Raise() => _signal.Raise();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The last list stays; the next build is tried after the interval.
                _logger.LogWarning(ex, "ExchangePay: the list of accounts that may pay payouts could not be built");
            }
            try
            {
                await _signal.WaitAsync(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
