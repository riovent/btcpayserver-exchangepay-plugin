using System.Globalization;
using System.Linq.Expressions;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Presenters;

/// <summary>
/// Reads what the pages for payouts show: the page "Send from an
/// exchange account", the list of a store's payout withdrawals and the page of one. It writes nothing. The
/// Send page asks <see cref="PayoutPlanner"/> for every figure, so what a person confirms is what
/// <see cref="PayoutWithdrawals.StartAsync"/> compares against a moment later.
/// </summary>
public sealed class PayoutPages(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    IPayoutGateway gateway,
    PayoutPlanner planner,
    IStoreGateway stores,
    StoreNames names)
{
    /// <summary>How many payouts one page sends. Every one of them is planned for every paying account.</summary>
    public const int MaxPayouts = 20;
    /// <summary>How many paying accounts the Send page asks at the same time.</summary>
    public const int AccountsAtOnce = 8;
    /// <summary>How many withdrawals that wait for a person the list names before it counts the rest.</summary>
    public const int NeedsYouLength = 50;
    /// <summary>How many withdrawals that have not ended the list shows above the ended ones before it counts the rest.</summary>
    public const int OpenLength = 100;
    /// <summary>How many rows of each kind the page "Settlement" shows of this list.</summary>
    public const int ShortLength = 10;
    /// <summary>How many assets the list's filter offers.</summary>
    public const int MaxAssets = 100;
    /// <summary>What the address says when the withdrawals that have not ended are the list to page through.</summary>
    public const string OpenList = "open";
    /// <summary>What the address says when the withdrawals that wait for a person are the list to page through.</summary>
    public const string NeedsList = "needs";
    /// <summary>The name the address gives the list that is paged through.</summary>
    public const string ShowName = "show";
    /// <summary>The part of the page the withdrawals that wait for a person are in.</summary>
    public const string NeedsFragment = "NeedsYou";
    /// <summary>The part of the page the ended withdrawals are in.</summary>
    public const string EndedFragment = "Ended";
    /// <summary>The part of the page the withdrawals that have not ended are in.</summary>
    public const string OpenFragment = "Open";

    public const string NoAccountPaysText = "No exchange account of this store may pay payouts.";
    public const string NoAccountCanPayText = "No exchange account can pay this payout now.";
    /// <summary>{0} the account, {1} the time of the request, {2} the user.</summary>
    public const string EarlierNotSentText =
        "A withdrawal for this payout was requested from {0} on {1} and settled as not sent by {2}. " +
        "Sending again pays the recipient twice if that withdrawal happened after all.";
    public const string ChangedText = "The figures changed after the page was opened. Nothing was written for this payout. Look at the new figures.";
    public const string ChooseAccountText = "Choose the exchange account that pays this payout.";
    /// <summary>For a payout whose destination names a memo on a network where no account that can pay it knows one.</summary>
    public const string MemoNotExpectedText =
        "No memo is known on {0}. The memo goes to the exchange with the address as it was given, and the exchange may refuse the withdrawal or leave the memo out. Compare the address and the memo with what the recipient gave you before you send.";
    public const string NothingSentText = "Nothing was sent.";
    public const string GoneAccountText = "an account no longer on this store";

    // ---- Sentences ------------------------------------------------------------------------------------

    /// <summary>The sentence of a payout withdrawal, from its state.</summary>
    public static string Sentence(PayoutWithdrawalData row, string exchangeName, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(row);
        var amount = $"{Digits.Plain(row.PayoutAmount)} {row.Asset}";
        var at = row.RequestedAt is { } requested ? SettlementOverview.When(requested) : "an unknown time";
        var needs = PayoutWithdrawals.NeedsDecision(row, now);
        return row.State switch
        {
            PayoutWithdrawalState.Created or PayoutWithdrawalState.Queued =>
                row.Error == PayoutWithdrawals.WaitsForHoldText ? PayoutWithdrawals.WaitsForHoldText : SettlementOverview.WaitsToStartText,
            PayoutWithdrawalState.Sending => $"Sending {amount}.",
            PayoutWithdrawalState.Unknown when needs is null => SettlementOverview.WaitingForExchangeText,
            PayoutWithdrawalState.Unknown =>
                $"{exchangeName} did not answer a withdrawal of {amount} at {at}, and it cannot be found there. " +
                "Nothing else is sent on this account until you say whether it happened.",
            PayoutWithdrawalState.Accepted when needs is null => $"Sending {amount}.",
            PayoutWithdrawalState.Accepted when needs == MoneyRequests.WithdrawalNotListedText =>
                $"{exchangeName} accepted a withdrawal of {amount} at {at} and no longer lists it.",
            PayoutWithdrawalState.Accepted when row.RawStatus is { Length: > 0 } raw =>
                $"{exchangeName} lists this withdrawal as \"{raw}\", which cannot be read as sent or as failed. Look at it there and say what happened.",
            PayoutWithdrawalState.Accepted => "Still pending at the exchange.",
            PayoutWithdrawalState.Completed when PayoutWithdrawals.PartSent(row) => row.Error!,
            PayoutWithdrawalState.Completed => $"Sent {amount}.",
            PayoutWithdrawalState.Duplicate => row.Error ?? PayoutLateResults.DuplicatePendingText,
            _ => row.Error is { Length: > 0 } error ? error : NothingSentText
        };
    }

    /// <summary>What BTCPay's payout was when the plugin last compared it with the withdrawal.</summary>
    public static string PayoutStateText(PayoutWithdrawalData row) => row.SyncedState switch
    {
        PayoutWithdrawals.InProgressMark => "In progress",
        PayoutWithdrawals.AwaitingPaymentMark => "Awaiting payment again",
        PayoutWithdrawals.CompletedMark => "Completed",
        PayoutWithdrawals.CancelledMark => "Cancelled",
        PayoutWithdrawals.MissingMark => "No longer in BTCPay",
        PayoutWithdrawals.NotOursMark => "Not in progress for this withdrawal",
        _ => "Not marked yet"
    };

    /// <summary>The word for a withdrawal's state, as the lists and its page show it.</summary>
    public static string StateText(PayoutWithdrawalState state) => state switch
    {
        PayoutWithdrawalState.Created or PayoutWithdrawalState.Queued => "Waits to be sent",
        PayoutWithdrawalState.Sending => "Being sent",
        PayoutWithdrawalState.Accepted => "Accepted by the exchange",
        PayoutWithdrawalState.Unknown => "No answer",
        PayoutWithdrawalState.Completed => "Sent",
        PayoutWithdrawalState.Failed => "Failed",
        PayoutWithdrawalState.Refused => "Refused by the exchange",
        PayoutWithdrawalState.NotSent => "Not sent",
        PayoutWithdrawalState.TakenBack => "Taken back",
        _ => "Sent a second time"
    };

    /// <summary>True while the row moves on without a person, so that a page showing it loads itself again.</summary>
    public static bool OnItsWay(PayoutWithdrawalData row, DateTimeOffset now) =>
        row.State is PayoutWithdrawalState.Created or PayoutWithdrawalState.Queued or PayoutWithdrawalState.Sending or
            PayoutWithdrawalState.Accepted or PayoutWithdrawalState.Unknown &&
        PayoutWithdrawals.NeedsDecision(row, now) is null;

    private static bool Open(PayoutWithdrawalData row) =>
        row.State is PayoutWithdrawalState.Created or PayoutWithdrawalState.Queued or PayoutWithdrawalState.Sending or
            PayoutWithdrawalState.Accepted or PayoutWithdrawalState.Unknown;

    private sealed record AccountName(string Id, string Label, string Exchange)
    {
        public string ExchangeName => PayoutPlanner.ExchangeName(Exchange);
    }

    private static PayoutWithdrawalRowViewModel Row(PayoutWithdrawalData row, IReadOnlyDictionary<string, AccountName> accounts, DateTimeOffset now)
    {
        accounts.TryGetValue(row.AccountId, out var account);
        var label = account?.Label ?? GoneAccountText;
        var sentence = Sentence(row, account?.ExchangeName ?? "The exchange", now);
        var difference = PayoutWithdrawals.Difference(row, label);
        return new PayoutWithdrawalRowViewModel
        {
            Id = row.Id,
            PayoutId = row.PayoutId,
            State = row.State,
            AccountLabel = label,
            Asset = row.Asset,
            Amount = row.PayoutAmount,
            Sentence = sentence,
            Difference = difference == sentence ? null : difference,
            NeedsPerson = PayoutWithdrawals.NeedsPerson(row, now),
            CreatedAt = row.CreatedAt,
            FinishedAt = row.FinishedAt
        };
    }

    private static async Task<Dictionary<string, AccountName>> AccountsAsync(ExchangePayDbContext db, string storeId, CancellationToken cancellationToken) =>
        (await db.Accounts.AsNoTracking().Where(a => a.StoreId == storeId).Select(a => new { a.Id, a.Label, a.Exchange }).ToListAsync(cancellationToken))
        .ToDictionary(a => a.Id, a => new AccountName(a.Id, a.Label, a.Exchange), StringComparer.Ordinal);

    // ---- The list -------------------------------------------------------------------------------------

    /// <summary>
    /// The payout withdrawals of a store: what waits for a person, what is on its way, and the page of the
    /// ended ones that the address asked for. A store pays out for years, so nothing here reads every row:
    /// each list is cut to what a page shows, and what is left out is counted in the database.
    /// </summary>
    public async Task<PayoutWithdrawalsViewModel> ReadListAsync(string storeId, PayoutListQuery? query = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await ReadListAsync(db, storeId, query ?? new PayoutListQuery(), part: false, cancellationToken);
    }

    /// <summary>The first rows of the same lists, for the page "Settlement", on the connection it already holds.</summary>
    public static Task<PayoutWithdrawalsViewModel> ReadShortListAsync(ExchangePayDbContext db, string storeId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return ReadListAsync(db, storeId, new PayoutListQuery(), part: true, cancellationToken);
    }

    /// <summary>
    /// What <see cref="PayoutWithdrawals.NeedsDecision"/> says of a row, as a question the database answers:
    /// the rows that wait for a person's decision are counted and cut there, not read and looked through.
    /// PayoutWithdrawalTests holds the two against each other.
    /// </summary>
    private static Expression<Func<PayoutWithdrawalData, bool>> WaitsForDecision(DateTimeOffset now)
    {
        var unknownSince = now - MoneyRequests.UnknownNeedsPersonAfter;
        var notListedSince = now - SettlementDecisions.NotListedFor;
        var pendingSince = now - SettlementDecisions.WithdrawalPendingFor;
        // The two states are named first and alone, so that the index over a store's states finds the rows.
        return w => (w.State == PayoutWithdrawalState.Unknown || w.State == PayoutWithdrawalState.Accepted) && w.RequestedAt != null &&
                    ((w.State == PayoutWithdrawalState.Unknown && ((w.LookupUntil != null && w.LookupUntil < now) || w.RequestedAt <= unknownSince)) ||
                     (w.State == PayoutWithdrawalState.Accepted && ((w.AbsentSeenAt != null && w.AbsentSeenAt <= notListedSince) || w.RequestedAt <= pendingSince)));
    }

    private static Expression<Func<PayoutWithdrawalData, bool>> Not(Expression<Func<PayoutWithdrawalData, bool>> condition) =>
        Expression.Lambda<Func<PayoutWithdrawalData, bool>>(Expression.Not(condition.Body), condition.Parameters);

    /// <summary>
    /// The two kinds of withdrawal that wait for a person: the ones that wait for a decision, and the ones
    /// with a difference nobody noted. A row that is both is the first kind alone.
    /// </summary>
    private static (IQueryable<PayoutWithdrawalData> Deciding, IQueryable<PayoutWithdrawalData> Unnoted) Needing(
        IQueryable<PayoutWithdrawalData> all, DateTimeOffset now)
    {
        var waitsForDecision = WaitsForDecision(now);
        return (all.Where(waitsForDecision), all.Where(w => w.Unnoted).Where(Not(waitsForDecision)));
    }

    /// <summary>
    /// How many of a store's withdrawals wait for a person: what the list's part "needs you" comes to,
    /// counted the same way, on a connection the caller already holds.
    /// </summary>
    public static async Task<int> CountNeedsAsync(ExchangePayDbContext db, string storeId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var (deciding, unnoted) = Needing(db.PayoutWithdrawals.AsNoTracking().Where(w => w.StoreId == storeId), await db.NowAsync(cancellationToken));
        return await deciding.CountAsync(cancellationToken) + await unnoted.CountAsync(cancellationToken);
    }

    /// <summary>The end state an address names, by its name as the filter's own links write it; null for anything else.</summary>
    private static PayoutWithdrawalState? EndStateOf(string? text) =>
        text?.Trim() is { } name && EndStates.Where(state => state.ToString() == name).Select(state => (PayoutWithdrawalState?)state).FirstOrDefault() is { } found
            ? found
            : null;

    /// <summary>The state of a withdrawal that has not ended, by its name as the filter's own links write it; null for anything else.</summary>
    private static PayoutWithdrawalState? OpenStateOf(string? text) =>
        text?.Trim() is { } name && OpenStates.Where(state => state.ToString() == name).Select(state => (PayoutWithdrawalState?)state).FirstOrDefault() is { } found
            ? found
            : null;

    /// <summary>
    /// The states of a withdrawal that has not ended, as the filter offers them, in the order a withdrawal
    /// goes through them. A withdrawal that was written and one that waits in the queue read the same on
    /// every page ("Waits to be sent"), so the filter has one choice for both, under the name of the second.
    /// </summary>
    public static readonly IReadOnlyList<PayoutWithdrawalState> OpenStates =
    [
        PayoutWithdrawalState.Queued, PayoutWithdrawalState.Sending, PayoutWithdrawalState.Accepted, PayoutWithdrawalState.Unknown
    ];

    /// <summary>The states a withdrawal ends in, in the order the filter offers them.</summary>
    public static readonly IReadOnlyList<PayoutWithdrawalState> EndStates =
    [
        PayoutWithdrawalState.Completed, PayoutWithdrawalState.Failed, PayoutWithdrawalState.Refused,
        PayoutWithdrawalState.NotSent, PayoutWithdrawalState.TakenBack, PayoutWithdrawalState.Duplicate
    ];

    /// <summary>
    /// The assets the store ever paid out, each named once. Asked one asset at a time, each time for the
    /// first one after the asset found last: every answer is one look into an index. "Which assets" asked in
    /// one statement goes through every withdrawal the store ever had.
    /// </summary>
    private static async Task<List<string>> AssetsAsync(IQueryable<PayoutWithdrawalData> rows, CancellationToken cancellationToken)
    {
        var assets = new List<string>();
        var found = new HashSet<string>(StringComparer.Ordinal);
        while (assets.Count < MaxAssets)
        {
            var query = rows;
            if (assets.Count > 0)
            {
                var last = assets[^1];
                query = query.Where(w => string.Compare(w.Asset, last) > 0);
            }
            var next = await query.OrderBy(w => w.Asset).Select(w => w.Asset).FirstOrDefaultAsync(cancellationToken);
            // An asset named twice would mean the database orders texts in a way that cannot be walked: stop then.
            if (next is null || !found.Add(next))
                break;
            assets.Add(next);
        }
        return assets;
    }

    private static async Task<PayoutWithdrawalsViewModel> ReadListAsync(ExchangePayDbContext db, string storeId, PayoutListQuery asked, bool part,
        CancellationToken cancellationToken)
    {
        var all = db.PayoutWithdrawals.AsNoTracking().Where(w => w.StoreId == storeId);
        // A store that never sent a payout from an exchange account is asked nothing more.
        if (!await all.AnyAsync(cancellationToken))
            return new PayoutWithdrawalsViewModel { StoreId = storeId, Short = part };

        var now = await db.NowAsync(cancellationToken);
        var accounts = await AccountsAsync(db, storeId, cancellationToken);
        List<PayoutWithdrawalRowViewModel> Rows(IEnumerable<PayoutWithdrawalData> rows) => rows.Select(w => Row(w, accounts, now)).ToList();

        // What waits for a person: a decision first, then a difference nobody noted, the oldest first. A
        // row that is both is counted once, as a decision.
        var length = part ? ShortLength : NeedsYouLength;
        var (deciding, unnoted) = Needing(all, now);
        var decidingCount = await deciding.CountAsync(cancellationToken);
        var unnotedCount = await unnoted.CountAsync(cancellationToken);

        var open = all.Where(w => w.State == PayoutWithdrawalState.Created || w.State == PayoutWithdrawalState.Queued ||
                                  w.State == PayoutWithdrawalState.Sending || w.State == PayoutWithdrawalState.Accepted ||
                                  w.State == PayoutWithdrawalState.Unknown);
        var openCount = await open.CountAsync(cancellationToken);
        var oldestFirst = open.OrderBy(w => w.CreatedAt).ThenBy(w => w.Id);

        var size = part ? ShortLength : ListPagerViewModel.SizeOf(asked.Count);
        var skip = part ? 0 : ListPagerViewModel.StartOf(asked.Skip);
        var show = part ? null : asked.Show?.Trim();
        if (string.Equals(show, NeedsList, StringComparison.Ordinal))
        {
            // Every withdrawal that waits for a person, a page at a time, in the order the short list has:
            // the decisions first, then what nobody noted, each the oldest first. A page that starts among the
            // decisions is filled up from the others; a page beyond the decisions starts among the others.
            var needing = decidingCount + unnotedCount;
            var page = skip < decidingCount
                ? await deciding.OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).Skip(skip).Take(size).ToListAsync(cancellationToken)
                : [];
            if (page.Count < size && unnotedCount > 0)
                page.AddRange(await unnoted.OrderBy(w => w.CreatedAt).ThenBy(w => w.Id)
                    .Skip(Math.Max(0, skip - decidingCount)).Take(size - page.Count).ToListAsync(cancellationToken));
            return new PayoutWithdrawalsViewModel
            {
                StoreId = storeId,
                Any = true,
                NeedsYou = Rows(page),
                ShowsNeeds = true,
                Refreshes = openCount > decidingCount,
                Pager = new ListPagerViewModel
                {
                    Controller = "UIExchangePayPayouts",
                    Action = "Withdrawals",
                    StoreId = storeId,
                    Fragment = NeedsFragment,
                    Skip = skip,
                    Count = size,
                    Shown = page.Count,
                    Total = needing,
                    HasNext = skip + page.Count < needing,
                    Others = new Dictionary<string, string>(StringComparer.Ordinal) { [ShowName] = NeedsList }
                }
            };
        }

        var needs = decidingCount == 0
            ? []
            : await deciding.OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).Take(length).ToListAsync(cancellationToken);
        if (needs.Count < length && unnotedCount > 0)
            needs.AddRange(await unnoted.OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).Take(length - needs.Count).ToListAsync(cancellationToken));

        var assets = part ? [] : await AssetsAsync(all, cancellationToken);
        if (string.Equals(show, OpenList, StringComparison.Ordinal))
        {
            // The withdrawals that have not ended, a page at a time: what a backlog is looked through with.
            // A state that is none of theirs and an asset the store never paid out narrow nothing.
            var openFilter = new PayoutOpenFilterViewModel
            {
                Assets = assets,
                State = OpenStateOf(asked.State),
                Asset = asked.Asset?.Trim() is { Length: > 0 } openAsset && assets.Contains(openAsset, StringComparer.Ordinal) ? openAsset : null
            };
            var narrowed = open;
            if (openFilter.State is PayoutWithdrawalState.Queued)
                narrowed = narrowed.Where(w => w.State == PayoutWithdrawalState.Created || w.State == PayoutWithdrawalState.Queued);
            else if (openFilter.State is { } openState)
                narrowed = narrowed.Where(w => w.State == openState);
            if (openFilter.Asset is { } onlyOpenAsset)
                narrowed = narrowed.Where(w => w.Asset == onlyOpenAsset);
            var narrowedCount = openFilter.Active ? await narrowed.CountAsync(cancellationToken) : openCount;
            var page = await narrowed.OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).Skip(skip).Take(size).ToListAsync(cancellationToken);
            var openCarried = new Dictionary<string, string>(StringComparer.Ordinal);
            if (openFilter.State is { } carriedOpenState)
                openCarried["state"] = carriedOpenState.ToString();
            if (openFilter.Asset is not null)
                openCarried["asset"] = openFilter.Asset;
            return new PayoutWithdrawalsViewModel
            {
                StoreId = storeId,
                Any = true,
                NeedsYou = Rows(needs),
                NeedsYouMore = decidingCount + unnotedCount - needs.Count,
                Open = Rows(page),
                ShowsOpen = true,
                OpenFilter = openFilter,
                Refreshes = openCount > decidingCount,
                Pager = new ListPagerViewModel
                {
                    Controller = "UIExchangePayPayouts",
                    Action = "Withdrawals",
                    StoreId = storeId,
                    Fragment = OpenFragment,
                    Skip = skip,
                    Count = size,
                    Shown = page.Count,
                    Total = narrowedCount,
                    HasNext = skip + page.Count < narrowedCount,
                    Query = openCarried,
                    Others = new Dictionary<string, string>(StringComparer.Ordinal) { [ShowName] = OpenList }
                }
            };
        }

        var first = openCount == 0 ? [] : await oldestFirst.Take(part ? ShortLength : OpenLength).ToListAsync(cancellationToken);

        // The ended ones, the newest first. The filters come from an address: what names no state, no asset
        // the store paid out and no day narrows nothing.
        var days = DayRangeViewModel.Read(asked.From, asked.To, asked.TimeZone);
        var filter = new PayoutFilterViewModel
        {
            Assets = assets,
            State = EndStateOf(asked.State),
            Asset = asked.Asset?.Trim() is { Length: > 0 } asset && assets.Contains(asset, StringComparer.Ordinal) ? asset : null,
            // No payout has an id that long, or one with a character the database would refuse to compare.
            Payout = asked.Payout?.Trim() is { Length: > 0 and <= 128 } payout && !payout.Any(c => char.IsControl(c) || char.IsSurrogate(c))
                ? payout
                : null,
            Days = days
        };
        // The withdrawals of one payout are looked for by its id as it is, in whatever state they are: a
        // payout somebody asks about may be on its way. Every other list is of ended withdrawals only.
        var ended = filter.Payout is { } payoutId
            ? all.Where(w => w.PayoutId == payoutId)
            : all.Where(w => w.State != PayoutWithdrawalState.Created && w.State != PayoutWithdrawalState.Queued &&
                             w.State != PayoutWithdrawalState.Sending && w.State != PayoutWithdrawalState.Accepted &&
                             w.State != PayoutWithdrawalState.Unknown);
        if (filter.State is { } state)
            ended = ended.Where(w => w.State == state);
        if (filter.Asset is { } onlyAsset)
            ended = ended.Where(w => w.Asset == onlyAsset);
        if (days.Since is { } since)
            ended = ended.Where(w => w.FinishedAt >= since);
        if (days.Before is { } before)
            ended = ended.Where(w => w.FinishedAt < before);
        var newestFirst = ended.OrderByDescending(w => w.FinishedAt).ThenByDescending(w => w.Id);
        // One row more than the page holds says whether there is a next page, without a count.
        var rows = await newestFirst.Skip(skip).Take(size + 1).ToListAsync(cancellationToken);
        var hasNext = rows.Count > size;
        if (hasNext)
            rows.RemoveAt(size);
        var total = skip + rows.Count;
        // Only a list that goes on, or a page beyond its end, has to be counted, and never further than it pages.
        if (!part && (hasNext || (skip > 0 && rows.Count == 0)))
            total = await newestFirst.Select(w => w.Id).Take(ListPagerViewModel.Reach + 1).CountAsync(cancellationToken);

        var carried = new Dictionary<string, string>(StringComparer.Ordinal);
        if (filter.State is { } carriedState)
            carried["state"] = carriedState.ToString();
        if (filter.Asset is not null)
            carried["asset"] = filter.Asset;
        if (filter.Payout is not null)
            carried["payout"] = filter.Payout;
        if (days.Since is not null)
            carried["from"] = days.From;
        if (days.Before is not null)
            carried["to"] = days.To;
        if (days.Narrows && days.TimeZoneGiven)
            carried["tz"] = days.TimeZone;

        return new PayoutWithdrawalsViewModel
        {
            StoreId = storeId,
            Any = true,
            Short = part,
            NeedsYou = Rows(needs),
            NeedsYouMore = decidingCount + unnotedCount - needs.Count,
            Open = Rows(first),
            OpenMore = openCount - first.Count,
            Ended = Rows(rows),
            Refreshes = openCount > decidingCount,
            Filter = filter,
            Pager = new ListPagerViewModel
            {
                Controller = "UIExchangePayPayouts",
                Action = "Withdrawals",
                StoreId = storeId,
                Fragment = EndedFragment,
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

    // ---- One withdrawal -------------------------------------------------------------------------------

    /// <summary>The page of one payout withdrawal of the store; null when the store has no such withdrawal.</summary>
    public async Task<PayoutWithdrawalViewModel?> ReadWithdrawalAsync(string storeId, string rowId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        if (string.IsNullOrWhiteSpace(rowId))
            return null;
        var users = await stores.UserNamesAsync(storeId, cancellationToken);
        string UserName(string? id) => id is not null && users.TryGetValue(id, out var name) ? name : SettlementOverview.UnknownUserText;

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.PayoutWithdrawals.AsNoTracking().FirstOrDefaultAsync(w => w.Id == rowId && w.StoreId == storeId, cancellationToken);
        if (row is null)
            return null;
        var now = await db.NowAsync(cancellationToken);
        var accounts = await AccountsAsync(db, storeId, cancellationToken);
        accounts.TryGetValue(row.AccountId, out var account);
        var label = account?.Label ?? GoneAccountText;
        var exchange = account?.ExchangeName ?? "The exchange";
        var decisions = await db.Decisions.AsNoTracking().Where(d => d.PayoutWithdrawalId == row.Id && d.StoreId == storeId)
            .OrderBy(d => d.At).ThenBy(d => d.Id).ToListAsync(cancellationToken);
        var others = await db.PayoutWithdrawals.AsNoTracking().Where(w => w.PayoutId == row.PayoutId && w.StoreId == storeId && w.Id != row.Id)
            .OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).ToListAsync(cancellationToken);

        var sentence = Sentence(row, exchange, now);
        var difference = PayoutWithdrawals.Difference(row, label);
        // Without the store's names the page says the ones that come with the plugin: a withdrawal that
        // waits for a person has to be readable whatever else cannot be read.
        var book = await names.GetOrBuiltInAsync(storeId, cancellationToken);
        return new PayoutWithdrawalViewModel
        {
            StoreId = storeId,
            Id = row.Id,
            PayoutId = row.PayoutId,
            State = row.State,
            Sentence = sentence,
            Difference = difference == sentence ? null : difference,
            Noted = row.NotedAt is not null,
            AccountLabel = label,
            ExchangeName = exchange,
            Asset = row.Asset,
            Network = book.Network(row.NetworkId),
            Address = row.Address,
            Memo = row.Memo,
            PayoutAmount = row.PayoutAmount,
            RequestAmount = row.RequestAmount,
            ConfirmedFee = row.ConfirmedFee,
            FeeOnTop = row.FeeMode == PayoutFeeMode.OnTop,
            Total = row.PayoutAmount + row.ConfirmedFee,
            PoolAmount = row.PoolId is null ? 0m : row.PoolAmount,
            Left = row.State == PayoutWithdrawalState.Completed ? LeftOf(row) : null,
            ClientId = row.ClientId,
            ExternalId = row.ExternalId,
            RawStatus = row.RawStatus,
            TxId = row.TxId,
            TxLink = book.TxLink(row.NetworkId, row.TxId),
            Fee = row.Fee,
            ReportedAmount = row.ReportedAmount,
            BalanceBefore = row.BalanceBefore,
            Error = row.Error is { Length: > 0 } error && error != sentence && error != difference ? error : null,
            PayoutStateText = PayoutStateText(row),
            StartedBy = UserName(row.StartedBy),
            CreatedAt = row.CreatedAt,
            RequestedAt = row.RequestedAt,
            RequestedAtText = row.RequestedAt is { } requested ? SettlementOverview.When(requested) : null,
            AnsweredAt = row.AnsweredAt,
            FinishedAt = row.FinishedAt,
            LookupCount = row.LookupCount,
            LastLookupAt = row.LastLookupAt,
            Seen = row.UpdatedAt.UtcTicks,
            Refreshes = OnItsWay(row, now),
            CanTakeBack = PayoutWithdrawals.TakeBackOpen(row),
            CanSayHappened = PayoutWithdrawals.HappenedOpen(row, now),
            CanSayNotHappened = PayoutWithdrawals.DidNotHappenOpen(row, now),
            CanSayFailedAtExchange = PayoutWithdrawals.FailedAtExchangeOpen(row, now),
            CanSayLeft = PayoutWithdrawals.LeftOpen(row, now),
            LeftMost = PayoutWithdrawals.MostLeft(row),
            CanNote = PayoutWithdrawals.NoteOpen(row),
            Evidence = PayoutWithdrawals.HasAbsenceEvidence(row) ? row.Error : null,
            Others = others.Select(w => Row(w, accounts, now)).ToList(),
            Decisions = decisions.Select(d => new DecisionRowViewModel
            {
                At = d.At,
                Who = UserName(d.UserId),
                Action = SettlementOverview.ActionText(d.Action),
                Note = d.Note ?? ""
            }).ToList()
        };
    }

    /// <summary>What a completed withdrawal took from the account; a part a person gave is what was booked for it.</summary>
    private static decimal? LeftOf(PayoutWithdrawalData row) =>
        PayoutWithdrawals.PartSent(row) ? null : PayoutWithdrawals.Left(row);

    // ---- The Send page --------------------------------------------------------------------------------

    /// <summary>
    /// What the page "Send from an exchange account" shows for the payouts it was asked for. The ids come
    /// from an address, so nothing about them is believed: every payout is loaded again and counts only when
    /// it is this store's, the plugin's and awaiting payment.
    /// </summary>
    /// <param name="chosen">The account a person chose for a payout before, by payout id.</param>
    /// <param name="looked">The payouts whose box "I have looked at the withdrawal history" was ticked before.</param>
    /// <param name="notes">What the last press on "Send" said about a payout, by payout id.</param>
    /// <param name="patience">
    /// How long one exchange account is waited for. An account that has not answered by then is shown as not
    /// read, and the page shows what the others can pay. Null: for as long as the page itself is waited for.
    /// </param>
    public async Task<PayoutSendViewModel> ReadSendAsync(string storeId, IEnumerable<string?>? payoutIds,
        IReadOnlyDictionary<string, string>? chosen = null, IReadOnlySet<string>? looked = null,
        IReadOnlyDictionary<string, string>? notes = null, TimeSpan? patience = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        var book = await names.GetOrBuiltInAsync(storeId, cancellationToken);
        var asked = (payoutIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!.Trim())
            .Distinct(StringComparer.Ordinal).ToList();
        var ids = asked.Take(MaxPayouts).ToList();
        var model = new PayoutSendViewModel { StoreId = storeId, LeftOut = asked.Count - ids.Count };
        if (ids.Count == 0)
            return model;

        var views = (await gateway.GetManyAsync(ids, cancellationToken)).Where(v => v.StoreId == storeId)
            .GroupBy(v => v.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var users = await stores.UserNamesAsync(storeId, cancellationToken);
        string UserName(string? id) => id is not null && users.TryGetValue(id, out var name) ? name : SettlementOverview.UnknownUserText;

        Dictionary<string, AccountName> accounts;
        List<AccountName> paying;
        Dictionary<string, List<PayoutWithdrawalData>> rows;
        Dictionary<string, string> settledBy;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            accounts = await AccountsAsync(db, storeId, cancellationToken);
            var payingIds = await db.Accounts.AsNoTracking().Where(a => a.StoreId == storeId && a.PayPayouts).Select(a => a.Id).ToListAsync(cancellationToken);
            paying = payingIds.Select(id => accounts[id]).OrderBy(a => a.Label, StringComparer.Ordinal).ThenBy(a => a.Id, StringComparer.Ordinal).ToList();
            rows = (await db.PayoutWithdrawals.AsNoTracking().Where(w => w.StoreId == storeId && ids.Contains(w.PayoutId)).ToListAsync(cancellationToken))
                .GroupBy(w => w.PayoutId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id).ToList(), StringComparer.Ordinal);
            var notSent = rows.Values.SelectMany(list => list).Where(w => w.State == PayoutWithdrawalState.NotSent).Select(w => w.Id).ToList();
            settledBy = (await db.Decisions.AsNoTracking()
                    .Where(d => d.PayoutWithdrawalId != null && notSent.Contains(d.PayoutWithdrawalId) && d.Action == PayoutWithdrawals.DidNotHappenAction)
                    .OrderBy(d => d.At).Select(d => new { d.PayoutWithdrawalId, d.UserId }).ToListAsync(cancellationToken))
                .GroupBy(d => d.PayoutWithdrawalId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().UserId, StringComparer.Ordinal);
        }

        // The withdrawal a payout is in progress for, or the one that stands in the way of another.
        PayoutWithdrawalData? Standing(string id) => (rows.GetValueOrDefault(id) ?? []).FirstOrDefault(w =>
            w.State is not (PayoutWithdrawalState.Refused or PayoutWithdrawalState.Failed or
                PayoutWithdrawalState.NotSent or PayoutWithdrawalState.TakenBack or PayoutWithdrawalState.Duplicate));

        // Every payout that can be paid is planned for every paying account. The accounts are asked side by
        // side, each one once for the whole page, so the page takes as long as its slowest account and no
        // longer; the payouts of one account are planned one after the other, from what that account said.
        var payable = new List<(string Id, string Asset, PayoutDestination Destination, decimal Amount)>();
        foreach (var id in ids)
            if (PayoutWithdrawals.WhyNotPayable(views.GetValueOrDefault(id), out var asset, out var destination) is null && Standing(id) is null)
                payable.Add((id, asset!, destination!, views[id].Amount!.Value));
        var plans = new System.Collections.Concurrent.ConcurrentDictionary<(string PayoutId, string AccountId), PayoutPlanResult>();
        if (payable.Count > 0 && paying.Count > 0)
        {
            var reads = new PayoutReads(payable.Select(p => p.Asset), patience);
            await Parallel.ForEachAsync(paying,
                new ParallelOptions { MaxDegreeOfParallelism = AccountsAtOnce, CancellationToken = cancellationToken },
                async (account, stop) =>
                {
                    foreach (var payout in payable)
                        plans[(payout.Id, account.Id)] = await planner.PlanAsync(storeId, account.Id, payout.Asset, payout.Destination,
                            payout.Amount, own: null, refresh: true, reads, stop);
                });
        }

        foreach (var id in ids)
        {
            var view = views.GetValueOrDefault(id);
            var own = rows.GetValueOrDefault(id) ?? [];
            var note = notes?.GetValueOrDefault(id);
            var notPayable = PayoutWithdrawals.WhyNotPayable(view, out var asset, out var destination);
            var standing = Standing(id);
            if (notPayable is not null || standing is not null)
            {
                var proofRow = view is null ? null : PayoutProof.RowIdOf(view.Proof);
                model.Payouts.Add(new PayoutSendRowViewModel
                {
                    PayoutId = id,
                    Asset = view is null ? null : PayoutNetworks.AssetOf(view.PayoutMethodId),
                    Amount = view?.Amount,
                    Destination = view?.Destination,
                    Network = destination is null ? null : book.Network(destination.NetworkId),
                    Address = destination?.Address,
                    Memo = destination?.Memo,
                    Reason = notPayable ?? PayoutWithdrawals.AlreadyStartedText,
                    WithdrawalId = standing?.Id ?? own.FirstOrDefault(w => w.Id == proofRow)?.Id,
                    Note = note
                });
                continue;
            }

            var amount = view!.Amount!.Value;
            var offers = new List<PayoutOfferViewModel>();
            var refusals = new List<PayoutAccountRefusalViewModel>();
            foreach (var account in paying)
            {
                var planned = plans[(id, account.Id)];
                if (planned.Plan is { } plan)
                    offers.Add(new PayoutOfferViewModel
                    {
                        AccountId = account.Id,
                        AccountLabel = account.Label,
                        ExchangeName = plan.ExchangeName,
                        Fee = plan.Fee,
                        Total = plan.Total,
                        MemoNotExpected = plan.MemoNotExpected,
                        PoolAmount = plan.PoolId is null ? 0m : plan.PoolAmount
                    });
                else
                    refusals.Add(new PayoutAccountRefusalViewModel
                    {
                        AccountLabel = account.Label,
                        ExchangeName = account.ExchangeName,
                        Reason = planned.Refusal ?? NoAccountCanPayText
                    });
            }
            offers = offers.OrderBy(o => o.Fee).ThenBy(o => o.AccountLabel, StringComparer.Ordinal).ThenBy(o => o.AccountId, StringComparer.Ordinal).ToList();

            string? earlierSentence = null, earlierExchange = null;
            if (own.FirstOrDefault(w => w.State == PayoutWithdrawalState.NotSent) is { } earlier)
            {
                accounts.TryGetValue(earlier.AccountId, out var from);
                earlierExchange = from?.ExchangeName ?? "the exchange";
                earlierSentence = string.Format(CultureInfo.InvariantCulture, EarlierNotSentText, from?.Label ?? GoneAccountText,
                    SettlementOverview.When(earlier.RequestedAt ?? earlier.CreatedAt), UserName(settledBy.GetValueOrDefault(earlier.Id)));
            }

            string? picked = null;
            if (chosen is not null && chosen.TryGetValue(id, out var before) && offers.Any(o => o.AccountId == before))
                picked = before;
            model.Payouts.Add(new PayoutSendRowViewModel
            {
                PayoutId = id,
                Asset = asset,
                Amount = amount,
                Destination = destination!.ToString(),
                Network = book.Network(destination.NetworkId),
                Address = destination.Address,
                Memo = destination.Memo,
                Reason = offers.Count > 0 ? null : paying.Count == 0 ? NoAccountPaysText : NoAccountCanPayText,
                Offers = offers,
                Refusals = refusals,
                ChosenAccountId = picked ?? offers.FirstOrDefault()?.AccountId,
                EarlierSentence = earlierSentence,
                EarlierExchange = earlierExchange,
                LookedAtHistory = looked is not null && looked.Contains(id),
                Note = note
            });
        }
        return model;
    }
}
