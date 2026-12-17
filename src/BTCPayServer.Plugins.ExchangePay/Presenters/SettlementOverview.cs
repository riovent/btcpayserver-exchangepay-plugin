using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Presenters;

/// <summary>
/// Reads what the page "Settlement" and a run's page show. It only reads. Every
/// sentence comes from a stored state or a stored reason, in the same words wherever it is shown.
/// </summary>
public sealed class SettlementOverview(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    StoreSettingsService storeSettings,
    IStoreGateway stores,
    StoreNames names,
    AccountCatalogues catalogues)
{
    /// <summary>How many ended runs a page lists under "Runs" unless the reader chooses another size.</summary>
    public const int HistoryLength = ListPagerViewModel.DefaultSize;
    /// <summary>The part of the page the ended runs are in: the links of their list leave the browser there.</summary>
    public const string HistoryFragment = "History";

    public const string WaitsForHoldText = "Waits: another request on this exchange account is not finished.";
    public const string WaitsToStartText = "Waits to start.";
    public const string WaitingForExchangeText = "Waiting for the exchange.";
    public const string UnknownUserText = "a user who is no longer on this store";

    public static string When(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static string Day(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string ExchangeName(string? exchange) =>
        exchange is null ? "The exchange" : ExchangeRegistry.Find(exchange)?.DisplayName ?? exchange;

    /// <summary>The word for a request of this kind, as the sentences use it.</summary>
    public static string KindWord(SettlementStepKind kind) => kind switch
    {
        SettlementStepKind.Sell => "sale",
        SettlementStepKind.Withdraw => "withdrawal",
        _ => "transfer between wallets"
    };

    public static string KindText(SettlementStepKind kind) => kind switch
    {
        SettlementStepKind.TransferToTrading => "Transfer to the trading wallet",
        SettlementStepKind.Sell => "Sale",
        SettlementStepKind.TransferToFunding => "Transfer back to the funding wallet",
        _ => "Withdrawal"
    };

    public static string ActionText(string action) => action switch
    {
        SettlementDecisions.SettleNowAction => "Settle now",
        SettlementDecisions.PauseAction => "Pause",
        SettlementDecisions.ResumeAction => "Resume",
        SettlementDecisions.LiftPauseAction => "Lift a pause",
        SettlementDecisions.RetryPoolAction => "Try the pool again",
        SettlementDecisions.StepHappenedAction => "The request happened",
        SettlementDecisions.StepDidNotHappenAction => "The request did not happen",
        SettlementDecisions.StepFailedAtExchangeAction => "The request failed at the exchange",
        SettlementDecisions.RetryTransferBackAction => "Try the transfer back again",
        SettlementDecisions.MovedByHandAction => "Moved back by hand",
        SettlementDecisions.ShortfallWriteOffAction => "Write off what is missing",
        SettlementDecisions.TakeOutOfPoolAction => "Take out of the pool",
        SettlementDecisions.ConfirmDestinationAction => "Confirm an address",
        SettlementDecisions.ReplaceDestinationAction => "Replace an address",
        SettlementDecisions.ConfirmArrivalAction => "It arrived",
        SettlementDecisions.ApproveForwardAction => "Approve the transfer",
        SettlementDecisions.DeclineForwardAction => "Decline the transfer",
        "ResetLedger" => "Start a new ledger",
        PayoutWithdrawals.SendAction => "Send the payout",
        PayoutWithdrawals.TakeBackAction => "Take the withdrawal back",
        PayoutWithdrawals.HappenedAction => "The withdrawal happened",
        PayoutWithdrawals.DidNotHappenAction => "The withdrawal did not happen",
        PayoutWithdrawals.FailedAtExchangeAction => "The withdrawal failed at the exchange",
        PayoutWithdrawals.NotedAction => "Noted",
        GiftCardPayments.RedeemedAction => "The gift card was redeemed",
        GiftCardPayments.RedeemedUnwrittenAction => "The gift card was redeemed, nothing written",
        GiftCardPayments.NotRedeemedAction => "The gift card was not redeemed",
        _ => action
    };

    private static string Reasonless(string reason) => reason.Trim().TrimEnd('.');

    // ---- Sentences ------------------------------------------------------------------------------------

    /// <summary>
    /// The sentence of an open pause. A pause of an exchange account that another store's run or payout
    /// raised (<paramref name="ofAnotherStore"/>) is told without that row's figures.
    /// </summary>
    public static string PauseSentence(SettlementPauseData pause, Func<string?, string> accountLabel, Func<string?, string> userName,
        string? accountExchangeName = null, bool ofAnotherStore = false)
    {
        var detail = Parse(pause.Detail);
        switch (pause.Reason)
        {
            case SettlementPauseReason.ByPerson:
                return $"Paused by {userName(pause.CreatedBy)} on {Day(pause.CreatedAt)}.";
            case SettlementPauseReason.LedgerMismatch:
                return $"The books of {Text(detail, "asset") ?? "an asset"} on {accountLabel(Text(detail, "accountKey"))} do not add up. " +
                       "Nothing is converted or sent for this store. Wait until open runs have ended, then start a new ledger.";
            case SettlementPauseReason.BalanceLowerThanLedger when ofAnotherStore:
                return $"{ExchangeName(Text(detail, "exchange"))} shows less {Text(detail, "asset")} than the ledger expects for another store " +
                       "that uses this exchange account. Funds were moved or spent at the exchange, are held by it, or are credited to a wallet the API cannot use.";
            case SettlementPauseReason.BalanceLowerThanLedger:
                return $"{ExchangeName(Text(detail, "exchange"))} shows {Number(detail, "balance")} {Text(detail, "asset")}, the ledger expects at least " +
                       $"{Number(detail, "claimed")}. Funds were moved or spent at the exchange, are held by it, or are credited to a wallet the API cannot use.";
            case SettlementPauseReason.PriceFarOff:
                return "The last sale got a much worse price than the market showed.";
            case SettlementPauseReason.LateResult:
                return "A request the exchange had not listed turned up later.";
            default:
                var key = SettlementPauseData.AccountKeyOf(pause.Scope);
                return $"The API key of {accountLabel(key)} was changed on {Day(pause.CreatedAt)}, and {accountExchangeName ?? "the exchange"} does not tell whose account a key " +
                       "belongs to. Nothing is converted or sent from this account until you confirm that it is the same account.";
        }
    }

    /// <summary>The sentence of a run, from its state and its last step.</summary>
    public static string RunSentence(SettlementRunData run, IReadOnlyList<SettlementStepData> steps, string exchangeName, string? heldBy,
        string? decidedBy, DateTimeOffset now, ForwardTarget? forwardTo = null)
    {
        var last = steps.OrderBy(s => s.Seq).LastOrDefault();
        var sentence = run.State switch
        {
            SettlementRunState.Ready => heldBy is not null && heldBy != $"run:{run.Id}" ? WaitsForHoldText : WaitsToStartText,
            SettlementRunState.Running when last is { State: SettlementStepState.Unknown, RequestedAt: { } at } &&
                                            now < at + MoneyRequests.UnknownNeedsPersonAfter => WaitingForExchangeText,
            SettlementRunState.Running => run.Kind == SettlementRunKind.Convert
                ? $"Selling {Digits.Plain(run.Amount)} {run.Asset}."
                : $"Sending {Digits.Plain(run.Amount)} {run.Asset}.",
            SettlementRunState.NeedsPerson => NeedsPersonSentence(run, last, exchangeName),
            SettlementRunState.Done when run.Kind == SettlementRunKind.Convert =>
                $"Sold {Digits.Plain(steps.Where(s => s.Kind == SettlementStepKind.Sell).Sum(s => s.Sold ?? 0m))} {run.Asset} for " +
                $"{Digits.Plain(steps.Where(s => s.Kind == SettlementStepKind.Sell).Sum(s => s.Received ?? 0m))} {run.TargetAsset}.",
            // A person typed how much left the account: that figure was booked, not the run's amount.
            SettlementRunState.Done when last is { Kind: SettlementStepKind.Withdraw, RawStatus: SettlementBooking.LeftByPersonStatus, Received: { } left } =>
                $"{Digits.Plain(left)} {run.Asset} left the account, the fee included.",
            SettlementRunState.Done => $"Sent {Digits.Plain(run.Amount)} {run.Asset}.",
            SettlementRunState.Failed => $"Failed: {Reasonless(run.Reason)}. What was reserved is back in the pool.",
            SettlementRunState.Cancelled => $"Stopped before anything was sent: {Reasonless(run.Reason)}.",
            _ => forwardTo is null
                ? $"Waits for your approval: {Digits.Plain(run.Amount)} {run.Asset}."
                : $"Waits for your approval: {Digits.Plain(run.Amount)} {run.Asset} to {forwardTo.MainAccountLabel} over {forwardTo.Network}, " +
                  $"fee {Digits.Plain(Math.Max(run.ReservedAmount - run.Amount, 0m))}."
        };
        return decidedBy is null ? sentence : $"{sentence} By {decidedBy}'s decision.";
    }

    private static string NeedsPersonSentence(SettlementRunData run, SettlementStepData? last, string exchangeName)
    {
        if (last is null)
            return run.Reason.Length > 0 ? run.Reason : "Waits for a person.";
        var at = last.RequestedAt is { } requested ? When(requested) : "an unknown time";
        return last switch
        {
            { State: SettlementStepState.Unknown } =>
                $"{exchangeName} did not answer a {KindWord(last.Kind)} of {Digits.Plain(last.Amount)} {last.Asset} at {at}, and it cannot be found there. " +
                "Nothing else is sent on this account until you say whether it happened.",
            { State: SettlementStepState.Accepted, AbsentSeenAt: not null } =>
                $"{exchangeName} accepted a {KindWord(last.Kind)} of {Digits.Plain(last.Amount)} {last.Asset} at {at} and no longer lists it.",
            { State: SettlementStepState.Accepted, Kind: SettlementStepKind.Sell } =>
                $"{exchangeName} has not reported the end of this order. If it is still open there, wait or cancel it there; the result is booked " +
                "either way. If it has ended there, say so.",
            { State: SettlementStepState.Accepted, Kind: SettlementStepKind.Withdraw, RawStatus: { Length: > 0 } raw } =>
                $"{exchangeName} lists this withdrawal as \"{raw}\", which cannot be read as sent or as failed. Look at it there and say what happened.",
            { State: SettlementStepState.Accepted, Kind: SettlementStepKind.Withdraw } => "Still pending at the exchange.",
            { Kind: SettlementStepKind.TransferToFunding, State: SettlementStepState.Failed or SettlementStepState.Refused or SettlementStepState.NotSent or SettlementStepState.Cancelled } =>
                $"{Digits.Plain(last.Amount)} {last.Asset} could not be moved back from the trading wallet.",
            _ => run.Reason.Length > 0 ? run.Reason : "Waits for a person."
        };
    }

    /// <summary>Where a transfer that left is, while its arrival at the main account is awaited; null otherwise.</summary>
    public static string? ArrivalSentence(SettlementRunData run, IReadOnlyList<SettlementStepData> steps)
    {
        if (run.Kind != SettlementRunKind.Forward)
            return null;
        var withdrawal = steps.Where(s => s.Kind == SettlementStepKind.Withdraw).OrderBy(s => s.Seq).LastOrDefault();
        var sent = withdrawal?.RequestedAt is { } at ? When(at) : "at an unknown time";
        return run.ArrivalState switch
        {
            ArrivalState.Waiting => $"Sent {sent}. Waiting to see it at the main account.",
            ArrivalState.Overdue => $"Sent {sent}, not seen at the main account.",
            _ => null
        };
    }

    /// <summary>
    /// The sentence of a main account's address, from its state and from whether a person confirms
    /// addresses on this store.
    /// </summary>
    public static string DestinationSentence(SettlementDestinationData destination, string mainExchangeName, Func<string?, string> userName,
        bool confirms = true) =>
        SettlementForwarding.StateOf(destination) switch
        {
            DestinationState.Read => confirms
                ? $"Read from {mainExchangeName}. Compare it with the address the exchange's website shows, then confirm."
                : $"Read from {mainExchangeName} with the main account's own key. Transfers are sent here.",
            DestinationState.Confirmed => confirms
                ? $"Confirmed by {userName(destination.ConfirmedBy)}. The first transfer is a small one that proves it."
                : $"Confirmed by {userName(destination.ConfirmedBy)}. Transfers are sent here.",
            DestinationState.Proven => destination.ProvenAt is { } proven
                ? $"Proven by a transfer on {Day(proven)}."
                : "Proven by a transfer.",
            DestinationState.Suspended => destination.SuspendedReason is null || destination.SuspendedReason == SettlementForwarding.AddressChangedText
                ? "The exchange now shows another address. Nothing is sent here."
                : $"{Reasonless(destination.SuspendedReason)}. Nothing is sent here.",
            _ => "Replaced by a newer address."
        };

    /// <summary>Whether the run waits for a person over a transfer back (RetryTransferBack and MovedByHand are open).</summary>
    public static bool TransferBackOpen(SettlementRunData run, IReadOnlyList<SettlementStepData> steps) =>
        run is { State: SettlementRunState.NeedsPerson, FinishedAt: null } &&
        steps.OrderBy(s => s.Seq).LastOrDefault() is
        {
            Kind: SettlementStepKind.TransferToFunding,
            State: SettlementStepState.Failed or SettlementStepState.Refused or SettlementStepState.NotSent or SettlementStepState.Cancelled
        };

    // ---- The page -----------------------------------------------------------------------------------

    // What an address names is read by its name, as the filter's own links write it: a number or a list
    // of names, which the parser of an enum would also take, is not a state and not a kind.
    private static SettlementRunState? EndStateOf(string? text) =>
        Enum.TryParse<SettlementRunState>(text?.Trim(), ignoreCase: false, out var state) && state.ToString() == text!.Trim() &&
        state is SettlementRunState.Done or SettlementRunState.Failed or SettlementRunState.Cancelled
            ? state
            : null;

    private static SettlementRunKind? RunKindOf(string? text) =>
        Enum.TryParse<SettlementRunKind>(text?.Trim(), ignoreCase: false, out var kind) && kind.ToString() == text!.Trim() && Enum.IsDefined(kind)
            ? kind
            : null;

    /// <summary>
    /// The page "Settlement". The ended runs are kept for good, so the page reads one page of them, the one
    /// <paramref name="query"/> asks for, and the steps and decisions of the runs it shows and of no others.
    /// The pools, the addresses in use and the open runs are as many as the store's accounts and assets make
    /// them, never more: they are read whole, narrowed and shown a page at a time as <paramref name="lists"/>
    /// asks, and what is read about a row beyond the row itself is read for the rows that are shown.
    /// </summary>
    public async Task<SettlementPageViewModel> ReadPageAsync(string storeId, RunListQuery? query = null, SettlementListsQuery? lists = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        query ??= new RunListQuery();
        lists ??= new SettlementListsQuery();
        var stored = await storeSettings.GetAsync(storeId, cancellationToken);
        var settings = stored.Settlement;
        var users = await stores.UserNamesAsync(storeId, cancellationToken);
        string UserName(string? id) => id is not null && users.TryGetValue(id, out var name) ? name : UnknownUserText;
        // A name is how the page says a thing, never what it says: without the store's names it says the
        // ones that come with the plugin.
        var book = await names.GetOrBuiltInAsync(storeId, cancellationToken);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = await db.NowAsync(cancellationToken);
        var accounts = await db.Accounts.AsNoTracking().Where(a => a.StoreId == storeId)
            .Select(a => new { a.Id, a.AccountKey, a.Label, a.Exchange, a.Role, a.MayWithdraw }).ToListAsync(cancellationToken);
        var byKey = accounts.GroupBy(a => a.AccountKey).ToDictionary(g => g.Key, g => g.First());
        var byId = accounts.ToDictionary(a => a.Id);
        // Values an exchange or an account has of its own count where they can change what is sold or sent:
        // for a receiving account of this store, and for the exchange of one.
        static bool MovesMoney(SettingDefinition setting) => setting.Group is SettingGroup.Conversion or SettingGroup.Forwarding;
        var receiving = accounts.Where(a => a.Role == AccountRole.Receive).ToList();
        var ownSettlementSettings =
            receiving.Select(a => SettingOverrides.ExchangeId(a.Exchange)).Distinct(StringComparer.Ordinal)
                .Count(exchange => stored.Overrides.UsedBy(SettingLayer.Exchange, exchange, MovesMoney) > 0) +
            receiving.Count(a => stored.Overrides.UsedBy(SettingLayer.Account, a.Id, MovesMoney) > 0);
        string AccountLabel(string? key) => key is not null && byKey.TryGetValue(key, out var a) ? a.Label : "an account no longer on this store";

        var scopes = byKey.Keys.Select(SettlementPauseData.AccountScope).Append(SettlementPauseData.StoreScope(storeId)).ToList();
        var pauses = await db.SettlementPauses.AsNoTracking().Where(p => p.LiftedAt == null && scopes.Contains(p.Scope))
            .OrderBy(p => p.CreatedAt).ToListAsync(cancellationToken);
        // An account's pause stops this store as well when another store's run or payout raised it. The page
        // says so, and points to no row of that store.
        var strangers = await PauseDetails.OfOtherStoresAsync(db, storeId, pauses, cancellationToken);
        var pauseRows = pauses.Select(p =>
        {
            var key = SettlementPauseData.AccountKeyOf(p.Scope);
            var exchange = key is not null && byKey.TryGetValue(key, out var a) ? ExchangeName(a.Exchange) : null;
            var own = !strangers.Contains(p.Id);
            return new PauseRowViewModel
            {
                Id = p.Id,
                Reason = p.Reason,
                Sentence = PauseSentence(p, AccountLabel, UserName, exchange, ofAnotherStore: !own),
                CreatedAt = p.CreatedAt,
                AccountLabel = key is null ? null : AccountLabel(key),
                ExchangeName = exchange,
                RunId = own ? Text(Parse(p.Detail), PauseDetails.Run) : null,
                PayoutWithdrawalId = own ? Text(Parse(p.Detail), PauseDetails.PayoutWithdrawal) : null
            };
        }).ToList();
        var lowerKeys = pauses.Where(p => p.Reason is SettlementPauseReason.BalanceLowerThanLedger or SettlementPauseReason.KeyChanged)
            .Select(p => SettlementPauseData.AccountKeyOf(p.Scope)).OfType<string>().ToHashSet(StringComparer.Ordinal);

        const string controller = "UIExchangePaySettlement";
        const string action = "Settlement";
        var cap = SettlementPageViewModel.NeedsYouLength;

        // What is read whole: the rows of the pools, of the runs that have not ended and of the addresses
        // in use. A store has a pool for an account and an asset, at most one open run for a pool and one
        // address in use for a main account, an asset and a network, so none of them grows with time.
        var pools = await db.SettlementPools.AsNoTracking().Where(p => p.StoreId == storeId)
            .OrderBy(p => p.AccountKey).ThenBy(p => p.Asset).ToListAsync(cancellationToken);
        var open = await db.SettlementRuns.AsNoTracking().Where(r => r.StoreId == storeId && r.FinishedAt == null)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(cancellationToken);
        // A transfer whose arrival is still awaited at an address in use stays on the page however many
        // runs ended after it and whatever the list below is narrowed to: "It arrived" is decided from its
        // line, and nothing more is sent to the address until then. There is at most one for an address.
        var awaited = await (
            from r in db.SettlementRuns.AsNoTracking()
            join d in db.SettlementDestinations.AsNoTracking() on r.DestinationId equals d.Id
            where r.StoreId == storeId && r.FinishedAt != null && d.ReplacedAt == null &&
                  (r.ArrivalState == ArrivalState.Waiting || r.ArrivalState == ArrivalState.Overdue)
            orderby r.FinishedAt descending, r.Id descending
            select r).ToListAsync(cancellationToken);
        var awaitedIds = awaited.Select(r => r.Id).ToList();
        // The addresses in use are asked for alone: the ones that were replaced are kept for good, and the
        // index of the addresses in use holds none of them.
        var current = (await db.SettlementDestinations.AsNoTracking().Where(d => d.StoreId == storeId && d.ReplacedAt == null)
                .ToListAsync(cancellationToken))
            .OrderBy(d => d.Asset, StringComparer.Ordinal).ThenBy(d => d.NetworkId, StringComparer.Ordinal).ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToList();
        var currentIds = current.Select(d => d.Id).ToList();
        var inUse = currentIds.ToHashSet(StringComparer.Ordinal);
        var overdue = (await db.SettlementRuns.AsNoTracking()
                .Where(r => r.DestinationId != null && currentIds.Contains(r.DestinationId) &&
                            (r.ArrivalState == ArrivalState.Waiting || r.ArrivalState == ArrivalState.Overdue))
                .Select(r => new { r.DestinationId, r.ArrivalState }).ToListAsync(cancellationToken))
            .Where(r => r.ArrivalState == ArrivalState.Overdue).Select(r => r.DestinationId!).ToHashSet(StringComparer.Ordinal);
        var facts = current.Select(d =>
        {
            var state = SettlementForwarding.StateOf(d);
            return new DestinationFact(d, state, state == DestinationState.Read && settings.ConfirmsAddresses,
                state == DestinationState.Suspended || overdue.Contains(d.Id));
        }).ToList();

        // The pools, narrowed as the address asks. What names no account that has a pool, no asset a pool
        // is of and none of the words the list offers narrows nothing.
        var poolAccounts = pools.Select(p => p.AccountKey).Distinct(StringComparer.Ordinal).Where(byKey.ContainsKey).Select(key => byKey[key])
            .OrderBy(a => a.Label, StringComparer.Ordinal).ThenBy(a => a.Id, StringComparer.Ordinal).ToList();
        var poolAssets = pools.Select(p => p.Asset).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();
        var poolAccount = lists.PoolAccount?.Trim() is { Length: > 0 } named && byId.TryGetValue(named, out var namedAccount)
            ? poolAccounts.FirstOrDefault(a => a.AccountKey == namedAccount.AccountKey)
            : null;
        var poolFilter = new PoolFilterViewModel
        {
            Accounts = poolAccounts.Select(a => KeyValuePair.Create(a.Id, a.Label)).ToList(),
            Account = poolAccount?.Id,
            Assets = poolAssets,
            Asset = ListWords.Named(poolAssets, lists.PoolAsset),
            Show = ListWords.Named(PoolShows.All, lists.PoolShow),
            Of = pools.Count
        };
        var poolsNarrowed = pools.Where(p =>
            (poolAccount is null || p.AccountKey == poolAccount.AccountKey) &&
            (poolFilter.Asset is null || p.Asset == poolFilter.Asset) &&
            poolFilter.Show switch
            {
                PoolShows.Funds => p.Available > 0m || p.Reserved > 0m || p.Shortfall > 0m,
                PoolShows.Needs => PoolStopped(p) || p.Shortfall > 0m,
                _ => true
            }).ToList();
        var poolQuery = new Dictionary<string, string>(StringComparer.Ordinal);
        if (poolFilter.Account is not null)
            poolQuery[SettlementListNames.PoolAccount] = poolFilter.Account;
        if (poolFilter.Asset is not null)
            poolQuery[SettlementListNames.PoolAsset] = poolFilter.Asset;
        if (poolFilter.Show is not null)
            poolQuery[SettlementListNames.PoolShow] = poolFilter.Show;
        var poolSize = ListPagerViewModel.SizeOf(lists.PoolCount);
        var poolStart = ListPagerViewModel.StartOfWhole(lists.PoolSkip, poolSize, poolsNarrowed.Count);
        var poolPart = new ListPart(SettlementListNames.PoolSkip, SettlementListNames.PoolCount, poolQuery, poolStart, poolSize);

        // The addresses in use, narrowed the same way.
        var destinationAssets = current.Select(d => d.Asset).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();
        var destinationFilter = new DestinationFilterViewModel
        {
            Assets = destinationAssets,
            Asset = ListWords.Named(destinationAssets, lists.DestAsset),
            NeedsOnly = ListWords.Named([DestinationFilterViewModel.Needs], lists.DestShow) is not null,
            Of = current.Count
        };
        var factsNarrowed = facts.Where(f => (destinationFilter.Asset is null || f.Row.Asset == destinationFilter.Asset) &&
                                             (!destinationFilter.NeedsOnly || f.Needs)).ToList();
        var destinationQuery = new Dictionary<string, string>(StringComparer.Ordinal);
        if (destinationFilter.Asset is not null)
            destinationQuery[SettlementListNames.DestAsset] = destinationFilter.Asset;
        if (destinationFilter.NeedsOnly)
            destinationQuery[SettlementListNames.DestShow] = DestinationFilterViewModel.Needs;
        var destinationSize = ListPagerViewModel.SizeOf(lists.DestCount);
        var destinationStart = ListPagerViewModel.StartOfWhole(lists.DestSkip, destinationSize, factsNarrowed.Count);
        var destinationPart = new ListPart(SettlementListNames.DestSkip, SettlementListNames.DestCount, destinationQuery, destinationStart, destinationSize);
        var factsShown = factsNarrowed.Skip(destinationStart).Take(destinationSize).ToList();
        var shownDestinationIds = factsShown.Select(f => f.Row.Id).ToList();

        // The runs that have not ended, the oldest first, narrowed to a state.
        var openFilter = new OpenRunFilterViewModel { State = OpenStateOf(lists.OpenState), Of = open.Count };
        var openNarrowed = openFilter.State is { } onlyOpen ? open.Where(r => r.State == onlyOpen).ToList() : open;
        var openQuery = new Dictionary<string, string>(StringComparer.Ordinal);
        if (openFilter.State is { } carriedOpen)
            openQuery[SettlementListNames.OpenState] = carriedOpen.ToString();
        var openSize = ListPagerViewModel.SizeOf(lists.OpenCount);
        var openStart = ListPagerViewModel.StartOfWhole(lists.OpenSkip, openSize, openNarrowed.Count);
        var openPart = new ListPart(SettlementListNames.OpenSkip, SettlementListNames.OpenCount, openQuery, openStart, openSize);
        var openShown = openNarrowed.Skip(openStart).Take(openSize).ToList();

        // The ended runs, the newest first, a page at a time. The filters come from an address: what names
        // no account of the store, no kind, no end state and no day narrows nothing.
        var days = DayRangeViewModel.Read(query.From, query.To, query.TimeZone);
        var filter = new RunFilterViewModel
        {
            Accounts = accounts.OrderBy(a => a.Label, StringComparer.Ordinal).ThenBy(a => a.Id, StringComparer.Ordinal)
                .Select(a => KeyValuePair.Create(a.Id, a.Label)).ToList(),
            Account = query.Account?.Trim() is { Length: > 0 } accountId && byId.ContainsKey(accountId) ? accountId : null,
            Kind = RunKindOf(query.Kind),
            State = EndStateOf(query.State),
            Days = days
        };
        var history = db.SettlementRuns.AsNoTracking().Where(r => r.StoreId == storeId && r.FinishedAt != null);
        if (awaitedIds.Count > 0)
            history = history.Where(r => !awaitedIds.Contains(r.Id));
        if (filter.Account is { } onlyAccount)
            history = history.Where(r => r.AccountId == onlyAccount);
        if (filter.Kind is { } onlyKind)
            history = history.Where(r => r.Kind == onlyKind);
        if (filter.State is { } onlyState)
            history = history.Where(r => r.State == onlyState);
        if (days.Since is { } endedSince)
            history = history.Where(r => r.FinishedAt >= endedSince);
        if (days.Before is { } endedBefore)
            history = history.Where(r => r.FinishedAt < endedBefore);
        var newestFirst = history.OrderByDescending(r => r.FinishedAt).ThenByDescending(r => r.Id);
        var size = ListPagerViewModel.SizeOf(query.Count);
        var skip = ListPagerViewModel.StartOf(query.Skip);
        // One run more than the page holds says whether there is a next page, without a count.
        var ended = await newestFirst.Skip(skip).Take(size + 1).ToListAsync(cancellationToken);
        var hasNext = ended.Count > size;
        if (hasNext)
            ended.RemoveAt(size);
        var total = skip + ended.Count;
        // Only a list that goes on, or a page beyond its end, has to be counted, and never further than it pages.
        if (hasNext || (skip > 0 && ended.Count == 0))
            total = await newestFirst.Select(r => r.Id).Take(ListPagerViewModel.Reach + 1).CountAsync(cancellationToken);
        var carried = new Dictionary<string, string>(StringComparer.Ordinal);
        if (filter.Account is not null)
            carried[SettlementListNames.Account] = filter.Account;
        if (filter.Kind is { } carriedKind)
            carried[SettlementListNames.Kind] = carriedKind.ToString();
        if (filter.State is { } carriedState)
            carried[SettlementListNames.State] = carriedState.ToString();
        if (days.Since is not null)
            carried[SettlementListNames.From] = days.From;
        if (days.Before is not null)
            carried[SettlementListNames.To] = days.To;
        if (days.Narrows && days.TimeZoneGiven)
            carried[SettlementListNames.TimeZone] = days.TimeZone;
        var historyPart = new ListPart(SettlementListNames.Skip, SettlementListNames.Count, carried, skip, size);

        // Each list of the page is paged and narrowed alone: its links and its form carry what the other
        // lists have, so that turning a page of one leaves the others where they are.
        ListPart[] parts = [poolPart, destinationPart, openPart, historyPart];
        var poolPager = ListPagerViewModel.OfWhole(controller, action, storeId, SettlementPageViewModel.PoolsFragment, poolPart.SkipName,
            poolPart.CountName, poolStart, poolSize, poolsNarrowed.Count, poolQuery, OthersOf(poolPart, parts));
        var destinationPager = ListPagerViewModel.OfWhole(controller, action, storeId, SettlementPageViewModel.DestinationsFragment,
            destinationPart.SkipName, destinationPart.CountName, destinationStart, destinationSize, factsNarrowed.Count, destinationQuery,
            OthersOf(destinationPart, parts));
        var openPager = ListPagerViewModel.OfWhole(controller, action, storeId, SettlementPageViewModel.OpenFragment, openPart.SkipName,
            openPart.CountName, openStart, openSize, openNarrowed.Count, openQuery, OthersOf(openPart, parts));
        var pager = new ListPagerViewModel
        {
            Controller = controller,
            Action = action,
            StoreId = storeId,
            Fragment = HistoryFragment,
            Skip = skip,
            Count = size,
            Shown = ended.Count,
            Total = Math.Min(total, ListPagerViewModel.Reach),
            TotalIsMore = total > ListPagerViewModel.Reach,
            HasNext = hasNext,
            Query = carried,
            Others = OthersOf(historyPart, parts)
        };

        // What waits for a person among the runs that have not ended. "Needs you" names the first of each
        // kind and counts the rest, and a transfer that left and was not seen is told from its own line.
        var needRuns = open.Where(r => r.State == SettlementRunState.NeedsPerson).ToList();
        var approvals = open.Where(r => r is { Kind: SettlementRunKind.Forward, State: SettlementRunState.AwaitingApproval }).ToList();
        static bool Late(SettlementRunData run, HashSet<string> inUse) =>
            run.ArrivalState == ArrivalState.Overdue && run.DestinationId is not null && inUse.Contains(run.DestinationId);
        var lateRuns = open.Where(r => Late(r, inUse)).Concat(awaited.Where(r => Late(r, inUse))).ToList();

        // The steps, the deciders and the holds are read for the runs the page speaks of and for no others.
        var listed = openShown.Concat(needRuns.Take(cap)).Concat(approvals.Take(cap)).Concat(lateRuns).Concat(awaited).Concat(ended)
            .DistinctBy(r => r.Id).ToList();
        var runIds = listed.Select(r => r.Id).ToList();
        var steps = (await db.SettlementSteps.AsNoTracking().Where(s => runIds.Contains(s.RunId)).ToListAsync(cancellationToken))
            .GroupBy(s => s.RunId).ToDictionary(g => g.Key, g => (IReadOnlyList<SettlementStepData>)g.OrderBy(s => s.Seq).ToList());
        var deciders = (await db.Decisions.AsNoTracking().Where(d => d.RunId != null && runIds.Contains(d.RunId))
                .OrderBy(d => d.At).Select(d => new { d.RunId, d.UserId }).ToListAsync(cancellationToken))
            .GroupBy(d => d.RunId!).ToDictionary(g => g.Key, g => g.Last().UserId);
        // The addresses the listed transfers went to and that are no longer in use, by their ids.
        var replacedIds = listed.Select(r => r.DestinationId).OfType<string>().Where(id => !inUse.Contains(id)).Distinct(StringComparer.Ordinal).ToList();
        var replaced = replacedIds.Count == 0
            ? []
            : await db.SettlementDestinations.AsNoTracking().Where(d => replacedIds.Contains(d.Id) && d.StoreId == storeId).ToListAsync(cancellationToken);
        var destinationsById = current.Concat(replaced).ToDictionary(d => d.Id);
        // When a transfer last arrived at each address the page shows is asked of the index that ends with
        // it, one look for an address: the transfers to an address are kept for good and are not read for this.
        IQueryable<SettlementRunData> arrived = db.SettlementRuns.AsNoTracking().Where(r => r.ArrivedAt != null);
        var lastArrivals = shownDestinationIds.Count == 0
            ? []
            : await db.SettlementDestinations.AsNoTracking().Where(d => shownDestinationIds.Contains(d.Id))
                .Select(d => new { d.Id, Last = arrived.Where(r => r.DestinationId == d.Id).Max(r => r.ArrivedAt) })
                .ToDictionaryAsync(d => d.Id, d => d.Last, cancellationToken);
        string MainLabel(string id) => byId.TryGetValue(id, out var main) ? main.Label : "a main account no longer on this store";
        string MainExchange(string id) => byId.TryGetValue(id, out var main) ? ExchangeName(main.Exchange) : "the exchange";
        ForwardTarget? TargetOf(SettlementRunData run) =>
            run.DestinationId is not null && destinationsById.TryGetValue(run.DestinationId, out var d)
                ? new ForwardTarget(MainLabel(d.MainAccountId), book.Network(d.NetworkId))
                : null;

        var holdKeys = listed.Where(r => r.FinishedAt is null).Select(r => r.HoldKey).Distinct().ToList();
        var holds = holdKeys.Count == 0
            ? []
            : await db.ExchangeAccountLimits.AsNoTracking().Where(l => holdKeys.Contains(l.HoldKey))
                .ToDictionaryAsync(l => l.HoldKey, l => l.HeldBy, cancellationToken);

        RunRowViewModel Row(SettlementRunData run)
        {
            var exchange = byId.TryGetValue(run.AccountId, out var a) ? ExchangeName(a.Exchange) : "The exchange";
            var runSteps = steps.GetValueOrDefault(run.Id) ?? [];
            var decided = run.FinishedAt is not null && deciders.TryGetValue(run.Id, out var user) ? UserName(user) : null;
            var withdrawal = runSteps.Where(st => st.Kind == SettlementStepKind.Withdraw).OrderBy(st => st.Seq).LastOrDefault();
            return new RunRowViewModel
            {
                Id = run.Id,
                Kind = run.Kind,
                State = run.State,
                AccountLabel = byId.TryGetValue(run.AccountId, out var account) ? account.Label : AccountLabel(run.AccountKey),
                Asset = run.Asset,
                Amount = run.Amount,
                TargetAsset = run.TargetAsset,
                Sentence = RunSentence(run, runSteps, exchange, holds.GetValueOrDefault(run.HoldKey), decided, now, TargetOf(run)),
                CreatedAt = run.CreatedAt,
                FinishedAt = run.FinishedAt,
                Seen = run.UpdatedAt.UtcTicks,
                CanApprove = run is { Kind: SettlementRunKind.Forward, State: SettlementRunState.AwaitingApproval, FinishedAt: null },
                ArrivalSentence = ArrivalSentence(run, runSteps),
                CanConfirmArrival = SettlementDecisions.ArrivalOpen(run, withdrawal)
            };
        }

        var rows = listed.ToDictionary(r => r.Id, Row, StringComparer.Ordinal);
        var openRows = openShown.Select(r => rows[r.Id]).ToList();
        var awaitedRows = awaited.Select(r => rows[r.Id]).ToList();
        var endedRows = ended.Select(r => rows[r.Id]).ToList();

        var poolRows = poolsNarrowed.Skip(poolStart).Take(poolSize).Select(p => new PoolRowViewModel
        {
            Id = p.Id,
            AccountLabel = AccountLabel(p.AccountKey),
            ExchangeName = byKey.TryGetValue(p.AccountKey, out var a) ? ExchangeName(a.Exchange) : "",
            Asset = p.Asset,
            Available = p.Available,
            Reserved = p.Reserved,
            Shortfall = p.Shortfall,
            Note = p.PlanNote ?? "",
            PlanAfter = p.PlanAfter,
            Seen = p.UpdatedAt.UtcTicks,
            CanTakeOut = p.Available > 0m && lowerKeys.Contains(p.AccountKey)
        }).ToList();

        // The proof amount a confirmation starts with, as the decision would take it. What the accounts'
        // exchanges take is read only for a page that shows such an amount.
        var showsProof = factsShown.Any(f => f.CanConfirm);
        IReadOnlyDictionary<string, IReadOnlyList<AssetNetwork>> taken = showsProof
            ? await catalogues.OfAsync(db, accounts.Select(a => a.Id), cancellationToken)
            : new Dictionary<string, IReadOnlyList<AssetNetwork>>();
        var sendingNetworks = accounts.Where(a => a.Role == AccountRole.Receive && a.MayWithdraw && taken.ContainsKey(a.Id))
            .SelectMany(a => taken[a.Id]).ToList();
        var destinationRows = factsShown.Select(f =>
        {
            var d = f.Row;
            decimal? proof = null;
            if (f.CanConfirm)
            {
                bool Same(AssetNetwork n) => string.Equals(n.Asset, d.Asset, StringComparison.OrdinalIgnoreCase) && n.NetworkId == d.NetworkId;
                var main = taken.TryGetValue(d.MainAccountId, out var m) ? m.FirstOrDefault(Same) : null;
                proof = SettlementForwarding.DefaultProofAmount(sendingNetworks.Where(Same), main);
            }
            return new DestinationRowViewModel
            {
                Id = d.Id,
                MainAccountLabel = MainLabel(d.MainAccountId),
                Asset = d.Asset,
                Network = book.Network(d.NetworkId),
                Address = d.Address,
                Memo = d.Memo,
                State = f.State,
                Sentence = DestinationSentence(d, MainExchange(d.MainAccountId), UserName, settings.ConfirmsAddresses),
                LastArrivalAt = lastArrivals.GetValueOrDefault(d.Id),
                CanConfirm = f.CanConfirm,
                ProofAmount = proof,
                CanReplace = f.CanReplace
            };
        }).ToList();

        var needsYou = new List<NeedsYouRowViewModel>();
        var moreNeedsYou = new List<NeedsYouMoreViewModel>();
        // What a kind has beyond its rows is one line that leads to the list they are in, narrowed to them.
        void More(NeedsYouKind kind, int count, string fragment, Dictionary<string, string> values, string? name = null, string? value = null)
        {
            if (count <= 0)
                return;
            if (name is not null && value is not null)
                values[name] = value;
            moreNeedsYou.Add(new NeedsYouMoreViewModel { Kind = kind, Count = count, Fragment = fragment, Values = values });
        }

        needsYou.AddRange(needRuns.Take(cap).Select(r => rows[r.Id])
            .Select(r => new NeedsYouRowViewModel { Kind = NeedsYouKind.Run, Sentence = r.Sentence, RunId = r.Id }));
        More(NeedsYouKind.Run, needRuns.Count - cap, SettlementPageViewModel.OpenFragment, openPager.Cleared(),
            SettlementListNames.OpenState, nameof(SettlementRunState.NeedsPerson));
        needsYou.AddRange(approvals.Take(cap).Select(r => rows[r.Id]).Select(r => new NeedsYouRowViewModel
        {
            Kind = NeedsYouKind.Approval, Sentence = r.Sentence, RunId = r.Id, RunSeen = r.Seen
        }));
        More(NeedsYouKind.Approval, approvals.Count - cap, SettlementPageViewModel.OpenFragment, openPager.Cleared(),
            SettlementListNames.OpenState, nameof(SettlementRunState.AwaitingApproval));

        // A row about an address leads to the address's line. Where the page does not show that line, the
        // link opens the page of the whole list that has it.
        var needing = facts.Where(f => f.Needs).ToList();
        Dictionary<string, string>? PageOf(string destinationId)
        {
            if (shownDestinationIds.Contains(destinationId))
                return null;
            var values = destinationPager.Cleared();
            var start = facts.FindIndex(f => f.Row.Id == destinationId) / destinationSize * destinationSize;
            if (start > 0)
                values[SettlementListNames.DestSkip] = start.ToString(CultureInfo.InvariantCulture);
            return values;
        }
        needsYou.AddRange(needing.Take(cap).Select(f =>
        {
            var d = f.Row;
            var where = $"{d.Asset} on {book.Network(d.NetworkId)} at {MainLabel(d.MainAccountId)}";
            return new NeedsYouRowViewModel
            {
                Kind = NeedsYouKind.Destination,
                Sentence = f.CanConfirm
                    ? $"The address of {where} waits for you to confirm it."
                    : f.State == DestinationState.Suspended
                        ? $"The address of {where}: {DestinationSentence(d, MainExchange(d.MainAccountId), UserName, settings.ConfirmsAddresses)} " +
                          "Replace it once you have looked."
                        : $"A transfer to the address of {where} has not been seen there. Replace the address if the exchange now shows another one.",
                DestinationId = d.Id,
                DestinationPage = PageOf(d.Id)
            };
        }));
        More(NeedsYouKind.Destination, needing.Count - cap, SettlementPageViewModel.DestinationsFragment, destinationPager.Cleared(),
            SettlementListNames.DestShow, DestinationFilterViewModel.Needs);

        // An overdue arrival needs a person until they say that it arrived or replace the address;
        // after that the run's own page still says that the transfer was not seen.
        var late = lateRuns.Select(r => rows[r.Id]).Where(r => r.CanConfirmArrival && r.ArrivalSentence is not null).ToList();
        needsYou.AddRange(late.Take(cap).Select(r => new NeedsYouRowViewModel
        {
            Kind = NeedsYouKind.Arrival,
            Sentence = $"{Digits.Plain(r.Amount)} {r.Asset} from {r.AccountLabel}: {r.ArrivalSentence}",
            RunId = r.Id,
            RunSeen = r.Seen
        }));
        More(NeedsYouKind.Arrival, late.Count - cap,
            awaitedRows.Count > 0 ? SettlementPageViewModel.AwaitedFragment : SettlementPageViewModel.OpenFragment, pager.Values(pager.Skip, pager.Count));

        var stopped = pools.Where(PoolStopped).ToList();
        needsYou.AddRange(stopped.Take(cap).Select(p => new NeedsYouRowViewModel
        {
            Kind = NeedsYouKind.PoolStopped,
            Sentence = $"{p.Asset} on {AccountLabel(p.AccountKey)}: " + (string.IsNullOrEmpty(p.PlanNote) ? "three runs in a row failed." : p.PlanNote),
            PoolId = p.Id,
            PoolSeen = p.UpdatedAt.UtcTicks
        }));
        More(NeedsYouKind.PoolStopped, stopped.Count - cap, SettlementPageViewModel.PoolsFragment, poolPager.Cleared(),
            SettlementListNames.PoolShow, PoolShows.Needs);
        var missing = pools.Where(p => p.Shortfall > 0m).ToList();
        needsYou.AddRange(missing.Take(cap).Select(p => new NeedsYouRowViewModel
        {
            Kind = NeedsYouKind.Shortfall,
            Sentence = $"{Digits.Plain(p.Shortfall)} {p.Asset} missing on {AccountLabel(p.AccountKey)}: a counted deposit failed after it was settled. " +
                       $"The next payments of {p.Asset} pay it first, or you write it off.",
            PoolId = p.Id,
            PoolSeen = p.UpdatedAt.UtcTicks
        }));
        More(NeedsYouKind.Shortfall, missing.Count - cap, SettlementPageViewModel.PoolsFragment, poolPager.Cleared(),
            SettlementListNames.PoolShow, PoolShows.Needs);

        // A store that never sent a payout from an exchange account sees nothing new here. The payout
        // withdrawals have a page of their own: this one names the first that need a person and counts the rest.
        var payouts = await PayoutPages.ReadShortListAsync(db, storeId, cancellationToken);
        needsYou.AddRange(payouts.NeedsYou.Select(w => new NeedsYouRowViewModel
        {
            Kind = NeedsYouKind.Payout,
            Sentence = w.Difference is { } difference ? difference : $"Payout of {Digits.Plain(w.Amount)} {w.Asset} from {w.AccountLabel}: {w.Sentence}",
            PayoutWithdrawalId = w.Id
        }));

        var notFinal = 0;
        if (settings.LedgerStartAt is { } start)
        {
            var before = now - DepositFollowPolicy.FollowLimit;
            notFinal = await db.Deposits.AsNoTracking().CountAsync(d =>
                d.StoreId == storeId && d.InvoiceId != null && d.FirstSeen >= start && d.FirstSeen < before &&
                (d.State == DepositState.Pending || d.State == DepositState.Processing || d.State == DepositState.Held), cancellationToken);
        }

        return new SettlementPageViewModel
        {
            StoreId = storeId,
            Enabled = settings.Enabled,
            Convert = settings.Convert,
            TargetAsset = settings.TargetAsset,
            LedgerStartAt = settings.LedgerStartAt,
            PausedByPerson = pauses.Any(p => p.Reason == SettlementPauseReason.ByPerson),
            Pauses = pauseRows,
            NeedsYou = needsYou,
            MoreNeedsYou = moreNeedsYou,
            Pools = poolRows,
            PoolFilter = poolFilter,
            PoolPager = poolPager,
            NotFinalDeposits = notFinal,
            OpenRuns = openRows,
            OpenFilter = openFilter,
            OpenPager = openPager,
            AwaitedRuns = awaitedRows,
            History = endedRows,
            Filter = filter,
            Pager = pager,
            MorePayoutsNeedYou = payouts.NeedsYouMore,
            Payouts = payouts.Any ? payouts : null,
            Forward = settings.Forward,
            ConfirmsAddresses = settings.ConfirmsAddresses,
            MainAccountLabel = settings.MainAccountId is { } mainId && byId.TryGetValue(mainId, out var mainAccount) ? mainAccount.Label : null,
            Destinations = destinationRows,
            DestinationFilter = destinationFilter,
            DestinationPager = destinationPager,
            OwnSettlementSettings = ownSettlementSettings
        };
    }

    // ---- A run's page --------------------------------------------------------------------------------

    /// <summary>The page of one run of the store; null when the store has no such run.</summary>
    public async Task<SettlementRunViewModel?> ReadRunAsync(string storeId, string runId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        if (string.IsNullOrWhiteSpace(runId))
            return null;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var run = await db.SettlementRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId && r.StoreId == storeId, cancellationToken);
        if (run is null)
            return null;
        var now = await db.NowAsync(cancellationToken);
        var users = await stores.UserNamesAsync(storeId, cancellationToken);
        string UserName(string? id) => id is not null && users.TryGetValue(id, out var name) ? name : UnknownUserText;
        var book = await names.GetOrBuiltInAsync(storeId, cancellationToken);
        var account = await db.Accounts.AsNoTracking().Where(a => a.Id == run.AccountId)
            .Select(a => new { a.Label, a.Exchange }).FirstOrDefaultAsync(cancellationToken);
        var exchange = ExchangeName(account?.Exchange);
        var steps = await db.SettlementSteps.AsNoTracking().Where(s => s.RunId == run.Id).OrderBy(s => s.Seq).ToListAsync(cancellationToken);
        var decisions = await db.Decisions.AsNoTracking().Where(d => d.RunId == run.Id).OrderBy(d => d.At).ThenBy(d => d.Id).ToListAsync(cancellationToken);
        var heldBy = await db.ExchangeAccountLimits.AsNoTracking().Where(l => l.HoldKey == run.HoldKey).Select(l => l.HeldBy).FirstOrDefaultAsync(cancellationToken);
        var decided = run.FinishedAt is not null && decisions.Count > 0 ? UserName(decisions[^1].UserId) : null;
        var ended = run.FinishedAt is not null;
        var destination = run.DestinationId is null ? null
            : await db.SettlementDestinations.AsNoTracking().FirstOrDefaultAsync(d => d.Id == run.DestinationId, cancellationToken);
        var mainLabel = destination is null ? null
            : await db.Accounts.AsNoTracking().Where(a => a.Id == destination.MainAccountId).Select(a => a.Label).FirstOrDefaultAsync(cancellationToken)
              ?? "a main account no longer on this store";
        var target = destination is null ? null : new ForwardTarget(mainLabel!, book.Network(destination.NetworkId));
        var withdrawal = steps.Where(st => st.Kind == SettlementStepKind.Withdraw).OrderBy(st => st.Seq).LastOrDefault();

        return new SettlementRunViewModel
        {
            StoreId = storeId,
            Run = new RunRowViewModel
            {
                Id = run.Id,
                Kind = run.Kind,
                State = run.State,
                AccountLabel = account?.Label ?? "an account no longer on this store",
                Asset = run.Asset,
                Amount = run.Amount,
                TargetAsset = run.TargetAsset,
                Sentence = RunSentence(run, steps, exchange, heldBy, decided, now, target),
                CreatedAt = run.CreatedAt,
                FinishedAt = run.FinishedAt,
                Seen = run.UpdatedAt.UtcTicks,
                CanApprove = run is { Kind: SettlementRunKind.Forward, State: SettlementRunState.AwaitingApproval, FinishedAt: null },
                ArrivalSentence = ArrivalSentence(run, steps),
                CanConfirmArrival = SettlementDecisions.ArrivalOpen(run, withdrawal)
            },
            ExchangeName = exchange,
            MainAccountLabel = mainLabel,
            Network = target?.Network,
            Address = destination?.Address,
            Memo = destination?.Memo,
            IsProof = run.IsProof,
            Reason = run.Reason,
            ReservedAmount = run.ReservedAmount,
            PlannedPrice = run.PlannedPrice,
            Seen = run.UpdatedAt.UtcTicks,
            TransferBackOpen = TransferBackOpen(run, steps),
            Steps = steps.Select(s => new StepRowViewModel
            {
                Id = s.Id,
                Seq = s.Seq,
                Kind = s.Kind,
                KindText = KindText(s.Kind),
                State = s.State,
                ClientId = s.ClientId,
                ExternalId = s.ExternalId,
                RawStatus = s.RawStatus,
                Asset = s.Asset,
                Amount = s.Amount,
                Market = s.Market,
                PlannedFee = s.PlannedFee,
                Sold = s.Sold,
                Received = s.Received,
                Fee = s.Fee,
                FeeAsset = s.FeeAsset,
                TxId = s.TxId,
                // Only what left for the main account is on a network: a sale or a move inside the
                // exchange has no transaction anybody can look at.
                TxLink = s.Kind == SettlementStepKind.Withdraw && destination is not null ? book.TxLink(destination.NetworkId, s.TxId) : null,
                BalanceBefore = s.BalanceBefore,
                PriceBeforeSend = s.PriceBeforeSend,
                PriceGot = s is { Kind: SettlementStepKind.Sell, Sold: > 0m, Received: { } received } ? received / s.Sold.Value : null,
                RequestedAt = s.RequestedAt,
                AnsweredAt = s.AnsweredAt,
                LastLookupAt = s.LastLookupAt,
                LookupCount = s.LookupCount,
                Error = s.Error,
                Seen = s.UpdatedAt.UtcTicks,
                CanSayHappened = !ended && SettlementDecisions.HappenedOpen(s, now),
                CanSayNotHappened = !ended && SettlementDecisions.DidNotHappenOpen(s, now),
                CanSayFailedAtExchange = !ended && SettlementDecisions.FailedAtExchangeOpen(s, now),
                CanCloseSale = !ended && SettlementDecisions.CloseSaleOpen(s, now),
                CanSayLeft = !ended && run.Kind == SettlementRunKind.Forward && SettlementDecisions.LeftOpen(s, now),
                LeftMost = s.Amount + (s.PlannedFee ?? 0m)
            }).ToList(),
            Decisions = decisions.Select(d => new DecisionRowViewModel
            {
                At = d.At,
                Who = UserName(d.UserId),
                Action = ActionText(d.Action),
                Note = d.Note
            }).ToList()
        };
    }

    // ---- The lists of the page -----------------------------------------------------------------------

    /// <summary>What the address carries for one list of the page: its filters, and where the page is in it.</summary>
    private sealed record ListPart(string SkipName, string CountName, IReadOnlyDictionary<string, string> Filters, int Skip, int Count)
    {
        public IEnumerable<KeyValuePair<string, string>> Carried()
        {
            foreach (var filter in Filters)
                yield return filter;
            if (Skip > 0)
                yield return KeyValuePair.Create(SkipName, Skip.ToString(CultureInfo.InvariantCulture));
            if (Count != ListPagerViewModel.DefaultSize)
                yield return KeyValuePair.Create(CountName, Count.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>What the address carries for the lists of the page other than <paramref name="self"/>.</summary>
    private static Dictionary<string, string> OthersOf(ListPart self, IEnumerable<ListPart> all) =>
        all.Where(part => !ReferenceEquals(part, self)).SelectMany(part => part.Carried())
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    /// <summary>An address in use with what the page says about it before anything else is read.</summary>
    private sealed record DestinationFact(SettlementDestinationData Row, DestinationState State, bool CanConfirm, bool CanReplace)
    {
        public bool Needs => CanConfirm || CanReplace;
    }

    private static bool PoolStopped(SettlementPoolData pool) => pool.FailedRuns >= SettlementRuns.FailedRunsToStop;

    private static SettlementRunState? OpenStateOf(string? text) =>
        Enum.TryParse<SettlementRunState>(text?.Trim(), ignoreCase: false, out var state) && state.ToString() == text!.Trim() &&
        OpenRunFilterViewModel.States.Contains(state)
            ? state
            : null;

    // ---- Helpers --------------------------------------------------------------------------------------

    private static JObject? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JToken.Parse(json) as JObject;
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    private static string? Text(JObject? detail, string name) =>
        detail?[name] is { Type: JTokenType.String } token ? token.Value<string>() : null;

    private static string Number(JObject? detail, string name) =>
        detail?[name] is { Type: JTokenType.Float or JTokenType.Integer } token ? Digits.Plain(token.Value<decimal>()) : "an amount not recorded";
}

/// <summary>Where a transfer goes, as its sentences name it: the main account and the network.</summary>
public sealed record ForwardTarget(string MainAccountLabel, string Network);
