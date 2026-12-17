using BTCPayServer.Plugins.ExchangePay.Data;

namespace BTCPayServer.Plugins.ExchangePay.Models;

// ---- The page "Send from an exchange account" ---------------------------------

/// <summary>What the page shows: every payout it was asked for, loaded again, with what sending it would do.</summary>
public sealed class PayoutSendViewModel
{
    public required string StoreId { get; init; }
    public List<PayoutSendRowViewModel> Payouts { get; init; } = [];
    /// <summary>How many payouts were asked for beyond what one page sends.</summary>
    public int LeftOut { get; init; }
    /// <summary>The withdrawals the press on "Send" before this page wrote.</summary>
    public List<PayoutStartedViewModel> Started { get; init; } = [];

    public IEnumerable<PayoutSendRowViewModel> Sendable => Payouts.Where(p => p.CanSend);
}

/// <summary>A withdrawal that was just written, with the link to its page.</summary>
public sealed class PayoutStartedViewModel
{
    public required string RowId { get; init; }
    public required string Asset { get; init; }
    public decimal Amount { get; init; }
    public required string AccountLabel { get; init; }
}

public sealed class PayoutSendRowViewModel
{
    public required string PayoutId { get; init; }
    public string? Asset { get; init; }
    public decimal? Amount { get; init; }
    /// <summary>The destination as BTCPay stores it, which the form carries back.</summary>
    public string? Destination { get; init; }
    public string? Network { get; init; }
    public string? Address { get; init; }
    public string? Memo { get; init; }
    /// <summary>Why the payout cannot be sent at all; null when it can, or when only the accounts are in the way.</summary>
    public string? Reason { get; init; }
    /// <summary>The withdrawal that stands in the way or belongs to the payout, for the link to its page.</summary>
    public string? WithdrawalId { get; init; }
    /// <summary>The accounts that can pay it now, the lowest fee first.</summary>
    public List<PayoutOfferViewModel> Offers { get; init; } = [];
    /// <summary>The accounts that may pay payouts and cannot pay this one now, with the reason.</summary>
    public List<PayoutAccountRefusalViewModel> Refusals { get; init; } = [];
    /// <summary>The account the page proposes: the one the person chose before, or the one with the lowest fee.</summary>
    public string? ChosenAccountId { get; init; }
    /// <summary>An earlier withdrawal of this payout that a person settled as not sent.</summary>
    public string? EarlierSentence { get; init; }
    /// <summary>The exchange whose withdrawal history the person has to look at first.</summary>
    public string? EarlierExchange { get; init; }
    public bool LookedAtHistory { get; init; }
    /// <summary>What the last press on "Send" said about this payout.</summary>
    public string? Note { get; init; }

    public bool CanSend => Reason is null && Offers.Count > 0;
    /// <summary>The destination names a memo and no account that can pay knows one on the network.</summary>
    public bool MemoNotExpected => Offers.Count > 0 && Offers.All(o => o.MemoNotExpected);
}

/// <summary>What one account would do for a payout: the figures the person confirms.</summary>
public sealed class PayoutOfferViewModel
{
    public required string AccountId { get; init; }
    public required string AccountLabel { get; init; }
    public required string ExchangeName { get; init; }
    public decimal Fee { get; init; }
    /// <summary>What leaves the account: the amount and the fee.</summary>
    public decimal Total { get; init; }
    /// <summary>The payout names a memo, and this account's exchange knows none on the network.</summary>
    public bool MemoNotExpected { get; init; }
    /// <summary>How much of it comes out of the store's settlement pool.</summary>
    public decimal PoolAmount { get; init; }
}

public sealed class PayoutAccountRefusalViewModel
{
    public required string AccountLabel { get; init; }
    public required string ExchangeName { get; init; }
    public required string Reason { get; init; }
}

/// <summary>What the form of the page posts: for every payout what the person saw.</summary>
public sealed class PayoutSendInput
{
    public List<PayoutSendItemInput> Payouts { get; set; } = [];
}

public sealed class PayoutSendItemInput
{
    public string? PayoutId { get; set; }
    public string? Amount { get; set; }
    public string? Destination { get; set; }
    /// <summary>The account the person chose.</summary>
    public string? AccountId { get; set; }
    public bool LookedAtHistory { get; set; }
    public List<PayoutSendOfferInput> Offers { get; set; } = [];
}

/// <summary>The fee and the total the page showed for one account.</summary>
public sealed class PayoutSendOfferInput
{
    public string? AccountId { get; set; }
    public string? Fee { get; set; }
    public string? Total { get; set; }
}

// ---- The list and the page of one withdrawal ------------

/// <summary>A payout withdrawal as a list shows it.</summary>
public sealed class PayoutWithdrawalRowViewModel
{
    public required string Id { get; init; }
    public required string PayoutId { get; init; }
    public PayoutWithdrawalState State { get; init; }
    public required string AccountLabel { get; init; }
    public required string Asset { get; init; }
    public decimal Amount { get; init; }
    public required string Sentence { get; init; }
    /// <summary>A difference nothing can repair; null when there is none.</summary>
    public string? Difference { get; init; }
    /// <summary>The row waits for a person: a decision, or a difference nobody noted.</summary>
    public bool NeedsPerson { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
}

/// <summary>The payout withdrawals of a store: what waits for a person, what is on its way, what ended.</summary>
public sealed class PayoutWithdrawalsViewModel
{
    public required string StoreId { get; init; }
    /// <summary>The withdrawals that wait for a person, the oldest first, up to as many as a page lists.</summary>
    public List<PayoutWithdrawalRowViewModel> NeedsYou { get; init; } = [];
    /// <summary>How many more wait for a person than <see cref="NeedsYou"/> lists.</summary>
    public int NeedsYouMore { get; init; }
    /// <summary>The withdrawals that have not ended, the oldest first, up to as many as a page lists.</summary>
    public List<PayoutWithdrawalRowViewModel> Open { get; init; } = [];
    /// <summary>How many more have not ended than <see cref="Open"/> lists.</summary>
    public int OpenMore { get; init; }
    /// <summary>The page of the ended withdrawals that was asked for, the newest first.</summary>
    public List<PayoutWithdrawalRowViewModel> Ended { get; init; } = [];
    /// <summary>Something is on its way that ends without a person: the page loads itself again.</summary>
    public bool Refreshes { get; init; }
    /// <summary>The store has a payout withdrawal at all, whatever the page and the filters show of them.</summary>
    public bool Any { get; init; }
    /// <summary>The list is a part of another page: it shows the first rows and links to the page of its own.</summary>
    public bool Short { get; init; }
    /// <summary>The withdrawals that have not ended are the list that is shown a page at a time.</summary>
    public bool ShowsOpen { get; init; }
    /// <summary>The withdrawals that wait for a person are the list that is shown a page at a time, every one of them.</summary>
    public bool ShowsNeeds { get; init; }
    /// <summary>What the ended withdrawals were narrowed to.</summary>
    public PayoutFilterViewModel Filter { get; init; } = new();
    /// <summary>What the withdrawals that have not ended were narrowed to, where they are the list that is paged.</summary>
    public PayoutOpenFilterViewModel OpenFilter { get; init; } = new();
    /// <summary>Where in its list the page is; null for a store without a withdrawal.</summary>
    public ListPagerViewModel? Pager { get; init; }
}

/// <summary>
/// What the address of the list of payout withdrawals asked for: the filters of the ended ones, the page,
/// and whether the ones that have not ended are the list to page through. Nothing in it is believed; what
/// cannot be read narrows nothing.
/// </summary>
public sealed record PayoutListQuery(string? State = null, string? Asset = null, string? Payout = null,
    string? From = null, string? To = null, string? TimeZone = null, string? Show = null, int Skip = 0, int Count = 0);

/// <summary>What the ended payout withdrawals of the list are narrowed to.</summary>
public sealed class PayoutFilterViewModel
{
    /// <summary>The assets the store ever paid out, for the reader to choose from.</summary>
    public IReadOnlyList<string> Assets { get; init; } = [];
    /// <summary>The state the withdrawals ended in; null for every one.</summary>
    public PayoutWithdrawalState? State { get; init; }
    public string? Asset { get; init; }
    /// <summary>The id of the one payout whose withdrawals are shown, in whatever state they are.</summary>
    public string? Payout { get; init; }
    /// <summary>The days the withdrawals ended on.</summary>
    public DayRangeViewModel Days { get; init; } = DayRangeViewModel.Read(null, null, null);

    /// <summary>Something narrows the list.</summary>
    public bool Active => State is not null || Asset is not null || Payout is not null || Days.Narrows;
    /// <summary>The form is shown with what was typed, also when none of it could be used.</summary>
    public bool Asked => Active || Days.Asked;
}

/// <summary>What the payout withdrawals that have not ended are narrowed to when they are paged through.</summary>
public sealed class PayoutOpenFilterViewModel
{
    /// <summary>The assets the store ever paid out, for the reader to choose from.</summary>
    public IReadOnlyList<string> Assets { get; init; } = [];
    /// <summary>The state the withdrawals are in; null for every state a withdrawal that has not ended can be in.</summary>
    public PayoutWithdrawalState? State { get; init; }
    public string? Asset { get; init; }

    /// <summary>Something narrows the list.</summary>
    public bool Active => State is not null || Asset is not null;
}

/// <summary>The page of one payout withdrawal: the detail of a run's page, and the decisions that are open.</summary>
public sealed class PayoutWithdrawalViewModel
{
    public required string StoreId { get; init; }
    public required string Id { get; init; }
    public required string PayoutId { get; init; }
    public PayoutWithdrawalState State { get; init; }
    public required string Sentence { get; init; }
    public string? Difference { get; init; }
    public bool Noted { get; init; }
    public required string AccountLabel { get; init; }
    public required string ExchangeName { get; init; }
    public required string Asset { get; init; }
    public required string Network { get; init; }
    public required string Address { get; init; }
    public string? Memo { get; init; }
    public decimal PayoutAmount { get; init; }
    public decimal RequestAmount { get; init; }
    public decimal ConfirmedFee { get; init; }
    public bool FeeOnTop { get; init; }
    /// <summary>What the person confirmed would leave the account: the amount and the fee.</summary>
    public decimal Total { get; init; }
    public decimal PoolAmount { get; init; }
    /// <summary>What left the account, once the withdrawal completed.</summary>
    public decimal? Left { get; init; }
    public required string ClientId { get; init; }
    public string? ExternalId { get; init; }
    public string? RawStatus { get; init; }
    public string? TxId { get; init; }
    /// <summary>Where the transaction can be looked at on its network; null when there is no such place.</summary>
    public string? TxLink { get; init; }
    public decimal? Fee { get; init; }
    /// <summary>The amount the exchange lists for the completed withdrawal, when it lists one.</summary>
    public decimal? ReportedAmount { get; init; }
    public decimal? BalanceBefore { get; init; }
    public string? Error { get; init; }
    /// <summary>What BTCPay's payout was when the plugin last compared the two.</summary>
    public required string PayoutStateText { get; init; }
    public required string StartedBy { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? RequestedAt { get; init; }
    /// <summary>The time of the request as the sentences write it, for the forms that ask a person to look for it.</summary>
    public string? RequestedAtText { get; init; }
    public DateTimeOffset? AnsweredAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public int LookupCount { get; init; }
    public DateTimeOffset? LastLookupAt { get; init; }
    /// <summary>The <c>UpdatedAt</c> the page showed, in UTC ticks; a decision passes it back.</summary>
    public long Seen { get; init; }
    public bool Refreshes { get; init; }

    public bool CanTakeBack { get; init; }
    public bool CanSayHappened { get; init; }
    public bool CanSayNotHappened { get; init; }
    public bool CanSayFailedAtExchange { get; init; }
    public bool CanSayLeft { get; init; }
    public decimal LeftMost { get; init; }
    public bool CanNote { get; init; }
    /// <summary>What two lookups that did not find the withdrawal showed, when that is written on it.</summary>
    public string? Evidence { get; init; }

    public bool HasDecision => CanTakeBack || CanSayHappened || CanSayNotHappened || CanSayFailedAtExchange || CanSayLeft;

    /// <summary>The other withdrawals of the same payout.</summary>
    public List<PayoutWithdrawalRowViewModel> Others { get; init; } = [];
    public List<DecisionRowViewModel> Decisions { get; init; } = [];
    public PayoutFollowUpViewModel? FollowUp { get; set; }
}

/// <summary>What a decision about a withdrawal asked for before it can be taken.</summary>
public sealed class PayoutFollowUpViewModel
{
    public long Seen { get; init; }
    /// <summary>The exchange cannot look the withdrawal up by its id: the form takes the person's word.</summary>
    public bool NeedsWord { get; init; }
    public string? ExternalId { get; init; }
    /// <summary>
    /// The exchange lists the id for a withdrawal that differs from this one: the form takes "it happened"
    /// only with its box ticked.
    /// </summary>
    public bool NeedsDifferenceBox { get; init; }
    /// <summary>The note the first form carried, kept for the second.</summary>
    public string? Note { get; init; }
    /// <summary>
    /// The balance does not show that nothing left the account: the form takes the decision only with its
    /// box ticked.
    /// </summary>
    public bool NeedsBalanceBox { get; init; }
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
