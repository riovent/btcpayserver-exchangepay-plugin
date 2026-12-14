using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using ExchangePay.Core.Catalog;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Services;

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
    IStoreGateway stores)
{
    /// <summary>How many payouts one page sends. Every one of them costs a read of a balance at an exchange.</summary>
    public const int MaxPayouts = 20;
    /// <summary>How many ended withdrawals a list shows.</summary>
    public const int HistoryLength = SettlementOverview.HistoryLength;

    public const string NoAccountPaysText = "No exchange account of this store may pay payouts.";
    public const string NoAccountCanPayText = "No exchange account can pay this payout now.";
    /// <summary>{0} the account, {1} the time of the request, {2} the user.</summary>
    public const string EarlierNotSentText =
        "A withdrawal for this payout was requested from {0} on {1} and settled as not sent by {2}. " +
        "Sending again pays the recipient twice if that withdrawal happened after all.";
    public const string ChangedText = "The figures changed after the page was opened. Nothing was written for this payout. Look at the new figures.";
    public const string ChooseAccountText = "Choose the exchange account that pays this payout.";
    public const string NothingSentText = "Nothing was sent.";
    public const string GoneAccountText = "an account no longer on this store";

    private static string Plain(decimal value) => SettlementPlanner.Plain(value);

    // ---- Sentences ------------------------------------------------------------------------------------

    /// <summary>The sentence of a payout withdrawal, from its state.</summary>
    public static string Sentence(PayoutWithdrawalData row, string exchangeName, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(row);
        var amount = $"{Plain(row.PayoutAmount)} {row.Asset}";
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

    /// <summary>The payout withdrawals of a store: what waits for a person, what is on its way and the last that ended.</summary>
    public async Task<PayoutWithdrawalsViewModel> ReadListAsync(string storeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await ReadListAsync(db, storeId, cancellationToken);
    }

    /// <summary>The same, on a connection the caller already holds.</summary>
    public static async Task<PayoutWithdrawalsViewModel> ReadListAsync(ExchangePayDbContext db, string storeId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var now = await db.NowAsync(cancellationToken);
        var open = await db.PayoutWithdrawals.AsNoTracking()
            .Where(w => w.StoreId == storeId &&
                        (w.State == PayoutWithdrawalState.Created || w.State == PayoutWithdrawalState.Queued || w.State == PayoutWithdrawalState.Sending ||
                         w.State == PayoutWithdrawalState.Accepted || w.State == PayoutWithdrawalState.Unknown))
            .OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).ToListAsync(cancellationToken);
        var ended = await db.PayoutWithdrawals.AsNoTracking()
            .Where(w => w.StoreId == storeId &&
                        w.State != PayoutWithdrawalState.Created && w.State != PayoutWithdrawalState.Queued && w.State != PayoutWithdrawalState.Sending &&
                        w.State != PayoutWithdrawalState.Accepted && w.State != PayoutWithdrawalState.Unknown)
            .OrderByDescending(w => w.FinishedAt ?? w.UpdatedAt).ThenByDescending(w => w.Id).Take(HistoryLength).ToListAsync(cancellationToken);
        // A difference nobody noted stays in view however old its row is.
        var unnoted = (await db.PayoutWithdrawals.AsNoTracking()
                .Where(w => w.StoreId == storeId && w.NotedAt == null &&
                            (w.State == PayoutWithdrawalState.Duplicate || w.State == PayoutWithdrawalState.Completed ||
                             w.SyncedState == PayoutWithdrawals.CancelledMark ||
                             (w.State == PayoutWithdrawalState.Failed && w.SyncedState == PayoutWithdrawals.CompletedMark)))
                .OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).ToListAsync(cancellationToken))
            .Where(w => PayoutWithdrawals.Difference(w, "") is not null).ToList();
        if (open.Count + ended.Count + unnoted.Count == 0)
            return new PayoutWithdrawalsViewModel { StoreId = storeId };

        var accounts = await AccountsAsync(db, storeId, cancellationToken);
        var needs = open.Where(w => PayoutWithdrawals.NeedsDecision(w, now) is not null)
            .Concat(unnoted).DistinctBy(w => w.Id).Select(w => Row(w, accounts, now)).ToList();
        return new PayoutWithdrawalsViewModel
        {
            StoreId = storeId,
            NeedsYou = needs,
            Open = open.Select(w => Row(w, accounts, now)).ToList(),
            Ended = ended.Select(w => Row(w, accounts, now)).ToList(),
            Refreshes = open.Any(w => OnItsWay(w, now))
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
            Network = NetworkCatalog.DisplayName(row.NetworkId),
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
            Fee = row.Fee,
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
    public async Task<PayoutSendViewModel> ReadSendAsync(string storeId, IEnumerable<string?>? payoutIds,
        IReadOnlyDictionary<string, string>? chosen = null, IReadOnlySet<string>? looked = null,
        IReadOnlyDictionary<string, string>? notes = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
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

        var refreshed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var view = views.GetValueOrDefault(id);
            var own = rows.GetValueOrDefault(id) ?? [];
            var note = notes?.GetValueOrDefault(id);
            var notPayable = PayoutWithdrawals.WhyNotPayable(view, out var asset, out var destination);
            // The withdrawal the payout is in progress for, or the one that stands in the way of another.
            var standing = own.FirstOrDefault(w => w.State is not (PayoutWithdrawalState.Refused or PayoutWithdrawalState.Failed or
                PayoutWithdrawalState.NotSent or PayoutWithdrawalState.TakenBack or PayoutWithdrawalState.Duplicate));
            if (notPayable is not null || standing is not null)
            {
                var proofRow = view is null ? null : PayoutProof.RowIdOf(view.Proof);
                model.Payouts.Add(new PayoutSendRowViewModel
                {
                    PayoutId = id,
                    Asset = view is null ? null : PayoutNetworks.AssetOf(view.PayoutMethodId),
                    Amount = view?.Amount,
                    Destination = view?.Destination,
                    Network = destination is null ? null : NetworkCatalog.DisplayName(destination.NetworkId),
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
                var planned = await planner.PlanAsync(storeId, account.Id, asset!, destination!, amount, own: null,
                    refresh: refreshed.Add(account.Id), cancellationToken);
                if (planned.Plan is { } plan)
                    offers.Add(new PayoutOfferViewModel
                    {
                        AccountId = account.Id,
                        AccountLabel = account.Label,
                        ExchangeName = plan.ExchangeName,
                        Fee = plan.Fee,
                        Total = plan.Total,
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
                Network = NetworkCatalog.DisplayName(destination.NetworkId),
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
