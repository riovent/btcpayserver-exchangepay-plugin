using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Sweeping;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What sending one payout from one exchange account comes to.</summary>
public sealed record PayoutPlan
{
    public required string AccountId { get; init; }
    public required string AccountKey { get; init; }
    public required string HoldKey { get; init; }
    public required string Exchange { get; init; }
    /// <summary>The exchange's name as pages show it.</summary>
    public required string ExchangeName { get; init; }
    public required string Asset { get; init; }
    public required string NetworkId { get; init; }
    /// <summary>The network's name as pages show it.</summary>
    public required string NetworkName { get; init; }
    /// <summary>The exchange's own code of the network.</summary>
    public required string Chain { get; init; }
    public required string Address { get; init; }
    public string? Memo { get; init; }
    /// <summary>
    /// The destination names a memo, and nothing says that the network takes one: the exchange's account
    /// does not ask for one there, and neither does the store's list of names.
    /// </summary>
    public bool MemoNotExpected { get; init; }
    /// <summary>What the recipient receives.</summary>
    public required decimal PayoutAmount { get; init; }
    /// <summary>What the request to the exchange carries.</summary>
    public required decimal RequestAmount { get; init; }
    public required decimal Fee { get; init; }
    public required PayoutFeeMode FeeMode { get; init; }
    /// <summary>What leaves the account: the amount and the fee.</summary>
    public required decimal Total { get; init; }
    /// <summary>The store's pool a part of the total comes out of, when there is one.</summary>
    public string? PoolId { get; init; }
    /// <summary>What comes out of that pool.</summary>
    public required decimal PoolAmount { get; init; }
    /// <summary>The balance read at the exchange.</summary>
    public required decimal Balance { get; init; }
    /// <summary>What the ledger claims on the exchange account in this asset, for every store.</summary>
    public required decimal Claimed { get; init; }
}

/// <summary>A plan, or why there is none.</summary>
public sealed record PayoutPlanResult
{
    public PayoutPlan? Plan { get; init; }
    /// <summary>Why the account cannot pay this payout now.</summary>
    public string? Refusal { get; init; }
    /// <summary>A read failed: nothing is known, and nothing may be concluded from it.</summary>
    public bool ReadFailed { get; init; }
    /// <summary>The balance is lower than what the ledger holds on the account.</summary>
    public bool BalanceBelowLedger { get; init; }
    public decimal? Balance { get; init; }
    public decimal? Claimed { get; init; }

    public static PayoutPlanResult Refused(string why) => new() { Refusal = why };
    public static PayoutPlanResult NotRead(string why) => new() { Refusal = why, ReadFailed = true };
}

/// <summary>
/// The checks before a payout is paid: whether an exchange account can pay a payout, what the request
/// carries, what it costs and where the amount comes from. The Send page, the start of a withdrawal and the
/// worker, right before it sends, all ask here, so that all three go by the same rules.
/// </summary>
public sealed class PayoutPlanner(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    AccountCatalogues catalogues,
    CatalogueReader catalogueReader,
    StoreNames names,
    TimeProvider time,
    ILogger<PayoutPlanner> logger)
{
    public const string AccountGoneText = "The exchange account is no longer in this store.";
    public const string NotReceivingText = "Only an account that receives payments can pay payouts.";
    public const string MayNotPayText = "The exchange account may not pay payouts.";
    public const string FeeModeUnknownText = "It is not known how {0} takes its withdrawal fee, so it pays no payouts.";
    public const string NoNetworkText = "{0} does not send {1} on {2} now.";
    public const string NoFlatFeeText = "{0} names no fixed withdrawal fee for {1} on {2}.";
    public const string BelowMinimumText = "{0} sends at least {1} {2} on {3}; this payout is smaller.";
    public const string AboveMaximumText = "{0} sends at most {1} {2} in one withdrawal on {3}; this payout asks for {4} {2}.";
    public const string NoPrecisionText = "{0} does not say how many decimals it sends on {1}.";
    public const string TooManyDecimalsText = "{0} sends {1} on {2} with {3} decimals; this payout has more.";
    public const string FeeRoseText = "The fee rose from {0} to {1}.";
    public const string FeeChangedText = "The fee changed from {0} to {1}.";
    public const string CatalogueFailedText = "The account's networks could not be read again: {0}";
    public const string BalanceFailedText = "The balance could not be read: {0}";
    public const string SentMeanwhileText = "Another request left this exchange account while its balance was read.";
    public const string BelowLedgerText = "{0} holds {1} {2}, less than the {3} the plugin's ledger holds there.";
    public const string NotFreeText = "{0} holds {1} {2}. This payout takes {3}, of which {4} would come from funds held for something else.";

    /// <summary>
    /// Why an account pays no payouts at all, by what is stored, or null. The
    /// offer of a payout method (<see cref="PayoutOffers.Pays"/>) goes by the same switches; here a key the
    /// exchange refused counts too.
    /// </summary>
    public static string? WhyNotPaying(AccountData account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (!account.Enabled)
            return SettlementForwarding.AccountOffText;
        if (account.Role != AccountRole.Receive)
            return NotReceivingText;
        if (!account.PayPayouts)
            return MayNotPayText;
        if (!account.MayWithdraw)
            return SettlementForwarding.MayNotWithdrawText;
        if (AccountCapabilities.Parse(account.Capabilities) is not { SupportsWithdrawal: true })
            return SettlementForwarding.CannotWithdrawText;
        if (FeeModeOf(account.Exchange) is null)
            return string.Format(CultureInfo.InvariantCulture, FeeModeUnknownText, ExchangeName(account.Exchange));
        if (account.AuthFailedAt is not null || account.MoneyKeyRefusedAt is not null)
            return SettlementForwarding.KeyRefusedText;
        if (!AccountService.CheckStoredKey(account).Ok)
            return SettlementForwarding.KeyCheckText;
        return null;
    }

    /// <summary>How the exchange takes the fee of a withdrawal, when that is known.</summary>
    public static PayoutFeeMode? FeeModeOf(string exchange) => ExchangeRegistry.Find(exchange)?.WithdrawFeeMode switch
    {
        WithdrawFeeMode.OnTop => PayoutFeeMode.OnTop,
        WithdrawFeeMode.FromAmount => PayoutFeeMode.FromAmount,
        _ => null
    };

    public static string ExchangeName(string exchange) => ExchangeRegistry.Find(exchange)?.DisplayName ?? exchange;

    /// <summary>
    /// The plan for paying <paramref name="amount"/> of <paramref name="asset"/> to
    /// <paramref name="destination"/> from an account of the store.
    /// </summary>
    /// <param name="own">
    /// The withdrawal the plan is checked for, once it exists: its part of the pool is reserved already and
    /// its fee was confirmed by a person, so the plan keeps both and refuses a fee that no longer fits.
    /// </param>
    /// <param name="refresh">Reads the account's networks from the exchange again first.</param>
    public Task<PayoutPlanResult> PlanAsync(string storeId, string accountId, string asset, PayoutDestination destination, decimal amount,
        PayoutWithdrawalData? own, bool refresh, CancellationToken cancellationToken = default) =>
        PlanAsync(storeId, accountId, asset, destination, amount, own, refresh, reads: null, cancellationToken);

    /// <summary>
    /// The same plan, made from what a page has read at the exchanges so far and adding to it: the plans of
    /// one page ask an account once, not once each.
    /// </summary>
    /// <param name="reads">What the page read so far. Null asks the exchange for this plan alone.</param>
    public async Task<PayoutPlanResult> PlanAsync(string storeId, string accountId, string asset, PayoutDestination destination, decimal amount,
        PayoutWithdrawalData? own, bool refresh, PayoutReads? reads, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var account = await ReadAccountAsync(storeId, accountId, cancellationToken);
        if (account is null)
            return PayoutPlanResult.Refused(AccountGoneText);
        if (WhyNotPaying(account) is { } notPaying)
            return PayoutPlanResult.Refused(notPaying);
        var mode = FeeModeOf(account.Exchange)!.Value;
        var exchangeName = ExchangeName(account.Exchange);

        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var storeScope = SettlementPauseData.StoreScope(storeId);
            var accountScope = SettlementPauseData.AccountScope(account.AccountKey);
            if (await db.SettlementPauses.AnyAsync(p => p.LiftedAt == null && (p.Scope == storeScope || p.Scope == accountScope), cancellationToken))
                return PayoutPlanResult.Refused(SettlementPlanner.PausedText);
        }

        if (refresh)
        {
            var read = account.Id;
            // The read has a life of its own: a page that waits for it no longer leaves it running.
            var failure = reads is null
                ? await catalogueReader.ReadInBackgroundAsync(read, cancellationToken)
                : await reads.NetworksAsync(read, () => catalogueReader.ReadInBackgroundAsync(read)).WaitAsync(cancellationToken);
            if (failure is not null)
                return PayoutPlanResult.NotRead(string.Format(CultureInfo.InvariantCulture, CatalogueFailedText, failure));
        }

        // Asked after the read: the list is the one that read stored, whoever of the page started it.
        var network = (await catalogues.OfAsync(account.Id, cancellationToken))
            .FirstOrDefault(n => string.Equals(n.Asset, asset, StringComparison.OrdinalIgnoreCase) && n.NetworkId == destination.NetworkId);
        // The name is for the person who reads the plan or its refusal. It decides nothing, so a store whose
        // names cannot be read is told the one that comes with the plugin.
        var book = await names.GetOrBuiltInAsync(storeId, cancellationToken);
        var networkName = book.Network(destination.NetworkId, network?.ChainName);
        if (network is not { WithdrawEnabled: true })
            return PayoutPlanResult.Refused(string.Format(CultureInfo.InvariantCulture, NoNetworkText, exchangeName, asset, networkName));
        // An address and a memo the exchange's API cannot name without doubt are not sent to; the exchange's
        // own adapter says which those are, and why.
        if (ExchangeRegistry.Find(account.Exchange)?.WithdrawalDestinationProblem?.Invoke(destination.Address, destination.Memo) is { } problem)
            return PayoutPlanResult.Refused(problem);
        if (network.WithdrawFee is not >= 0m)
            return PayoutPlanResult.Refused(string.Format(CultureInfo.InvariantCulture, NoFlatFeeText, exchangeName, asset, networkName));
        var fee = network.WithdrawFee!.Value;
        if (own is not null && mode == PayoutFeeMode.OnTop && fee > own.ConfirmedFee)
            return PayoutPlanResult.Refused(string.Format(CultureInfo.InvariantCulture, FeeRoseText, Digits.Plain(own.ConfirmedFee), Digits.Plain(fee)));
        if (own is not null && mode == PayoutFeeMode.FromAmount && fee != own.ConfirmedFee)
            return PayoutPlanResult.Refused(string.Format(CultureInfo.InvariantCulture, FeeChangedText, Digits.Plain(own.ConfirmedFee), Digits.Plain(fee)));
        // What a person confirmed is what the withdrawal was written with; a lower fee on top changes nothing of it.
        if (own is not null)
            fee = own.ConfirmedFee;

        if (network.WithdrawMin is { } minimum && amount < minimum)
            return PayoutPlanResult.Refused(string.Format(CultureInfo.InvariantCulture, BelowMinimumText, exchangeName, Digits.Plain(minimum), asset, networkName));
        if (network.WithdrawPrecision is not { } precision)
            return PayoutPlanResult.Refused(string.Format(CultureInfo.InvariantCulture, NoPrecisionText, exchangeName, networkName));
        var request = mode == PayoutFeeMode.OnTop ? amount : amount + fee;
        if (precision < 0 || SweepPlanner.RoundDown(amount, precision) != amount || SweepPlanner.RoundDown(request, precision) != request)
            return PayoutPlanResult.Refused(string.Format(CultureInfo.InvariantCulture, TooManyDecimalsText, exchangeName, asset, networkName, precision));
        // A payout is one withdrawal and is never split, so one the exchange would turn away for its size
        // is refused here, with the exchange's own figure. What is held against the limit is the amount
        // the request names, which is the payout with its fee where the exchange takes the fee out of it.
        if (network.WithdrawMax is > 0m and var maximum && request > maximum)
            return PayoutPlanResult.Refused(string.Format(CultureInfo.InvariantCulture, AboveMaximumText, exchangeName, Digits.Plain(maximum), asset, networkName, Digits.Plain(request)));

        // The balance: what the ledger claims on the account stays untouched, apart from what the
        // store's own pool gives to this payout.
        var total = amount + fee;
        string? poolId;
        decimal poolAmount;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            if (own is not null)
            {
                poolId = own.PoolId;
                poolAmount = own.PoolId is null ? 0m : own.PoolAmount;
            }
            else
            {
                var pool = await db.SettlementPools.AsNoTracking()
                    .FirstOrDefaultAsync(p => p.StoreId == storeId && p.AccountKey == account.AccountKey && p.Asset == asset, cancellationToken);
                poolAmount = pool is { Shortfall: 0m, Available: > 0m } ? Math.Min(total, pool.Available) : 0m;
                poolId = poolAmount > 0m ? pool!.Id : null;
            }
        }

        var holdKey = AccountService.HoldKey(account);
        PayoutBalances reading;
        while (true)
        {
            var kept = false;
            if (reads is null)
                reading = await ReadBalancesAsync(account, [asset], null, cancellationToken);
            else
                (reading, kept) = await reads.BalancesAsync(account.Id, asset,
                    assets => ReadBalancesAsync(account, assets, reads.Patience, cancellationToken)).WaitAsync(cancellationToken);
            if (reading.Failure is { } notRead)
                return notRead;
            // A request that left since the balance was read may have taken from it: the reading proves nothing.
            if (!await SentSinceAsync(account.AccountKey, reading.Before, cancellationToken))
                break;
            reads?.Forget(account.Id, reading);
            // A reading that was kept for the page is taken anew. One that was taken for this plan is not:
            // whoever asked is told, as for a plan that reads alone.
            if (!kept)
                return PayoutPlanResult.NotRead(SentMeanwhileText);
        }
        var claimed = reading.Claimed.GetValueOrDefault(asset);
        var balance = reading.Available.GetValueOrDefault(asset);

        if (balance < claimed)
            return new PayoutPlanResult
            {
                Refusal = string.Format(CultureInfo.InvariantCulture, BelowLedgerText, exchangeName, Digits.Plain(balance), asset, Digits.Plain(claimed)),
                BalanceBelowLedger = true,
                Balance = balance,
                Claimed = claimed
            };
        var free = total - poolAmount;
        if (balance < claimed + free)
            return new PayoutPlanResult
            {
                Refusal = string.Format(CultureInfo.InvariantCulture, NotFreeText, exchangeName, Digits.Plain(balance), asset, Digits.Plain(total),
                    Digits.Plain(claimed + free - balance)),
                Balance = balance,
                Claimed = claimed
            };

        return new PayoutPlanResult
        {
            Balance = balance,
            Claimed = claimed,
            Plan = new PayoutPlan
            {
                AccountId = account.Id,
                AccountKey = account.AccountKey,
                HoldKey = holdKey,
                Exchange = account.Exchange,
                ExchangeName = exchangeName,
                Asset = asset,
                NetworkId = destination.NetworkId,
                NetworkName = networkName,
                Chain = network.Chain,
                Address = destination.Address,
                Memo = destination.Memo,
                // It stops nothing: the exchange is the one that knows, and it is asked with the memo as it
                // was given. The person who sends is told to look.
                MemoNotExpected = !string.IsNullOrEmpty(destination.Memo) && network.MemoRequired != true
                    && !book.MemoWhenExchangeIsSilent(destination.NetworkId),
                PayoutAmount = amount,
                RequestAmount = request,
                Fee = fee,
                FeeMode = mode,
                Total = total,
                PoolId = poolId,
                PoolAmount = poolAmount,
                Balance = balance,
                Claimed = claimed
            }
        };
    }

    /// <summary>
    /// One look at the account: what the ledger claims on it, in one snapshot with its time, and then what
    /// the exchange says is available of <paramref name="assets"/>.
    /// </summary>
    /// <param name="patience">How long the exchange is waited for, where that is less than a call may take.</param>
    private async Task<PayoutBalances> ReadBalancesAsync(AccountData account, IReadOnlyCollection<string> assets, TimeSpan? patience,
        CancellationToken cancellationToken)
    {
        DateTimeOffset before;
        Dictionary<string, decimal> claimed;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            (before, claimed) = await SettlementChecks.ClaimedAsync(db, account.AccountKey, cancellationToken);

        var asked = new HashSet<string>(assets, StringComparer.OrdinalIgnoreCase);
        var nothing = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        try
        {
            IWithdrawals client = clients.GetClient(account);
            // What was stored about the account when it was saved said that it withdraws. The client that
            // would be asked says so for the site as it is now, and it is the one that would throw.
            if (!client.SupportsWithdrawal)
                return new PayoutBalances(before, asked, claimed, nothing, PayoutPlanResult.Refused(SettlementForwarding.CannotWithdrawText));
            using var limit = new CancellationTokenSource(MoneyRequests.CallLimit, time);
            // The patience of a page is that of the person in front of it: it runs by the clock on the wall.
            using var patient = patience is { } wait ? new CancellationTokenSource(wait) : null;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken, patient?.Token ?? CancellationToken.None);
            var balances = await client.GetBalancesAsync(assets, linked.Token);
            var available = asked.ToDictionary(asset => asset,
                asset => balances.Where(b => string.Equals(b.Asset, asset, StringComparison.OrdinalIgnoreCase)).Sum(b => b.Available),
                StringComparer.OrdinalIgnoreCase);
            return new PayoutBalances(before, asked, claimed, available, null);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            if (e is ExchangeApiException { IsRateLimited: true })
                await AccountBackoff.NoteRateLimitedAsync(dbFactory, logger, AccountService.HoldKey(account));
            logger.LogWarning(e, "The balance of {Asset} on {AccountKey} could not be read for a payout.", string.Join(", ", assets), account.AccountKey);
            return new PayoutBalances(before, asked, claimed, nothing,
                PayoutPlanResult.NotRead(string.Format(CultureInfo.InvariantCulture, BalanceFailedText, ErrorText.Describe(e))));
        }
    }

    private async Task<bool> SentSinceAsync(string accountKey, DateTimeOffset before, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.SettlementSteps.AnyAsync(s => s.RequestedAt >= before &&
                                                      db.SettlementRuns.Any(r => r.Id == s.RunId && r.AccountKey == accountKey), cancellationToken) ||
               await db.PayoutWithdrawals.AnyAsync(w => w.AccountKey == accountKey && w.RequestedAt >= before, cancellationToken);
    }

    private async Task<AccountData?> ReadAccountAsync(string storeId, string accountId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId && a.StoreId == storeId, cancellationToken);
    }
}
