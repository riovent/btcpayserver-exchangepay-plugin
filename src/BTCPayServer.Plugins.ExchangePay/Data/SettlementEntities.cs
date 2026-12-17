using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Data;

// The rows of settlement and of payouts paid from an exchange account. Nothing reads or writes them
// yet: they come first so that every later piece finds its tables. All ids are texts made by the code,
// as in the older tables, except the id of a ledger entry, which the database counts up.

/// <summary>What a ledger entry stands for. The sign of its amount follows from the kind.</summary>
public enum SettlementEntryKind
{
    /// <summary>Plus: a deposit that was counted.</summary>
    DepositCredit,
    /// <summary>Minus: a counted deposit that stopped being settled.</summary>
    DepositReversal,
    /// <summary>Minus: what a sale sold, in the pool of the sold asset.</summary>
    SaleOut,
    /// <summary>Plus: what a sale brought, in the pool of the target asset.</summary>
    SaleIn,
    /// <summary>Minus: a sale's fee that was paid in another asset than the target.</summary>
    Fee,
    /// <summary>Minus: what left the account in a transfer to the main account.</summary>
    ForwardOut,
    /// <summary>Minus: the fee the exchange took for that transfer on top of the amount.</summary>
    WithdrawFee,
    /// <summary>Minus: the part of a BTCPay payout that came out of the pool.</summary>
    PayoutOut,
    /// <summary>A person's correction. Always carries a decision.</summary>
    Adjustment
}

public enum SettlementRunKind
{
    /// <summary>One sale of a pool for the target asset.</summary>
    Convert,
    /// <summary>One transfer of a pool to the main account.</summary>
    Forward
}

/// <summary>
/// The states of a run. The first four are the open ones: the database lets a pool have one run in any
/// of them (<see cref="ExchangePayDbContext.OpenRunIndex"/>).
/// </summary>
public enum SettlementRunState
{
    AwaitingApproval,
    Ready,
    Running,
    NeedsPerson,
    Done,
    Failed,
    Cancelled
}

/// <summary>Whether a transfer was seen arriving at the main account.</summary>
public enum ArrivalState
{
    None,
    Waiting,
    Arrived,
    Overdue
}

public enum SettlementStepKind
{
    TransferToTrading,
    Sell,
    TransferToFunding,
    Withdraw
}

/// <summary>The states of one request that moves money.</summary>
public enum SettlementStepState
{
    Planned,
    Sending,
    Accepted,
    Unknown,
    Done,
    Failed,
    Refused,
    NotSent,
    Cancelled
}

/// <summary>Who pays the withdrawal fee of a payout, as the person confirmed it on the Send page.</summary>
public enum PayoutFeeMode
{
    OnTop,
    FromAmount
}

/// <summary>
/// The states of a payout's withdrawal. Refused, Failed, NotSent, TakenBack and Duplicate say that
/// nothing left the account for this row: only then may the payout get another row
/// (<see cref="ExchangePayDbContext.OpenPayoutIndex"/>).
/// </summary>
public enum PayoutWithdrawalState
{
    Created,
    Queued,
    Sending,
    Accepted,
    Unknown,
    Completed,
    Failed,
    Refused,
    NotSent,
    TakenBack,
    Duplicate
}

/// <summary>Why settlement is stopped for a store or an exchange account.</summary>
public enum SettlementPauseReason
{
    ByPerson,
    LedgerMismatch,
    BalanceLowerThanLedger,
    PriceFarOff,
    LateResult,
    KeyChanged
}

/// <summary>
/// What the plugin credited to one store's invoices in one asset on one exchange account and has not
/// sold or sent away. The database refuses a negative figure, and a pool that is both in credit and short.
/// </summary>
public class SettlementPoolData
{
    public string Id { get; set; } = null!;
    public string StoreId { get; set; } = null!;
    public string AccountKey { get; set; } = null!;
    public string Asset { get; set; } = null!;
    /// <summary>What a run may take.</summary>
    public decimal Available { get; set; }
    /// <summary>What open runs and open payout withdrawals hold.</summary>
    public decimal Reserved { get; set; }
    /// <summary>What was sold or sent without cover, after a counted deposit failed. Paid down before anything is available again.</summary>
    public decimal Shortfall { get; set; }
    /// <summary>When the pool is planned next. Null while nothing is due.</summary>
    public DateTimeOffset? PlanAfter { get; set; }
    /// <summary>Why the last planning made no run.</summary>
    public string? PlanNote { get; set; }
    /// <summary>Failed runs in a row.</summary>
    public int FailedRuns { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// One line of the ledger: every change of a pool is one entry. The database refuses to change or
/// delete an entry, and to book a second entry of the same kind for one step or one payout withdrawal.
/// </summary>
public class SettlementEntryData
{
    /// <summary>Counted up by the database, so the entries of a pool can be read in the order they were written.</summary>
    public long Id { get; set; }
    public string PoolId { get; set; } = null!;
    public SettlementEntryKind Kind { get; set; }
    /// <summary>Signed: plus adds to the pool, minus takes from it.</summary>
    public decimal Amount { get; set; }
    /// <summary>The id of the row in Deposits, for an entry about a deposit.</summary>
    public string? DepositRowId { get; set; }
    public string? StepId { get; set; }
    public string? PayoutWithdrawalId { get; set; }
    public string? DecisionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>One piece of settlement work on one account: one conversion or one transfer to the main account.</summary>
public class SettlementRunData
{
    public string Id { get; set; } = null!;
    public string StoreId { get; set; } = null!;
    public string AccountId { get; set; } = null!;
    public string AccountKey { get; set; } = null!;
    /// <summary>Copied from the account: which exchange account's turn the run waits for.</summary>
    public string HoldKey { get; set; } = null!;
    public SettlementRunKind Kind { get; set; }
    public string Asset { get; set; } = null!;
    public string? TargetAsset { get; set; }
    public string PoolId { get; set; } = null!;
    /// <summary>What the run sells or sends.</summary>
    public decimal Amount { get; set; }
    /// <summary>What the run still holds in the pool: the amount, plus the fee for a transfer.</summary>
    public decimal ReservedAmount { get; set; }
    public SettlementRunState State { get; set; }
    /// <summary>Why the run ended, or what it waits for. The pages print it.</summary>
    public string Reason { get; set; } = "";
    /// <summary>True for the small transfer that proves a destination.</summary>
    public bool IsProof { get; set; }
    public decimal? PlannedPrice { get; set; }
    public decimal? PlannedValue { get; set; }
    /// <summary>The server process that works on the run, and until when by the database's clock.</summary>
    public string? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public string? DestinationId { get; set; }
    /// <summary>The amount that should arrive at the main account.</summary>
    public decimal? ExpectedArrival { get; set; }
    public ArrivalState ArrivalState { get; set; }
    /// <summary>
    /// True while the run is a transfer to a main account whose arrival nobody awaits yet. The database
    /// computes it from the kind and the arrival state whenever the row is written, so it cannot fall
    /// behind them, and it is never set from here.
    /// </summary>
    public bool NotAwaited { get; private set; }
    /// <summary>
    /// The main account's own id of the deposit that was taken as this run's arrival. The database lets
    /// one deposit at a destination be the arrival of one run only.
    /// </summary>
    public string? ArrivalDepositId { get; set; }
    public decimal? ArrivedAmount { get; set; }
    public DateTimeOffset? ArrivedAt { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
}

/// <summary>
/// One request to the exchange that moves money. A row is one sending and is never sent a second time;
/// its client id is stored before the request leaves and is unique for good.
/// </summary>
public class SettlementStepData
{
    public string Id { get; set; } = null!;
    public string RunId { get; set; } = null!;
    /// <summary>The place of the step in its run.</summary>
    public int Seq { get; set; }
    public SettlementStepKind Kind { get; set; }
    public string ClientId { get; set; } = null!;
    public string Asset { get; set; } = null!;
    /// <summary>The amount of the request. It is read from here when the request is sent, never worked out again.</summary>
    public decimal Amount { get; set; }
    /// <summary>The pair of a sale.</summary>
    public string? Market { get; set; }
    /// <summary>The two wallets of a transfer between wallets.</summary>
    public WalletKind? FromWallet { get; set; }
    public WalletKind? ToWallet { get; set; }
    public string? Chain { get; set; }
    public string? NetworkId { get; set; }
    public string? Address { get; set; }
    public string? Memo { get; set; }
    /// <summary>The flat withdrawal fee the run was planned with.</summary>
    public decimal? PlannedFee { get; set; }
    public SettlementStepState State { get; set; }
    /// <summary>The exchange's own id of the order, transfer or withdrawal.</summary>
    public string? ExternalId { get; set; }
    public string? RawStatus { get; set; }
    public decimal? Sold { get; set; }
    public decimal? Received { get; set; }
    public decimal? Fee { get; set; }
    public string? FeeAsset { get; set; }
    public string? TxId { get; set; }
    /// <summary>The balance of the wallet the step takes from, read just before sending.</summary>
    public decimal? BalanceBefore { get; set; }
    /// <summary>
    /// The database's time right before the exchange was asked for <see cref="BalanceBefore"/>: what was
    /// credited to the account before it is in that balance. Null when the balance was not read, and for
    /// a request sent before this time was kept.
    /// </summary>
    public DateTimeOffset? BalanceBeforeAt { get; set; }
    /// <summary>
    /// For a sale: the best bid of the exchange's public ticker read just before it was sent (the second
    /// check of the price guard). The third check compares the price the sale got with it.
    /// </summary>
    public decimal? PriceBeforeSend { get; set; }
    public DateTimeOffset? RequestedAt { get; set; }
    public DateTimeOffset? AnsweredAt { get; set; }
    /// <summary>Until when a request with an unknown outcome is looked up before a person is asked.</summary>
    public DateTimeOffset? LookupUntil { get; set; }
    public DateTimeOffset? NextLookupAt { get; set; }
    public DateTimeOffset? LastLookupAt { get; set; }
    public int LookupCount { get; set; }
    /// <summary>When a lookup first did not find the request.</summary>
    public DateTimeOffset? AbsentSeenAt { get; set; }
    public string? Error { get; set; }
    /// <summary>The decision that settled the step, when a person did.</summary>
    public string? DecisionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A deposit address of the main account that transfers are sent to. One row per store, main account, asset and network is the current one.</summary>
public class SettlementDestinationData
{
    public string Id { get; set; } = null!;
    public string StoreId { get; set; } = null!;
    public string MainAccountId { get; set; } = null!;
    public string MainAccountKey { get; set; } = null!;
    public string Asset { get; set; } = null!;
    public string NetworkId { get; set; } = null!;
    public string Chain { get; set; } = null!;
    public string Address { get; set; } = null!;
    public string? Memo { get; set; }
    /// <summary>When the address was last read from the main account and found unchanged.</summary>
    public DateTimeOffset ReadAt { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public string? ConfirmedBy { get; set; }
    public decimal? ProofAmount { get; set; }
    public string? ProofRunId { get; set; }
    public DateTimeOffset? ProvenAt { get; set; }
    public DateTimeOffset? SuspendedAt { get; set; }
    /// <summary>The sentence the page prints for a suspended destination.</summary>
    public string? SuspendedReason { get; set; }
    /// <summary>Set when another row took this one's place. The row stays as a record.</summary>
    public DateTimeOffset? ReplacedAt { get; set; }
}

/// <summary>Something a person chose on a page, with who and when. The database refuses to change or delete it.</summary>
public class DecisionData
{
    public string Id { get; set; } = null!;
    public string StoreId { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public DateTimeOffset At { get; set; }
    /// <summary>The name of the decision. The names are given by the code that writes decisions.</summary>
    public string Action { get; set; } = null!;
    public string? RunId { get; set; }
    public string? StepId { get; set; }
    public string? PayoutWithdrawalId { get; set; }
    /// <summary>The entry of a gift card the decision is about.</summary>
    public string? GiftCardId { get; set; }
    public string? AccountId { get; set; }
    public string? PoolId { get; set; }
    public string? DestinationId { get; set; }
    /// <summary>JSON of the figures the decision was made with.</summary>
    public string Details { get; set; } = "{}";
    /// <summary>What the person typed, if anything.</summary>
    public string Note { get; set; } = "";
}

/// <summary>A stop for one store or one exchange account. At most one open pause per scope and reason.</summary>
public class SettlementPauseData
{
    private const string AccountPrefix = "account:";

    /// <summary>The scope of a pause that stops one exchange account, in every store that connected it.</summary>
    public static string AccountScope(string accountKey) => AccountPrefix + accountKey;
    /// <summary>The exchange account a scope stops, or null when it is the scope of a store.</summary>
    public static string? AccountKeyOf(string scope) =>
        scope.StartsWith(AccountPrefix, StringComparison.Ordinal) ? scope[AccountPrefix.Length..] : null;
    /// <summary>The scope of a pause that stops one store.</summary>
    public static string StoreScope(string storeId) => $"store:{storeId}";

    public string Id { get; set; } = null!;
    /// <summary>"store:{storeId}" or "account:{accountKey}".</summary>
    public string Scope { get; set; } = null!;
    public SettlementPauseReason Reason { get; set; }
    /// <summary>The figures of the moment the pause was set.</summary>
    public string Detail { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Null when the plugin set the pause itself.</summary>
    public string? CreatedBy { get; set; }
    public DateTimeOffset? LiftedAt { get; set; }
    public string? LiftedBy { get; set; }
}

/// <summary>
/// What limits the money requests of one exchange account: who may send right now, and until when
/// nothing is sent after the exchange asked for a pause.
/// </summary>
public class ExchangeAccountLimitData
{
    public string HoldKey { get; set; } = null!;
    /// <summary>"run:{id}" or "payout:{id}", or null while nobody has the turn.</summary>
    public string? HeldBy { get; set; }
    public DateTimeOffset? HeldSince { get; set; }
    public DateTimeOffset? RateLimitedUntil { get; set; }
    /// <summary>How long to wait after the next answer that says "too many requests".</summary>
    public TimeSpan Backoff { get; set; }
    /// <summary>A withdrawal is looked up by client id at most once a minute for one exchange account.</summary>
    public DateTimeOffset? WithdrawalLookupNotBefore { get; set; }
}

/// <summary>
/// The withdrawal that pays one BTCPay payout from an exchange account. The database lets a payout have
/// one row that could still move money, or has, at a time: that is the rule against paying twice.
/// </summary>
public class PayoutWithdrawalData
{
    public string Id { get; set; } = null!;
    /// <summary>BTCPay's id of the payout.</summary>
    public string PayoutId { get; set; } = null!;
    public string StoreId { get; set; } = null!;
    public string AccountId { get; set; } = null!;
    public string AccountKey { get; set; } = null!;
    public string HoldKey { get; set; } = null!;
    public string Asset { get; set; } = null!;
    public string NetworkId { get; set; } = null!;
    public string Chain { get; set; } = null!;
    public string Address { get; set; } = null!;
    public string? Memo { get; set; }
    /// <summary>The amount of the payout.</summary>
    public decimal PayoutAmount { get; set; }
    /// <summary>The amount the request carries.</summary>
    public decimal RequestAmount { get; set; }
    /// <summary>The fee the person saw and confirmed.</summary>
    public decimal ConfirmedFee { get; set; }
    public PayoutFeeMode FeeMode { get; set; }
    public string ClientId { get; set; } = null!;
    /// <summary>The pool the payout takes from, when a part of it comes out of the ledger.</summary>
    public string? PoolId { get; set; }
    /// <summary>What is reserved in that pool.</summary>
    public decimal PoolAmount { get; set; }
    public PayoutWithdrawalState State { get; set; }
    /// <summary>The state last written to BTCPay's payout for this row.</summary>
    public string? SyncedState { get; set; }
    public string? ExternalId { get; set; }
    public string? RawStatus { get; set; }
    public string? TxId { get; set; }
    /// <summary>The fee the exchange reports for the withdrawal, when it reports one.</summary>
    public decimal? Fee { get; set; }
    /// <summary>
    /// The amount the exchange lists for the withdrawal once it completed, when it lists one. Whether the
    /// fee is part of that figure is the exchange's own way of counting, so the row is held against both.
    /// </summary>
    public decimal? ReportedAmount { get; set; }
    public decimal? BalanceBefore { get; set; }
    /// <summary>The database's time right before the exchange was asked for <see cref="BalanceBefore"/>. Null as for a step.</summary>
    public DateTimeOffset? BalanceBeforeAt { get; set; }
    public DateTimeOffset? RequestedAt { get; set; }
    public DateTimeOffset? AnsweredAt { get; set; }
    public DateTimeOffset? LookupUntil { get; set; }
    public DateTimeOffset? NextLookupAt { get; set; }
    public DateTimeOffset? LastLookupAt { get; set; }
    public int LookupCount { get; set; }
    public DateTimeOffset? AbsentSeenAt { get; set; }
    public string? Error { get; set; }
    public string? DecisionId { get; set; }
    /// <summary>Set when a person has seen a difference that cannot be repaired.</summary>
    public DateTimeOffset? NotedAt { get; set; }
    /// <summary>
    /// True while the row shows a difference nobody noted. The database computes it from the row's other
    /// columns whenever the row is written, so it cannot fall behind them, and it is never set from here.
    /// </summary>
    public bool Unnoted { get; private set; }
    /// <summary>The user who pressed Send.</summary>
    public string StartedBy { get; set; } = null!;
    public string? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
}

/// <summary>A value the plugin keeps once for the whole server, such as the installation id.</summary>
public class PluginStateData
{
    public string Key { get; set; } = null!;
    public string Value { get; set; } = null!;
}
