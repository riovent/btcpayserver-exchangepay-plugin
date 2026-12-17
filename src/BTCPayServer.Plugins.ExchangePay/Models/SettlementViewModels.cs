using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Data;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>The page "Settlement".</summary>
public sealed class SettlementPageViewModel
{
    /// <summary>The title, the question and the word to type of the dialog that asks before a new ledger.</summary>
    public const string NewLedgerTitle = "Start a new ledger";
    public const string NewLedgerQuestion =
        "Every pool of this store is brought to zero. What was credited until now is no longer sold or sent on by the plugin; " +
        "it stays on the exchange accounts as it is. Only payments credited from now on are settled. This cannot be taken back.";
    public const string NewLedgerWord = "Start";
    /// <summary>
    /// How many rows of one kind "Needs you" lists. What waits beyond them is counted in one line that
    /// leads to the list they are in, narrowed to them.
    /// </summary>
    public const int NeedsYouLength = 20;
    /// <summary>The parts of the page its lists are in: the links of a list leave the browser there.</summary>
    public const string PoolsFragment = "Pools";
    public const string DestinationsFragment = "Destinations";
    public const string OpenFragment = "Open";
    public const string AwaitedFragment = "Awaited";

    public required string StoreId { get; init; }
    public bool Enabled { get; init; }
    public bool Convert { get; init; }
    public string TargetAsset { get; init; } = "";
    public DateTimeOffset? LedgerStartAt { get; init; }
    /// <summary>A person paused the store: the page offers "Resume" instead of "Pause".</summary>
    public bool PausedByPerson { get; init; }
    public IReadOnlyList<PauseRowViewModel> Pauses { get; init; } = [];
    /// <summary>What waits for a person, no more of a kind than <see cref="NeedsYouLength"/>.</summary>
    public IReadOnlyList<NeedsYouRowViewModel> NeedsYou { get; init; } = [];
    /// <summary>What waits for a person beyond the rows of "Needs you", by kind, with where the rest is listed.</summary>
    public IReadOnlyList<NeedsYouMoreViewModel> MoreNeedsYou { get; init; } = [];
    /// <summary>The page of the pools that was asked for.</summary>
    public IReadOnlyList<PoolRowViewModel> Pools { get; init; } = [];
    /// <summary>What the pools were narrowed to.</summary>
    public PoolFilterViewModel PoolFilter { get; init; } = new();
    /// <summary>Where in the pools the page is, and what its links carry.</summary>
    public ListPagerViewModel? PoolPager { get; init; }
    /// <summary>The store's deposits counted since the ledger started that are not final after 14 days.</summary>
    public int NotFinalDeposits { get; init; }
    /// <summary>The page of the open runs that was asked for, the oldest first.</summary>
    public IReadOnlyList<RunRowViewModel> OpenRuns { get; init; } = [];
    /// <summary>What the open runs were narrowed to.</summary>
    public OpenRunFilterViewModel OpenFilter { get; init; } = new();
    /// <summary>Where in the open runs the page is, and what its links carry.</summary>
    public ListPagerViewModel? OpenPager { get; init; }
    /// <summary>
    /// The transfers that left and whose arrival at the main account is still awaited. They are shown
    /// whatever page and filter the ended runs have, because "It arrived" is decided from their line.
    /// </summary>
    public IReadOnlyList<RunRowViewModel> AwaitedRuns { get; init; } = [];
    /// <summary>The page of the ended runs that was asked for, the newest first, without the awaited ones.</summary>
    public IReadOnlyList<RunRowViewModel> History { get; init; } = [];
    /// <summary>What the ended runs were narrowed to.</summary>
    public RunFilterViewModel Filter { get; init; } = new();
    /// <summary>Where in the ended runs the page is.</summary>
    public ListPagerViewModel? Pager { get; init; }
    /// <summary>How many payout withdrawals need a person beyond the ones "Needs you" lists.</summary>
    public int MorePayoutsNeedYou { get; init; }
    /// <summary>The store's payout withdrawals; empty for a store that never sent a payout from an exchange account.</summary>
    public PayoutWithdrawalsViewModel? Payouts { get; init; }
    /// <summary>What a decision taken on this page came to, when it needs a second form (the balance check of a pause).</summary>
    public string? LiftCheck { get; init; }
    /// <summary>Settled funds are sent to the main account.</summary>
    public bool Forward { get; init; }
    /// <summary>Whether a person confirms each address of the main account before it is used.</summary>
    public bool ConfirmsAddresses { get; init; }
    /// <summary>The label of the main account the settings name; null when none is named or it is gone.</summary>
    public string? MainAccountLabel { get; init; }
    /// <summary>The page that was asked for of the main accounts' addresses transfers go to, one per asset and network.</summary>
    public IReadOnlyList<DestinationRowViewModel> Destinations { get; init; } = [];
    /// <summary>What the addresses were narrowed to.</summary>
    public DestinationFilterViewModel DestinationFilter { get; init; } = new();
    /// <summary>Where in the addresses the page is, and what its links carry.</summary>
    public ListPagerViewModel? DestinationPager { get; init; }
    /// <summary>
    /// How many of the store's receiving accounts, and of the exchanges they are at, have a value of their
    /// own for selling or for transfers. What the page says about the store's settings does not hold for them.
    /// </summary>
    public int OwnSettlementSettings { get; init; }
}

/// <summary>A main account's address that transfers are sent to, with its state.</summary>
public sealed class DestinationRowViewModel
{
    public required string Id { get; init; }
    public required string MainAccountLabel { get; init; }
    public required string Asset { get; init; }
    public required string Network { get; init; }
    public required string Address { get; init; }
    public string? Memo { get; init; }
    public Services.DestinationState State { get; init; }
    public required string Sentence { get; init; }
    public DateTimeOffset? LastArrivalAt { get; init; }
    /// <summary>The address waits to be confirmed: the form with the proof amount is shown.</summary>
    public bool CanConfirm { get; init; }
    /// <summary>The proof amount the form starts with; null where no minimum is known and the person gives one.</summary>
    public decimal? ProofAmount { get; init; }
    /// <summary>Suspended, or a transfer to it is overdue: "Replace" reads the main account's address again.</summary>
    public bool CanReplace { get; init; }
}

public sealed class PauseRowViewModel
{
    public required string Id { get; init; }
    public SettlementPauseReason Reason { get; init; }
    public required string Sentence { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    /// <summary>The label of the store's account a pause of an account stops; null for a pause of the store.</summary>
    public string? AccountLabel { get; init; }
    public string? ExchangeName { get; init; }
    /// <summary>A run the pause speaks about (a sale far from the market, a request found late).</summary>
    public string? RunId { get; init; }
    /// <summary>A payout withdrawal the pause speaks about (one found at the exchange after it was settled).</summary>
    public string? PayoutWithdrawalId { get; init; }
    /// <summary>Lifted with the box "I looked at what happened".</summary>
    public bool NeedsLooked => Reason is SettlementPauseReason.PriceFarOff or SettlementPauseReason.LateResult;
    /// <summary>Lifted with the box "This key belongs to the same account as before".</summary>
    public bool NeedsSameAccount => Reason == SettlementPauseReason.KeyChanged;
    /// <summary>Lifted by running the balance check again.</summary>
    public bool ChecksBalance => Reason is SettlementPauseReason.BalanceLowerThanLedger or SettlementPauseReason.KeyChanged;
    public bool LiftedByResume => Reason == SettlementPauseReason.ByPerson;
    public bool LiftedByNewLedger => Reason == SettlementPauseReason.LedgerMismatch;
}

public enum NeedsYouKind
{
    Run,
    PoolStopped,
    Shortfall,
    /// <summary>A transfer waits for approval: Approve and Decline.</summary>
    Approval,
    /// <summary>An address waits to be confirmed or replaced: a link to it.</summary>
    Destination,
    /// <summary>A transfer has not been seen at the main account a day after it left: "It arrived".</summary>
    Arrival,
    /// <summary>A payout withdrawal waits for a decision or a look: a link to its page, for who may manage payouts.</summary>
    Payout
}

public sealed class NeedsYouRowViewModel
{
    public NeedsYouKind Kind { get; init; }
    public required string Sentence { get; init; }
    public string? RunId { get; init; }
    public string? PoolId { get; init; }
    /// <summary>The <c>UpdatedAt</c> of the pool the row was made for, in UTC ticks.</summary>
    public long PoolSeen { get; init; }
    /// <summary>The <c>UpdatedAt</c> of the run the row was made for, in UTC ticks.</summary>
    public long RunSeen { get; init; }
    public string? DestinationId { get; init; }
    /// <summary>
    /// What the address of the page carries so that the address the row speaks of is on it: the list of
    /// the addresses without its filters, at the page the address is on. Null for a row of another kind.
    /// </summary>
    public IReadOnlyDictionary<string, string>? DestinationPage { get; init; }
    public string? PayoutWithdrawalId { get; init; }
}

/// <summary>What waits for a person beyond the rows "Needs you" lists: how many of which kind, and where they are listed.</summary>
public sealed class NeedsYouMoreViewModel
{
    /// <summary>The kind the rows are of.</summary>
    public NeedsYouKind Kind { get; init; }
    public int Count { get; init; }
    /// <summary>The part of the page the rest is listed in.</summary>
    public required string Fragment { get; init; }
    /// <summary>What the address of the page carries so that the list shows them, the store aside.</summary>
    public required IReadOnlyDictionary<string, string> Values { get; init; }
}

/// <summary>Which pools the list shows.</summary>
public static class PoolShows
{
    /// <summary>Something is in them: available, reserved or missing.</summary>
    public const string Funds = "funds";
    /// <summary>They wait for a person: three runs in a row failed, or something is missing.</summary>
    public const string Needs = "needs";
    public static readonly IReadOnlyList<string> All = [Funds, Needs];
}

/// <summary>What the pools of the page "Settlement" are narrowed to.</summary>
public sealed class PoolFilterViewModel
{
    /// <summary>The store's exchange accounts that have a pool.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Accounts { get; init; } = [];
    /// <summary>The id of the account whose pools are shown; null for every account.</summary>
    public string? Account { get; init; }
    /// <summary>The assets the store has a pool of.</summary>
    public IReadOnlyList<string> Assets { get; init; } = [];
    public string? Asset { get; init; }
    /// <summary>One of <see cref="PoolShows"/>; null for every pool.</summary>
    public string? Show { get; init; }
    /// <summary>How many pools the store has, whatever the list is narrowed to.</summary>
    public int Of { get; init; }

    public bool Active => Account is not null || Asset is not null || Show is not null;
    /// <summary>The form is worth its place: there is more than one pool to choose among, or the list is narrowed.</summary>
    public bool Offered => Of > 1 || Active;
}

/// <summary>What the main account's addresses of the page "Settlement" are narrowed to.</summary>
public sealed class DestinationFilterViewModel
{
    /// <summary>The word the address carries for "only the addresses that wait for a person".</summary>
    public const string Needs = "needs";

    /// <summary>The assets the store has an address in use for.</summary>
    public IReadOnlyList<string> Assets { get; init; } = [];
    public string? Asset { get; init; }
    /// <summary>Only the addresses that wait to be confirmed or replaced.</summary>
    public bool NeedsOnly { get; init; }
    /// <summary>How many addresses in use the store has, whatever the list is narrowed to.</summary>
    public int Of { get; init; }

    public bool Active => Asset is not null || NeedsOnly;
    public bool Offered => Of > 1 || Active;
}

/// <summary>What the open runs of the page "Settlement" are narrowed to.</summary>
public sealed class OpenRunFilterViewModel
{
    /// <summary>The states a run that has not ended can be in, in the order a run goes through them.</summary>
    public static readonly IReadOnlyList<SettlementRunState> States =
        [SettlementRunState.AwaitingApproval, SettlementRunState.Ready, SettlementRunState.Running, SettlementRunState.NeedsPerson];

    public SettlementRunState? State { get; init; }
    /// <summary>How many open runs the store has, whatever the list is narrowed to.</summary>
    public int Of { get; init; }

    public bool Active => State is not null;
    public bool Offered => Of > 1 || Active;
}

public sealed class PoolRowViewModel
{
    public required string Id { get; init; }
    public required string AccountLabel { get; init; }
    public required string ExchangeName { get; init; }
    public required string Asset { get; init; }
    public decimal Available { get; init; }
    public decimal Reserved { get; init; }
    public decimal Shortfall { get; init; }
    /// <summary>What happens next, as the planner wrote it; empty when it wrote nothing.</summary>
    public string Note { get; init; } = "";
    public DateTimeOffset? PlanAfter { get; init; }
    public long Seen { get; init; }
    /// <summary>The pool's account is paused because its balance is lower than the ledger: "Take out of the pool" is offered.</summary>
    public bool CanTakeOut { get; init; }
}

public sealed class RunRowViewModel
{
    public required string Id { get; init; }
    public SettlementRunKind Kind { get; init; }
    public SettlementRunState State { get; init; }
    public required string AccountLabel { get; init; }
    public required string Asset { get; init; }
    public decimal Amount { get; init; }
    public string? TargetAsset { get; init; }
    public required string Sentence { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    /// <summary>The run's <c>UpdatedAt</c> in UTC ticks, posted back with a decision.</summary>
    public long Seen { get; init; }
    /// <summary>A transfer that waits for approval: Approve and Decline are open.</summary>
    public bool CanApprove { get; init; }
    /// <summary>Where a transfer that left is: waiting to be seen at the main account, or overdue.</summary>
    public string? ArrivalSentence { get; init; }
    /// <summary>"It arrived" is open: the withdrawal is done and its arrival awaited.</summary>
    public bool CanConfirmArrival { get; init; }
}

/// <summary>The page of one run: its steps, its decisions and what a person can decide now.</summary>
public sealed class SettlementRunViewModel
{
    public required string StoreId { get; init; }
    public required RunRowViewModel Run { get; init; }
    public required string ExchangeName { get; init; }
    public string Reason { get; init; } = "";
    public decimal ReservedAmount { get; init; }
    public decimal? PlannedPrice { get; init; }
    public long Seen { get; init; }
    public IReadOnlyList<StepRowViewModel> Steps { get; init; } = [];
    public IReadOnlyList<DecisionRowViewModel> Decisions { get; init; } = [];
    /// <summary>The run waits for a person over a transfer back to the funding wallet.</summary>
    public bool TransferBackOpen { get; init; }
    /// <summary>A second form one of the step's decisions asked for.</summary>
    public StepFollowUpViewModel? FollowUp { get; set; }
    /// <summary>For a transfer: the main account, the network and the address it goes to.</summary>
    public string? MainAccountLabel { get; init; }
    public string? Network { get; init; }
    public string? Address { get; init; }
    public string? Memo { get; init; }
    /// <summary>The transfer proves a newly confirmed address.</summary>
    public bool IsProof { get; init; }
}

public sealed class StepRowViewModel
{
    public required string Id { get; init; }
    public int Seq { get; init; }
    public SettlementStepKind Kind { get; init; }
    public required string KindText { get; init; }
    public SettlementStepState State { get; init; }
    public required string ClientId { get; init; }
    public string? ExternalId { get; init; }
    public string? RawStatus { get; init; }
    public required string Asset { get; init; }
    public decimal Amount { get; init; }
    public string? Market { get; init; }
    public decimal? PlannedFee { get; init; }
    public decimal? Sold { get; init; }
    public decimal? Received { get; init; }
    public decimal? Fee { get; init; }
    public string? FeeAsset { get; init; }
    public string? TxId { get; init; }
    /// <summary>Where the transaction can be looked at on its network; null when there is no such place.</summary>
    public string? TxLink { get; init; }
    public decimal? BalanceBefore { get; init; }
    public decimal? PriceBeforeSend { get; init; }
    /// <summary>For a sale that sold something: what it brought for each unit sold.</summary>
    public decimal? PriceGot { get; init; }
    public DateTimeOffset? RequestedAt { get; init; }
    public DateTimeOffset? AnsweredAt { get; init; }
    public DateTimeOffset? LastLookupAt { get; init; }
    public int LookupCount { get; init; }
    public string? Error { get; init; }
    public long Seen { get; init; }
    public bool CanSayHappened { get; init; }
    public bool CanSayNotHappened { get; init; }
    public bool CanSayFailedAtExchange { get; init; }
    public bool CanCloseSale { get; init; }
    /// <summary>A withdrawal taken for a day: the person says how much left the account.</summary>
    public bool CanSayLeft { get; init; }
    /// <summary>The most that can have left the account: the amount and the planned fee.</summary>
    public decimal LeftMost { get; init; }
    public bool HasDecision => CanSayHappened || CanSayNotHappened || CanSayFailedAtExchange || CanCloseSale || CanSayLeft;
}

public sealed class DecisionRowViewModel
{
    public DateTimeOffset At { get; init; }
    public required string Who { get; init; }
    public required string Action { get; init; }
    public string Note { get; init; } = "";
}

/// <summary>What a step's decision asked for before it can be taken.</summary>
public sealed class StepFollowUpViewModel
{
    public required string StepId { get; init; }
    public long Seen { get; init; }
    /// <summary>StepHappened: the exchange cannot look the request up by the id; the person gives the figures.</summary>
    public bool NeedsWord { get; init; }
    public string? ExternalId { get; init; }
    /// <summary>
    /// StepHappened: the exchange lists the id for a withdrawal that differs from this one; the form takes
    /// the decision only with its box ticked.
    /// </summary>
    public bool NeedsDifferenceBox { get; init; }
    /// <summary>The note the first form carried, kept for the second.</summary>
    public string? Note { get; init; }
    /// <summary>The figures are those of a sale.</summary>
    public bool IsSale { get; init; }
    /// <summary>StepDidNotHappen or StepFailedAtExchange: the balance does not show that nothing left the account.</summary>
    public bool NeedsBalanceBox { get; init; }
    /// <summary>Which of the two decisions the box is for.</summary>
    public bool FailedAtExchange { get; init; }
    public decimal? BalanceBefore { get; init; }
    public decimal? BalanceNow { get; init; }
    /// <summary>What deposits put into the balance since the request, when they were read.</summary>
    public decimal? CreditedSince { get; init; }
    /// <summary>What was credited to the account since the request could not be counted.</summary>
    public bool DepositsUncounted { get; init; }
    /// <summary>What the balance would be at least, had nothing left the account. Null unless deposits were counted.</summary>
    public decimal? BalanceExpected => BalanceBefore + CreditedSince;
}

/// <summary>
/// Where a list that is shown a page at a time is, and what the links to its other pages carry. The page
/// is asked for in the address, so nothing in it is believed: a size the list does not offer is the
/// default, and a start before the first row is the first row.
/// </summary>
public sealed class ListPagerViewModel
{
    /// <summary>The sizes of a page a reader can choose, as BTCPay Server's own lists offer them.</summary>
    public static readonly IReadOnlyList<int> Sizes = [50, 100, 250, 500];
    public const int DefaultSize = 50;
    /// <summary>
    /// How many rows back a list pages, and how far it counts. A page further back costs the database
    /// every row before it, so beyond this the reader narrows the filters instead.
    /// </summary>
    public const int Reach = 10_000;

    public static int SizeOf(int count) => Sizes.Contains(count) ? count : DefaultSize;

    public static int StartOf(int skip) => Math.Clamp(skip, 0, Reach);

    /// <summary>
    /// Where a page starts in a list that was read whole and has <paramref name="total"/> rows. A start
    /// beyond the last row is the start of the last page: rows leave such a list while a person looks at
    /// it, and that should not leave an empty page.
    /// </summary>
    public static int StartOfWhole(int skip, int size, int total) => total <= 0 ? 0 : Math.Clamp(skip, 0, (total - 1) / size * size);

    public required string Controller { get; init; }
    public required string Action { get; init; }
    public required string StoreId { get; init; }
    /// <summary>The part of the page the list is in, so that a link leaves the browser there.</summary>
    public string? Fragment { get; init; }
    /// <summary>How many rows come before this page.</summary>
    public int Skip { get; init; }
    /// <summary>How many rows a page holds.</summary>
    public int Count { get; init; } = DefaultSize;
    /// <summary>How many rows this page shows.</summary>
    public int Shown { get; init; }
    /// <summary>How many rows the list has, counted no further than <see cref="Reach"/>.</summary>
    public int Total { get; init; }
    /// <summary>The list has more rows than were counted.</summary>
    public bool TotalIsMore { get; init; }
    /// <summary>There are rows after this page.</summary>
    public bool HasNext { get; init; }
    /// <summary>What the address carries besides the page: the filters that are set.</summary>
    public IReadOnlyDictionary<string, string> Query { get; init; } = new Dictionary<string, string>();
    /// <summary>
    /// The names the address gives the start and the size of this list. A page with more than one list
    /// gives each list names of its own, so that one list is paged without moving another.
    /// </summary>
    public string SkipName { get; init; } = "skip";
    public string CountName { get; init; } = "count";
    /// <summary>
    /// What the address carries for the other lists of the same page: their filters, their starts and their
    /// sizes. Every link and every form of this list keeps it.
    /// </summary>
    public IReadOnlyDictionary<string, string> Others { get; init; } = new Dictionary<string, string>();

    /// <summary>The page was asked for beyond the last row.</summary>
    public bool BeyondEnd => Skip > 0 && Shown == 0;

    /// <summary>The next page would start further back than the list pages.</summary>
    public bool AtReach => HasNext && Skip + Count > Reach;

    /// <summary>What the address of a page of this list carries, the store aside.</summary>
    public Dictionary<string, string> Values(int skip, int count)
    {
        var values = new Dictionary<string, string>(Others, StringComparer.Ordinal);
        foreach (var (name, value) in Query)
            values[name] = value;
        if (skip > 0)
            values[SkipName] = skip.ToString(CultureInfo.InvariantCulture);
        if (count != DefaultSize)
            values[CountName] = count.ToString(CultureInfo.InvariantCulture);
        return values;
    }

    /// <summary>
    /// What the address of the list without its filters carries: the size of a page, and what the other
    /// lists of the page have. A form that narrows the list sends the same along with its fields.
    /// </summary>
    public Dictionary<string, string> Cleared()
    {
        var values = new Dictionary<string, string>(Others, StringComparer.Ordinal);
        if (Count != DefaultSize)
            values[CountName] = Count.ToString(CultureInfo.InvariantCulture);
        return values;
    }

    /// <summary>
    /// The pager of a list that was read whole and is shown a page at a time: <paramref name="total"/> is
    /// how many rows the narrowed list has. The page starts where <see cref="StartOfWhole"/> says.
    /// </summary>
    public static ListPagerViewModel OfWhole(string controller, string action, string storeId, string fragment, string skipName, string countName,
        int skip, int count, int total, IReadOnlyDictionary<string, string> query, IReadOnlyDictionary<string, string> others)
    {
        var size = SizeOf(count);
        var start = StartOfWhole(skip, size, total);
        return new ListPagerViewModel
        {
            Controller = controller,
            Action = action,
            StoreId = storeId,
            Fragment = fragment,
            SkipName = skipName,
            CountName = countName,
            Skip = start,
            Count = size,
            Shown = Math.Clamp(total - start, 0, size),
            Total = total,
            HasNext = start + size < total,
            Query = query,
            Others = others
        };
    }
}

/// <summary>
/// A range of days a list is narrowed to, as the address carried it and as it was understood. A day is a
/// day of the time zone the page shows its times in, which the browser sends along; without one it is a
/// day of UTC. A day that cannot be read narrows nothing and is told beside its field.
/// </summary>
public sealed class DayRangeViewModel
{
    public const string NotADayText = "This is not a day. Write it as 2026-01-31.";
    public const string BeforeFirstDayText = "This day is before the first day.";
    private const string DayFormat = "yyyy-MM-dd";

    /// <summary>The first day, as it was typed.</summary>
    public string From { get; private init; } = "";
    /// <summary>The last day, as it was typed.</summary>
    public string To { get; private init; } = "";
    public string? FromError { get; private init; }
    public string? ToError { get; private init; }
    /// <summary>The time zone the days were taken in, by its name.</summary>
    public string TimeZone { get; private init; } = "UTC";
    /// <summary>The address named the time zone, so the form carries it on as it is.</summary>
    public bool TimeZoneGiven { get; private init; }
    /// <summary>The first moment of the first day; null when no first day narrows the list.</summary>
    public DateTimeOffset? Since { get; private init; }
    /// <summary>The first moment after the last day; null when no last day narrows the list.</summary>
    public DateTimeOffset? Before { get; private init; }

    public bool Narrows => Since is not null || Before is not null;
    public bool Asked => From.Length > 0 || To.Length > 0;

    public static DayRangeViewModel Read(string? from, string? to, string? timeZone)
    {
        var zone = TimeZoneInfo.Utc;
        var given = false;
        // A name the server does not know is no zone: the days are then days of UTC, and the page says so.
        if (timeZone?.Trim() is { Length: > 0 and <= 64 } name && TimeZoneInfo.TryFindSystemTimeZoneById(name, out var found))
        {
            zone = found;
            given = true;
        }

        from = from?.Trim() ?? "";
        to = to?.Trim() ?? "";
        var first = Day(from);
        var last = Day(to);
        var fromError = from.Length > 0 && first is null ? NotADayText : null;
        var toError = to.Length > 0 && last is null ? NotADayText : first is not null && last is not null && last < first ? BeforeFirstDayText : null;
        if (toError is not null)
            last = null;
        return new DayRangeViewModel
        {
            From = Cut(from),
            To = Cut(to),
            FromError = fromError,
            ToError = toError,
            TimeZone = given ? zone.Id : "UTC",
            TimeZoneGiven = given,
            Since = first is { } f ? StartOf(f, zone) : null,
            Before = last is { } l && l < DateOnly.MaxValue ? StartOf(l.AddDays(1), zone) : null
        };
    }

    private static DateOnly? Day(string text) =>
        DateOnly.TryParseExact(text, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    // What cannot be a day is shown again so that it can be corrected, but not at any length.
    private static string Cut(string text) => text.Length <= 32 ? text : text[..32];

    private static DateTimeOffset StartOf(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        // Where the clocks are put forward at midnight the day starts at the first time that exists.
        for (var i = 0; i < 4 && zone.IsInvalidTime(local); i++)
            local = local.AddMinutes(30);
        try
        {
            return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
        }
        catch (ArgumentException)
        {
            // The first and the last day a date can name have no start in every zone.
            return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Utc));
        }
    }
}

/// <summary>
/// What the address of the page "Settlement" asked of the ended runs: the filters and the page. Nothing in
/// it is believed; what cannot be read narrows nothing.
/// </summary>
public sealed record RunListQuery(string? Account = null, string? Kind = null, string? State = null,
    string? From = null, string? To = null, string? TimeZone = null, int Skip = 0, int Count = 0);

/// <summary>
/// The names the address of the page "Settlement" gives what its lists are narrowed to and where each of
/// them is. The ended runs came first and keep the plain names; every other list has names of its own.
/// </summary>
public static class SettlementListNames
{
    public const string PoolAccount = "poolAccount";
    public const string PoolAsset = "poolAsset";
    public const string PoolShow = "poolShow";
    public const string PoolSkip = "poolSkip";
    public const string PoolCount = "poolCount";
    public const string DestAsset = "destAsset";
    public const string DestShow = "destShow";
    public const string DestSkip = "destSkip";
    public const string DestCount = "destCount";
    public const string OpenState = "openState";
    public const string OpenSkip = "openSkip";
    public const string OpenCount = "openCount";
    public const string Account = "account";
    public const string Kind = "kind";
    public const string State = "state";
    public const string From = "from";
    public const string To = "to";
    public const string TimeZone = "tz";
    public const string Skip = "skip";
    public const string Count = "count";

    /// <summary>Every name, in the order the page has its lists.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        PoolAccount, PoolAsset, PoolShow, PoolSkip, PoolCount, DestAsset, DestShow, DestSkip, DestCount, OpenState, OpenSkip, OpenCount,
        Account, Kind, State, From, To, TimeZone, Skip, Count
    ];
}

/// <summary>
/// What the address of the page "Settlement" asked of its lists beside the ended runs: the pools, the main
/// account's addresses and the open runs. Nothing in it is believed; what cannot be read narrows nothing.
/// </summary>
public sealed record SettlementListsQuery(
    string? PoolAccount = null, string? PoolAsset = null, string? PoolShow = null, int PoolSkip = 0, int PoolCount = 0,
    string? DestAsset = null, string? DestShow = null, int DestSkip = 0, int DestCount = 0,
    string? OpenState = null, int OpenSkip = 0, int OpenCount = 0);

/// <summary>What the ended runs of the page "Settlement" are narrowed to.</summary>
public sealed class RunFilterViewModel
{
    /// <summary>The exchange accounts of the store a reader can choose from.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Accounts { get; init; } = [];
    /// <summary>The id of the account whose runs are shown; null for every account.</summary>
    public string? Account { get; init; }
    public SettlementRunKind? Kind { get; init; }
    /// <summary>The state the runs ended in; null for every one.</summary>
    public SettlementRunState? State { get; init; }
    /// <summary>The days the runs ended on.</summary>
    public DayRangeViewModel Days { get; init; } = DayRangeViewModel.Read(null, null, null);

    /// <summary>Something narrows the list.</summary>
    public bool Active => Account is not null || Kind is not null || State is not null || Days.Narrows;
    /// <summary>The form is shown with what was typed, also when none of it could be used.</summary>
    public bool Asked => Active || Days.Asked;
}
