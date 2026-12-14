using BTCPayServer.Plugins.ExchangePay.Data;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>The page "Settlement".</summary>
public sealed class SettlementPageViewModel
{
    public required string StoreId { get; init; }
    public bool Enabled { get; init; }
    public bool Convert { get; init; }
    public string TargetAsset { get; init; } = "";
    public DateTimeOffset? LedgerStartAt { get; init; }
    /// <summary>A person paused the store: the page offers "Resume" instead of "Pause".</summary>
    public bool PausedByPerson { get; init; }
    public IReadOnlyList<PauseRowViewModel> Pauses { get; init; } = [];
    public IReadOnlyList<NeedsYouRowViewModel> NeedsYou { get; init; } = [];
    public IReadOnlyList<PoolRowViewModel> Pools { get; init; } = [];
    /// <summary>The store's deposits counted since the ledger started that are not final after 14 days.</summary>
    public int NotFinalDeposits { get; init; }
    public IReadOnlyList<RunRowViewModel> OpenRuns { get; init; } = [];
    public IReadOnlyList<RunRowViewModel> History { get; init; } = [];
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
    /// <summary>The main accounts' addresses transfers go to, one per asset and network.</summary>
    public IReadOnlyList<DestinationRowViewModel> Destinations { get; init; } = [];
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
    public string? PayoutWithdrawalId { get; init; }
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
    /// <summary>The figures are those of a sale.</summary>
    public bool IsSale { get; init; }
    /// <summary>StepDidNotHappen or StepFailedAtExchange: the balance is lower than before the request.</summary>
    public bool NeedsBalanceBox { get; init; }
    /// <summary>Which of the two decisions the box is for.</summary>
    public bool FailedAtExchange { get; init; }
    public decimal? BalanceBefore { get; init; }
    public decimal? BalanceNow { get; init; }
}
