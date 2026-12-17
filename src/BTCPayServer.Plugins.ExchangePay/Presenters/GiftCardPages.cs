using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Presenters;

/// <summary>
/// Reads what the pages for gift cards show: the list of the cards payers entered at the checkouts of a
/// store, with the ones that wait for a person named first, and the page of one entry. It writes nothing;
/// a person's decision about an entry is taken by <see cref="GiftCardPayments"/>.
/// </summary>
public sealed class GiftCardPages(IDbContextFactory<ExchangePayDbContext> dbFactory, IStoreGateway stores)
{
    /// <summary>How many entries that wait for a person the list names before it counts the rest.</summary>
    public const int WaitingLength = 50;
    /// <summary>The part of the page that holds the list, which every address of the list points at.</summary>
    public const string EntriesFragment = "Entries";

    public const string SendingStateText = "On its way to the exchange";
    public const string UnknownStateText = "Being looked up";
    public const string UndecidedStateText = "Waits for your decision";
    public const string RedeemedStateText = "Redeemed";
    public const string RedeemedUnwrittenStateText = "Redeemed, nothing written";
    public const string RefusedStateText = "Turned down";
    public const string RefusedAtCheckStateText = "Turned down when the card was read";
    public const string NotRedeemedStateText = "Not redeemed";

    public const string SendingSentence = "The code is on its way to the exchange. What the exchange answers is written here.";
    public const string UnknownSentence = "The exchange's answer did not arrive. Whether it redeemed the code is being looked up, and nobody has to do anything.";
    public const string UndecidedSentence =
        "Whether the exchange redeemed this code, or what the card held, could not be found out here. Look at the account at the exchange and say below what happened.";
    public const string RedeemedSentence = "The exchange redeemed the code. What the card held is among the deposits.";
    public const string RedeemedUnwrittenSentence =
        "The entry is closed as redeemed. Nothing was written on the invoice and nothing was put among the deposits.";
    public const string RefusedSentence = "The exchange turned the code down. Nothing was redeemed.";
    public const string RefusedAtCheckSentence = "The exchange turned the card down when it was read by its number. The code was never sent.";
    public const string NotRedeemedSentence = "Nothing was redeemed. The code can be entered again.";

    /// <summary>The states the list can be narrowed to, the one that needs a person first.</summary>
    public static readonly IReadOnlyList<GiftCardRedemptionState> States =
    [
        GiftCardRedemptionState.Undecided, GiftCardRedemptionState.Sending, GiftCardRedemptionState.Unknown,
        GiftCardRedemptionState.Redeemed, GiftCardRedemptionState.Refused, GiftCardRedemptionState.NotRedeemed
    ];

    /// <summary>The word for a state as the filter names it: every entry of the state, however it got there.</summary>
    public static string StateText(GiftCardRedemptionState state) => StateText(state, atCheck: false, written: true);

    /// <summary>The word for what became of an entry.</summary>
    public static string StateText(GiftCardRedemptionState state, bool atCheck, bool written) => state switch
    {
        GiftCardRedemptionState.Sending => SendingStateText,
        GiftCardRedemptionState.Unknown => UnknownStateText,
        GiftCardRedemptionState.Undecided => UndecidedStateText,
        GiftCardRedemptionState.Redeemed => written ? RedeemedStateText : RedeemedUnwrittenStateText,
        GiftCardRedemptionState.Refused => atCheck ? RefusedAtCheckStateText : RefusedStateText,
        _ => NotRedeemedStateText
    };

    private static string Sentence(GiftCardRedemptionState state, bool atCheck, bool written) => state switch
    {
        GiftCardRedemptionState.Sending => SendingSentence,
        GiftCardRedemptionState.Unknown => UnknownSentence,
        GiftCardRedemptionState.Undecided => UndecidedSentence,
        GiftCardRedemptionState.Redeemed => written ? RedeemedSentence : RedeemedUnwrittenSentence,
        GiftCardRedemptionState.Refused => atCheck ? RefusedAtCheckSentence : RefusedSentence,
        _ => NotRedeemedSentence
    };

    /// <summary>What an exchange calls its gift cards; the plain words where it has none any more.</summary>
    private static string ProductName(string accountKey) =>
        ExchangeRegistry.Find(AccountService.ExchangeOfKey(accountKey))?.GiftCards?.ProductName ?? "gift card";

    private sealed record AccountName(string Id, string Label, string Exchange, string AccountKey);

    private static async Task<Dictionary<string, AccountName>> AccountsAsync(ExchangePayDbContext db, string storeId, CancellationToken cancellationToken) =>
        (await db.Accounts.AsNoTracking().Where(a => a.StoreId == storeId).OrderBy(a => a.Priority).ThenBy(a => a.Id)
            .Select(a => new { a.Id, a.Label, a.Exchange, a.AccountKey }).ToListAsync(cancellationToken))
        .ToDictionary(a => a.Id, a => new AccountName(a.Id, a.Label, a.Exchange, a.AccountKey), StringComparer.Ordinal);

    private static GiftCardRowViewModel Row(GiftCardRedemptionData row, IReadOnlyDictionary<string, AccountName> accounts) => new()
    {
        Id = row.Id,
        InvoiceId = row.InvoiceId,
        AccountLabel = accounts.TryGetValue(row.AccountId, out var account) ? account.Label : PayoutPages.GoneAccountText,
        ProductName = ProductName(row.AccountKey),
        CodeHint = row.CodeHint,
        State = row.State,
        StateText = StateText(row.State, row.AtCheck, row.DepositRowId is not null),
        Asset = row.Asset,
        Amount = row.Amount,
        CreatedAt = row.CreatedAt
    };

    /// <summary>How many gift cards of a store wait for a person's decision.</summary>
    public static Task<int> CountWaitingAsync(ExchangePayDbContext db, string storeId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.GiftCardRedemptions.AsNoTracking().CountAsync(g => g.StoreId == storeId && g.State == GiftCardRedemptionState.Undecided, cancellationToken);
    }

    /// <summary>
    /// The gift cards entered at the checkouts of a store: the ones that wait for a person, the oldest
    /// first, and the page of all of them that the address asked for, the newest first. Payers enter cards
    /// for years, so nothing here reads every row: each list is cut to what a page shows.
    /// </summary>
    public async Task<GiftCardPageViewModel> ReadListAsync(string storeId, GiftCardListQuery? query = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        var asked = query ?? new GiftCardListQuery();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var all = db.GiftCardRedemptions.AsNoTracking().Where(g => g.StoreId == storeId);
        // A store where no payer ever entered a gift card is asked nothing more.
        if (!await all.AnyAsync(cancellationToken))
            return new GiftCardPageViewModel { StoreId = storeId };

        var accounts = await AccountsAsync(db, storeId, cancellationToken);
        var undecided = all.Where(g => g.State == GiftCardRedemptionState.Undecided);
        var waitingCount = await undecided.CountAsync(cancellationToken);
        var waiting = waitingCount == 0
            ? []
            : await undecided.OrderBy(g => g.CreatedAt).ThenBy(g => g.Id).Take(WaitingLength).ToListAsync(cancellationToken);

        // The filters come from an address: what names no state, no account of the store that can redeem
        // gift cards and no id an invoice could have narrows nothing.
        var choices = accounts.Values.Where(a => ExchangeRegistry.Find(a.Exchange)?.GiftCards is not null).ToList();
        var filter = new GiftCardFilterViewModel
        {
            Accounts = choices.Select(a => new GiftCardAccountChoice(a.Id, a.Label)).ToList(),
            State = Enum.TryParse<GiftCardRedemptionState>(asked.State, ignoreCase: false, out var named) && Enum.IsDefined(named) &&
                    string.Equals(named.ToString(), asked.State, StringComparison.Ordinal)
                ? named
                : null,
            Account = asked.Account?.Trim() is { Length: > 0 } accountId && choices.Any(a => a.Id == accountId) ? accountId : null,
            // No invoice has an id that long, or one with a character the database would refuse to compare.
            Invoice = asked.Invoice?.Trim() is { Length: > 0 and <= 128 } invoice && !invoice.Any(c => char.IsControl(c) || char.IsSurrogate(c))
                ? invoice
                : null
        };
        var narrowed = all;
        if (filter.State is { } state)
            narrowed = narrowed.Where(g => g.State == state);
        if (filter.Account is { } only)
        {
            // By the exchange account, not by the row that stands for it: an account that was taken off
            // the store and connected again keeps the cards that were entered for it.
            var key = accounts[only].AccountKey;
            narrowed = narrowed.Where(g => g.AccountKey == key);
        }
        if (filter.Invoice is { } invoiceId)
            narrowed = narrowed.Where(g => g.InvoiceId == invoiceId);

        var size = ListPagerViewModel.SizeOf(asked.Count);
        var skip = ListPagerViewModel.StartOf(asked.Skip);
        var newestFirst = narrowed.OrderByDescending(g => g.CreatedAt).ThenByDescending(g => g.Id);
        // One row more than the page holds says whether there is a next page, without a count.
        var rows = await newestFirst.Skip(skip).Take(size + 1).ToListAsync(cancellationToken);
        var hasNext = rows.Count > size;
        if (hasNext)
            rows.RemoveAt(size);
        var total = skip + rows.Count;
        // Only a list that goes on, or a page beyond its end, has to be counted, and never further than it pages.
        if (hasNext || (skip > 0 && rows.Count == 0))
            total = await newestFirst.Select(g => g.Id).Take(ListPagerViewModel.Reach + 1).CountAsync(cancellationToken);

        var carried = new Dictionary<string, string>(StringComparer.Ordinal);
        if (filter.State is { } carriedState)
            carried["state"] = carriedState.ToString();
        if (filter.Account is not null)
            carried["account"] = filter.Account;
        if (filter.Invoice is not null)
            carried["invoice"] = filter.Invoice;

        return new GiftCardPageViewModel
        {
            StoreId = storeId,
            Any = true,
            Waiting = waiting.Select(g => Row(g, accounts)).ToList(),
            WaitingMore = waitingCount - waiting.Count,
            Entries = rows.Select(g => Row(g, accounts)).ToList(),
            Filter = filter,
            Pager = new ListPagerViewModel
            {
                Controller = "UIExchangePayGiftCards",
                Action = "GiftCards",
                StoreId = storeId,
                Fragment = EntriesFragment,
                Skip = skip,
                Count = size,
                Shown = rows.Count,
                Total = Math.Min(total, ListPagerViewModel.Reach),
                TotalIsMore = total > ListPagerViewModel.Reach,
                HasNext = hasNext,
                Query = carried
            }
        };
    }

    /// <summary>The page of one gift card entered at a checkout of the store; null when the store has no such entry.</summary>
    public async Task<GiftCardEntryViewModel?> ReadEntryAsync(string storeId, string entryId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        if (string.IsNullOrWhiteSpace(entryId))
            return null;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.GiftCardRedemptions.AsNoTracking().FirstOrDefaultAsync(g => g.Id == entryId && g.StoreId == storeId, cancellationToken);
        if (row is null)
            return null;
        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == row.AccountId && a.StoreId == storeId, cancellationToken);
        var decisions = await db.Decisions.AsNoTracking().Where(d => d.GiftCardId == row.Id && d.StoreId == storeId)
            .OrderBy(d => d.At).ThenBy(d => d.Id).ToListAsync(cancellationToken);
        // Who decided is asked only where somebody did.
        var users = decisions.Count == 0 ? null : await stores.UserNamesAsync(storeId, cancellationToken);
        var written = row.DepositRowId is not null;

        return new GiftCardEntryViewModel
        {
            StoreId = storeId,
            Id = row.Id,
            InvoiceId = row.InvoiceId,
            AccountId = account?.Id,
            AccountLabel = account?.Label ?? PayoutPages.GoneAccountText,
            ExchangeName = PayoutPlanner.ExchangeName(AccountService.ExchangeOfKey(row.AccountKey)),
            ProductName = ProductName(row.AccountKey),
            CodeHint = row.CodeHint,
            Number = row.Number,
            State = row.State,
            StateText = StateText(row.State, row.AtCheck, written),
            Sentence = Sentence(row.State, row.AtCheck, written),
            Detail = row.Detail,
            Asset = row.Asset,
            Amount = row.Amount,
            Reference = row.Reference,
            DepositRowId = row.DepositRowId,
            CreatedAt = row.CreatedAt,
            SentAt = row.SentAt,
            RedeemedAt = row.RedeemedAt,
            NextLookupAt = row.State == GiftCardRedemptionState.Unknown ? row.NextLookupAt : null,
            Lookups = row.Lookups,
            Seen = row.UpdatedAt.UtcTicks,
            Waits = row.State == GiftCardRedemptionState.Undecided,
            KnowsMoney = GiftCardPayments.KnowsMoney(row, account),
            Refreshes = row.State is GiftCardRedemptionState.Sending or GiftCardRedemptionState.Unknown,
            Decisions = decisions.Select(d => new DecisionRowViewModel
            {
                At = d.At,
                Who = users is not null && users.TryGetValue(d.UserId, out var name) ? name : SettlementOverview.UnknownUserText,
                Action = SettlementOverview.ActionText(d.Action),
                Note = d.Note
            }).ToList()
        };
    }
}
