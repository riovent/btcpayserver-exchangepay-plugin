using BTCPayServer.Plugins.ExchangePay.Data;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>
/// What the address of the page "Gift cards" asks for. It comes from an address, so none of it is believed:
/// a state that is none, an account the store does not have and an invoice id nobody could have narrow
/// nothing.
/// </summary>
public sealed record GiftCardListQuery(string? State = null, string? Account = null, string? Invoice = null, int Skip = 0, int Count = 0);

/// <summary>One gift card a payer entered, as a row of a list.</summary>
public sealed class GiftCardRowViewModel
{
    public required string Id { get; init; }
    public required string InvoiceId { get; init; }
    public required string AccountLabel { get; init; }
    /// <summary>What the exchange calls its gift cards.</summary>
    public required string ProductName { get; init; }
    /// <summary>The last characters of the code, by which a person tells one card from another.</summary>
    public required string CodeHint { get; init; }
    public GiftCardRedemptionState State { get; init; }
    /// <summary>The word for what became of the entry.</summary>
    public required string StateText { get; init; }
    /// <summary>What the card holds, as far as it is known.</summary>
    public string? Asset { get; init; }
    public decimal? Amount { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>An exchange account the list can be narrowed to.</summary>
public sealed record GiftCardAccountChoice(string Id, string Label);

/// <summary>What the list of gift cards is narrowed to.</summary>
public sealed class GiftCardFilterViewModel
{
    /// <summary>The store's accounts at exchanges that redeem gift cards, for the reader to choose from.</summary>
    public IReadOnlyList<GiftCardAccountChoice> Accounts { get; init; } = [];
    public GiftCardRedemptionState? State { get; init; }
    /// <summary>The id of the account the entries were made for.</summary>
    public string? Account { get; init; }
    /// <summary>The id of the one invoice whose entries are shown.</summary>
    public string? Invoice { get; init; }

    /// <summary>Something narrows the list.</summary>
    public bool Active => State is not null || Account is not null || Invoice is not null;
}

/// <summary>The page "Gift cards": the entries that wait for a person, and every entry a page at a time.</summary>
public sealed class GiftCardPageViewModel
{
    public required string StoreId { get; init; }
    /// <summary>A gift card was entered at a checkout of this store at some time.</summary>
    public bool Any { get; init; }
    /// <summary>The entries nobody but a person can settle, the oldest first.</summary>
    public IReadOnlyList<GiftCardRowViewModel> Waiting { get; init; } = [];
    /// <summary>How many more wait than <see cref="Waiting"/> names.</summary>
    public int WaitingMore { get; init; }
    /// <summary>The page of the list the address asked for, the newest first.</summary>
    public IReadOnlyList<GiftCardRowViewModel> Entries { get; init; } = [];
    public GiftCardFilterViewModel Filter { get; init; } = new();
    public ListPagerViewModel? Pager { get; init; }
}

/// <summary>The page of one gift card a payer entered, with the decisions a person can take about it.</summary>
public sealed class GiftCardEntryViewModel
{
    public required string StoreId { get; init; }
    public required string Id { get; init; }
    public required string InvoiceId { get; init; }
    /// <summary>The account the code was sent for; null when the store no longer has it.</summary>
    public string? AccountId { get; init; }
    public required string AccountLabel { get; init; }
    public required string ExchangeName { get; init; }
    public required string ProductName { get; init; }
    public required string CodeHint { get; init; }
    /// <summary>The number of the card, where the exchange reads a card by one.</summary>
    public string? Number { get; init; }
    public GiftCardRedemptionState State { get; init; }
    public required string StateText { get; init; }
    /// <summary>What became of the entry, as a sentence.</summary>
    public required string Sentence { get; init; }
    /// <summary>What the exchange, a lookup or a person said about it.</summary>
    public string? Detail { get; init; }
    public string? Asset { get; init; }
    public decimal? Amount { get; init; }
    /// <summary>The exchange's own name for the redemption.</summary>
    public string? Reference { get; init; }
    /// <summary>The row among the deposits that stands for the card's money.</summary>
    public string? DepositRowId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? SentAt { get; init; }
    public DateTimeOffset? RedeemedAt { get; init; }
    /// <summary>When the outcome is looked up next, while it is being looked up.</summary>
    public DateTimeOffset? NextLookupAt { get; init; }
    public int Lookups { get; init; }
    /// <summary>The entry as the page shows it; a decision carries it back, so that an entry that changed meanwhile is not decided unseen.</summary>
    public long Seen { get; init; }
    /// <summary>The entry waits for a person's decision.</summary>
    public bool Waits { get; init; }
    /// <summary>The entry knows what the card holds and where it went, so "redeemed" can write the money.</summary>
    public bool KnowsMoney { get; init; }
    /// <summary>The entry moves on without a person, so the page loads itself again.</summary>
    public bool Refreshes { get; init; }
    public IReadOnlyList<DecisionRowViewModel> Decisions { get; init; } = [];
}
