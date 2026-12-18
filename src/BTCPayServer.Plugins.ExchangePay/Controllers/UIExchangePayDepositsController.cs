using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Matching;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// The deposits read from a store's exchange accounts, and what only a person can decide about them: to
/// which invoice a deposit goes that the rules could not credit, and which deposits are not payments at all.
/// </summary>
public sealed class UIExchangePayDepositsController(
    DepositQueries deposits,
    DepositDecisions decisions,
    AccountService accounts,
    DepositReader reader,
    IInvoiceLookup invoices,
    ExchangePayAssets assets,
    TimeProvider time,
    StoreNames names,
    IStringLocalizer stringLocalizer)
    : ExchangePayStoreController(stringLocalizer)
{
    public const int MaxInvoiceIdLength = 100;

    /// <summary>The longest text the list is searched for. No id of an invoice or of a deposit is longer.</summary>
    public const int MaxSearchLength = 200;

    /// <summary>
    /// One page of one list of deposits, narrowed to what the address asks for. Nothing in the address can
    /// make the page fail: a value the page does not know is left out, and the page says so where a person
    /// typed it.
    /// </summary>
    /// <param name="account">The id of one of the store's accounts: only deposits on its exchange account.</param>
    /// <param name="state">One of <see cref="DepositState"/>, as the exchange reported the deposit last.</param>
    /// <param name="from">The first day of "First read" (<see cref="DepositsViewModel.DayFormat"/>).</param>
    /// <param name="to">The last day of "First read", the whole day.</param>
    /// <param name="searchText">The exact id of an invoice, or the exchange's exact id of a deposit.</param>
    /// <param name="timezone">The time zone the page shows its times in, which the two days are meant in. The browser fills it in.</param>
    [HttpGet("deposits")]
    public async Task<IActionResult> Deposits(string? show = null, int skip = 0, int count = DepositsViewModel.CountDefault,
        string? account = null, string? asset = null, string? state = null, string? from = null, string? to = null,
        string? searchText = null, string? timezone = null)
    {
        var list = DepositLists.Normalize(show);
        var cancellationToken = HttpContext.RequestAborted;
        var all = await accounts.ListAsync(StoreId, cancellationToken);
        var byKey = ByKey(all);
        var lookAssets = await LookAssetsAsync(cancellationToken);
        var narrowing = Narrow(byKey, account, asset, state, from, to, searchText, timezone);
        count = ListPaging.SizeOf(count);
        // The address says where the page starts, and a page further back costs the database every row
        // before it. Beyond the list's reach the page says to narrow the list instead.
        skip = ListPagerViewModel.StartOf(skip);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var each in DepositLists.All)
            counts[each] = await deposits.CountAsync(StoreId, Filter(each), cancellationToken);

        var wanted = narrowing.Apply(Filter(list));
        int? total = !narrowing.Any ? counts[list]
            : CountsNarrowed(list, narrowing) ? await deposits.CountAsync(StoreId, wanted, cancellationToken)
            : null;
        if (total is { } known)
            skip = ListPaging.Start(skip, count, known);
        // One deposit more than the page holds says that another page follows, where nothing was counted.
        var rows = await deposits.ListAsync(StoreId, wanted with { Skip = skip, Take = count + 1 }, cancellationToken);
        var more = rows.Count > count;
        if (more)
            rows = rows.Take(count).ToList();
        else if (total is null && (rows.Count > 0 || skip == 0))
            total = skip + rows.Count;
        // The last page the list leads to: the pager offers no page further on, which it does where no
        // total says that one follows, and the page says how to see older deposits.
        var atReach = more && skip >= ListPagerViewModel.Reach;
        if (atReach)
            total = null;

        // Only the two lists of deposits that wait for something say what the server still does about each.
        var outlooks = DepositLists.Waiting(list) ? await deposits.OutlookAsync(rows, cancellationToken) : null;
        // A deposit is in one of three lists, and an id is searched for in the one that is shown. When
        // nothing is found there, the page says in which of the lists a deposit with this id is.
        var foundIn = new List<string>();
        if (narrowing.Search is { } search && rows.Count == 0 && skip == 0)
        {
            var named = await deposits.ListAsync(StoreId, new DepositFilter { Search = search }, cancellationToken);
            foundIn.AddRange(new[] { DepositLists.Open, DepositLists.Aside, DepositLists.Credited }.Where(l => named.Any(d => DepositLists.Of(d) == l)));
        }
        if (narrowing.TimeZone is { } zone)
            ViewData.SetPageTimeZone(zone);

        var shownAssets = lookAssets.Concat(rows.Select(d => d.Asset)).Append(narrowing.Asset).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var book = await names.GetAsync(StoreId, cancellationToken);
        var model = new DepositsViewModel
        {
            StoreId = StoreId,
            Show = list,
            Deposits = rows.Select(d => DepositRowViewModel.From(d, byKey, outlooks?[d.Id], book)).ToList(),
            OpenCount = counts[DepositLists.Open],
            AsideCount = counts[DepositLists.Aside],
            CreditedCount = counts[DepositLists.Credited],
            UnwrittenCount = counts[DepositLists.Unwritten],
            UnfinishedCount = counts[DepositLists.Unfinished],
            Skip = skip,
            Count = count,
            Total = total,
            AtReach = atReach,
            SearchText = narrowing.Search,
            Account = narrowing.Account,
            Asset = narrowing.Asset,
            State = narrowing.State,
            From = narrowing.From,
            To = narrowing.To,
            TimeZone = narrowing.TimeZone,
            FilterAccounts = byKey.Values.OrderBy(a => a.Priority).Select(a => new DepositFilterAccountViewModel(a.Id, a.Label, a.ExchangeName)).ToList(),
            FilterAssets = assets.All.Where(a => shownAssets.Contains(a.Code)).Select(a => a.Code).ToList(),
            FilterProblems = narrowing.Problems,
            FoundIn = foundIn,
            LookAccounts = Readable(all).Select(a => new LookAccountViewModel(a.Id, a.Label, a.ExchangeName)).ToList(),
            LookAssets = lookAssets.ToList()
        };
        // The pager makes its links from the address of the request. What the page made of the address
        // goes over it, so that a link never carries on a value the page left out.
        model.PaginationQuery = model.RouteOf(list).ToDictionary(pair => pair.Key, pair => (object)pair.Value);
        return Page("Deposits", model);
    }

    /// <summary>
    /// Reads one account's history for one asset over a period the person chose. The server reads an
    /// account by itself only while an invoice can still be paid there or the payment of a deposit that
    /// belongs to an invoice can still change, so a payment that came at another time is found this way. What the read finds goes through the same
    /// rules as every other read.
    /// </summary>
    [HttpPost("deposits/look")]
    public async Task<IActionResult> Look(string? accountId, string? asset, int days)
    {
        var back = RedirectToAction(nameof(Deposits), new { storeId = StoreId });
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(asset) || !DepositsViewModel.Periods.Contains(days))
        {
            Failure(StringLocalizer["Choose the account, the asset and the period to read."].Value);
            return back;
        }
        var cancellationToken = HttpContext.RequestAborted;
        if (await accounts.GetAsync(StoreId, accountId, cancellationToken) is not { } account)
            return NotFound();
        var code = (await LookAssetsAsync(cancellationToken)).FirstOrDefault(a => string.Equals(a, asset.Trim(), StringComparison.OrdinalIgnoreCase));
        if (code is null)
            return NotFound();
        if (account.AuthFailedAt is not null)
        {
            Failure(StringLocalizer["\"{0}\" can't be read: its key does not work. Check the key on the account's page first.", account.Label].Value);
            return back;
        }

        var period = days == 1
            ? StringLocalizer["the last 24 hours"].Value
            : StringLocalizer["the last {0} days", days].Value;
        var now = time.GetUtcNow();
        try
        {
            using var deadline = ExchangeDeadline();
            var result = await reader.ReadAsync(new HistoryRead(account.AccountKey, now - TimeSpan.FromDays(days), now, [code]), deadline.Token);
            var summary = result.Summary;
            if (summary.Records == 0)
                Success(StringLocalizer["\"{0}\" reports no {1} deposit in {2}.", account.Label, code, period].Value);
            else
                Success(StringLocalizer["\"{0}\" was read for {1} over {2}. Deposits found: {3}. New here: {4}. Matched to an invoice by the usual rules: {5}.",
                    account.Label, code, period, summary.Records, summary.NewDeposits, summary.Attributed].Value);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            Warn(StringLocalizer["\"{0}\" did not answer in time, so the list may be incomplete. Try again, or choose a shorter period.", account.Label].Value, []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Failure(StringLocalizer["\"{0}\" could not be read: {1}", account.Label, ErrorText.Describe(ex)].Value);
        }
        return back;
    }

    [HttpGet("deposits/{depositId}")]
    public async Task<IActionResult> Deposit(string depositId)
    {
        var cancellationToken = HttpContext.RequestAborted;
        if (await deposits.GetAsync(StoreId, depositId, cancellationToken) is not { } deposit)
            return NotFound();
        return Page("Deposit", await DescribeAsync(deposit, cancellationToken));
    }

    /// <summary>Asks the exchange for the deposit again, so that the page shows where it stands now.</summary>
    [HttpPost("deposits/{depositId}/read")]
    public async Task<IActionResult> ReadAgain(string depositId)
    {
        var cancellationToken = HttpContext.RequestAborted;
        if (await deposits.GetAsync(StoreId, depositId, cancellationToken) is not { } deposit)
            return NotFound();
        var back = RedirectToAction(nameof(Deposit), new { storeId = StoreId, depositId });
        // The page offers no read of a card's money; a request that asks for one all the same reads nothing.
        if (DepositService.GiftCardEntryId(deposit.DepositId) is not null)
        {
            Failure(StringLocalizer["This is what a redeemed gift card held. The exchange reported no deposit for it, so there is nothing to ask the exchange about."].Value);
            return back;
        }
        var account = Readable(await accounts.ListAsync(StoreId, cancellationToken)).FirstOrDefault(a => a.AccountKey == deposit.AccountKey);
        if (account is null)
        {
            Failure(StringLocalizer["The exchange can't be asked: this store has no account with a working key for this deposit."].Value);
            return back;
        }

        try
        {
            using var deadline = ExchangeDeadline();
            var read = await reader.ReadAgainAsync(deposit, deadline.Token);
            var now = await deposits.GetAsync(StoreId, depositId, cancellationToken);
            if (now is null)
                return RedirectToAction(nameof(Deposits), new { storeId = StoreId });
            if (!read.Returned)
                Warn(StringLocalizer["\"{0}\" did not return this deposit, so this read changed nothing about it.", account.Label].Value, []);
            else
                SayWhatTheReadLeft(deposit, now, account.Label);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            Warn(StringLocalizer["\"{0}\" did not answer in time, so nothing about this deposit changed. Try again in a moment.", account.Label].Value, []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Failure(StringLocalizer["\"{0}\" could not be read: {1}", account.Label, ErrorText.Describe(ex)].Value);
        }
        return back;
    }

    /// <summary>
    /// What a read that returned the deposit left behind. A read that returns a deposit of an invoice
    /// writes its payment when none is on record and brings one that is there in line with what the
    /// exchange says; the message says so only when the deposit shows that it happened.
    /// </summary>
    /// <param name="before">The deposit as the page showed it.</param>
    private void SayWhatTheReadLeft(DepositData before, DepositData now, string accountLabel)
    {
        if (now.InvoiceId is not { } invoiceId)
        {
            Success(StringLocalizer["The deposit was read again from \"{0}\".", accountLabel].Value);
            return;
        }
        if (now.PaymentId is null)
        {
            Warn(StringLocalizer["The deposit was read again from \"{0}\". It belongs to invoice {1}, but its payment is not on record: writing it failed or was refused, or it was written and could not be noted on the deposit. This page shows where it stands.",
                accountLabel, invoiceId].Value, []);
            return;
        }
        if (!DepositService.PaymentInLine(now.State, now.PaymentStatus))
        {
            Warn(StringLocalizer["The deposit was read again from \"{0}\", but this server has no record that the payment on invoice {1} is what the exchange's answer calls for: bringing the payment up to date, or noting that on the deposit, failed. The server's log says what happened.",
                accountLabel, invoiceId].Value, []);
            return;
        }
        if (before.HasOwner)
        {
            Success(StringLocalizer["The deposit was read again from \"{0}\".", accountLabel].Value);
            return;
        }
        // The deposit got its invoice since the page was opened.
        if (now.AssignedManually)
            Success(StringLocalizer["The deposit was read again from \"{0}\". In the meantime a person gave it to invoice {1}.", accountLabel, invoiceId].Value);
        else if (now.PaymentStatus == nameof(RecordedPaymentStatus.Settled))
            Success(StringLocalizer["The deposit was read again, and the usual rules credited it to invoice {0}.", invoiceId].Value);
        else if (now.PaymentStatus == nameof(RecordedPaymentStatus.Unaccounted))
            Warn(StringLocalizer["The deposit was read again, and the usual rules matched it to invoice {0}. The exchange rejected or returned the deposit, so its payment does not count. Nothing was credited.", invoiceId].Value, []);
        else
            Warn(StringLocalizer["The deposit was read again, and the usual rules matched it to invoice {0}. Its payment is on the invoice and does not count yet, because the exchange has not finished the deposit.", invoiceId].Value, []);
    }

    /// <summary>
    /// Writes the payment of a deposit that belongs to an invoice and has none on record: writing it
    /// failed, was interrupted or was refused when the deposit got its owner, or the payment was written
    /// and could not be noted on the deposit. The server tries this by itself for a while; the button is
    /// for a person who does not want to wait, and for the time after that.
    /// </summary>
    [HttpPost("deposits/{depositId}/payment")]
    public async Task<IActionResult> WritePayment(string depositId)
    {
        var cancellationToken = HttpContext.RequestAborted;
        if (await deposits.GetAsync(StoreId, depositId, cancellationToken) is null)
            return NotFound();
        var back = RedirectToAction(nameof(Deposit), new { storeId = StoreId, depositId });
        var result = await decisions.WritePaymentAsync(StoreId, depositId, cancellationToken);
        if (result.Deposit is not { } deposit)
            return NotFound();
        var invoiceId = deposit.InvoiceId ?? "";
        switch (result.Outcome)
        {
            case PaymentWriteOutcome.Written when deposit.State == DepositState.Failed:
                Success(StringLocalizer["The deposit was noted on invoice {0} as a payment that does not count, because the exchange rejected or returned it. Nothing was credited.", invoiceId].Value);
                break;
            case PaymentWriteOutcome.Written:
                Success(StringLocalizer["The payment of {0} {1} was written to invoice {2}.", DepositText.Amount(deposit.Amount), deposit.Asset, invoiceId].Value);
                break;
            case PaymentWriteOutcome.Found:
                Success(StringLocalizer["Invoice {0} had the payment of this deposit already; only the deposit's note of it was missing, and that is written now. The payment itself was not changed.", invoiceId].Value);
                break;
            case PaymentWriteOutcome.AlreadyWritten:
                Success(StringLocalizer["Invoice {0} already has the payment of this deposit. Nothing was written again.", invoiceId].Value);
                break;
            case PaymentWriteOutcome.NoOwner:
                Failure(StringLocalizer["No invoice owns this deposit, so there is no payment to write."].Value);
                break;
            case PaymentWriteOutcome.NotFinal:
                Failure(StringLocalizer["Nothing was written: the exchange had not finished this deposit when it was last read, and the payment of such a deposit is never written from what is stored. A read of the account that returns the deposit writes it, with what the exchange says then."].Value);
                break;
            case PaymentWriteOutcome.InvoiceUnavailable:
                Failure(StringLocalizer["Invoice {0} can't take the payment: it no longer exists, or it can no longer be paid with {1} through ExchangePay. Nothing was written.", invoiceId, deposit.Asset].Value);
                break;
            case PaymentWriteOutcome.Conflict:
                Failure(StringLocalizer["BTCPay Server already has a payment for this deposit on another invoice, so nothing was written to invoice {0}.", invoiceId].Value);
                break;
            case PaymentWriteOutcome.NotNoted:
                Warn(StringLocalizer["Invoice {0} has the payment of this deposit, but that could not be noted on the deposit, so this page still shows no payment. Trying again is safe: the payment is found on the invoice, not written a second time. The server's log says what kept it from being noted.", invoiceId].Value, []);
                break;
            default:
                Failure(StringLocalizer["Writing the payment to invoice {0} ended in an error on this server, so it is not certain whether the invoice has it. Trying again is safe: a payment that is on the invoice is found, not written a second time. The server's log says what went wrong.", invoiceId].Value);
                break;
        }
        return back;
    }

    /// <summary>
    /// Credits a deposit to an invoice because a person said so. The first request only shows what is about
    /// to happen; nothing is written until the person confirms on that page. The confirmation carries what
    /// that page showed (<paramref name="shown"/>): one that carries nothing, or what is no longer so, shows
    /// the page again as things are now and writes nothing, so that the decision is always taken on what
    /// was read.
    /// </summary>
    [HttpPost("deposits/{depositId}/assign")]
    public async Task<IActionResult> Assign(string depositId, string? invoiceId, bool confirmed = false, string? shown = null)
    {
        var cancellationToken = HttpContext.RequestAborted;
        if (await deposits.GetAsync(StoreId, depositId, cancellationToken) is not { } deposit)
            return NotFound();
        var back = RedirectToAction(nameof(Deposit), new { storeId = StoreId, depositId });
        if (DepositDecisions.WhyNotAssignable(deposit) is { } obstacle)
        {
            Failure(obstacle);
            return back;
        }
        invoiceId = invoiceId?.Trim();
        if (string.IsNullOrEmpty(invoiceId))
        {
            Failure(StringLocalizer["Choose an invoice from the list or enter its id."].Value);
            return back;
        }
        var invoice = invoiceId.Length > MaxInvoiceIdLength ? null : await invoices.GetAsync(invoiceId, cancellationToken);
        if (invoice is null || !string.Equals(invoice.StoreId, StoreId, StringComparison.Ordinal))
        {
            Failure(StringLocalizer["This store has no invoice with the id you entered. Copy the id from the invoice's page."].Value);
            return back;
        }
        if (!Accepts(invoice, deposit.Asset))
        {
            Failure(StringLocalizer["Invoice {0} can't be paid with {1} through ExchangePay, so this deposit can't be credited to it.", invoice.Id, deposit.Asset].Value);
            return back;
        }

        var row = DepositRowViewModel.From(deposit, ByKey(await accounts.ListAsync(StoreId, cancellationToken)),
            names: await names.GetAsync(StoreId, cancellationToken));
        var page = new AssignDepositViewModel
        {
            StoreId = StoreId,
            Deposit = row,
            InvoiceId = invoice.Id,
            Stage = invoice.Stage,
            Price = invoice.Price,
            Currency = invoice.Currency,
            CreatedAt = invoice.CreatedAt
        };
        if (!confirmed)
            return Page("AssignDeposit", page);
        if (!string.Equals(shown, page.Shown, StringComparison.Ordinal))
        {
            Failure(StringLocalizer[AssignDepositViewModel.ChangedText].Value);
            return Page("AssignDeposit", page);
        }

        var result = await decisions.AssignDepositAsync(StoreId, depositId, invoice.Id, deposit.Amount, cancellationToken);
        if (!result.Ok || result.Deposit is not { } credited)
            Failure(StringLocalizer["The deposit was not credited: {0}", result.Error ?? ""].Value);
        else if (result.PaymentOwed)
            Warn(StringLocalizer["The deposit of {0} {1} belongs to invoice {2} now, but its payment is not on record: writing it to the invoice, or noting it on the deposit, failed with an error on this server. The deposit stays with the invoice. This page shows where its payment stands.",
                DepositText.Amount(credited.Amount), credited.Asset, invoice.Id].Value, []);
        // What the exchange said last decides the payment, and another server process may have learnt more
        // while the deposit was credited.
        else if (credited.PaymentStatus == nameof(RecordedPaymentStatus.Settled))
            Success(StringLocalizer["{0} {1} was credited to invoice {2}.", DepositText.Amount(credited.Amount), credited.Asset, invoice.Id].Value);
        else if (credited.PaymentStatus == nameof(RecordedPaymentStatus.Unaccounted))
            Warn(StringLocalizer["The exchange rejected or returned the deposit while it was being credited. It belongs to invoice {0} now as a payment that does not count. Nothing was credited.", invoice.Id].Value, []);
        else
            Warn(StringLocalizer["The deposit of {0} {1} belongs to invoice {2} now, but the exchange no longer reports it as final. Its payment waits on the invoice until the exchange has finished the deposit.",
                DepositText.Amount(credited.Amount), credited.Asset, invoice.Id].Value, []);
        return back;
    }

    /// <param name="aside">True: the deposit is not a payment. False: it waits for a decision again.</param>
    [HttpPost("deposits/{depositId}/set-aside")]
    public async Task<IActionResult> SetAside(string depositId, bool aside)
    {
        var cancellationToken = HttpContext.RequestAborted;
        if (await deposits.GetAsync(StoreId, depositId, cancellationToken) is not { } deposit)
            return NotFound();
        if (!await decisions.SetAsideAsync(StoreId, depositId, aside, cancellationToken))
        {
            // Only a deposit without an invoice is set aside or put back. This one may have got its
            // invoice after the page was opened, so the invoice is taken from the deposit as it is now.
            if (await deposits.GetAsync(StoreId, depositId, cancellationToken) is not { } current)
                return NotFound();
            if (current.InvoiceId is { } owner)
                Failure(StringLocalizer["Nothing was changed: the deposit belongs to invoice {0}.", owner].Value);
            else
                Failure(StringLocalizer["Nothing was changed: the deposit was being changed at the same moment. This page shows it as it is now."].Value);
            return RedirectToAction(nameof(Deposit), new { storeId = StoreId, depositId });
        }
        if (aside)
            Success(StringLocalizer["The deposit of {0} {1} was set aside. It stays listed under \"Set aside\" and can be put back from there.", DepositText.Amount(deposit.Amount), deposit.Asset].Value);
        else
            Success(StringLocalizer["The deposit of {0} {1} waits for a decision again.", DepositText.Amount(deposit.Amount), deposit.Asset].Value);
        return RedirectToAction(nameof(Deposits), new { storeId = StoreId });
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private static DepositFilter Filter(string list) => list switch
    {
        DepositLists.Aside => new DepositFilter { Owned = false, SetAside = true },
        DepositLists.Credited => new DepositFilter { Owned = true },
        DepositLists.Unwritten => new DepositFilter { Need = DepositNeed.Payment },
        DepositLists.Unfinished => new DepositFilter { Need = DepositNeed.Read },
        _ => new DepositFilter { Owned = false, SetAside = false }
    };

    /// <summary>
    /// True when a narrowed list is counted. The deposits that wait for something are few and have an index
    /// of their own, so counting among them is cheap. The two lists that only grow are counted narrowed
    /// only for a search, which is two looks into an index: any other count there could have to go through
    /// every deposit, and the page moves through the list without knowing its length instead.
    /// </summary>
    private static bool CountsNarrowed(string list, Narrowing narrowing) =>
        list is not (DepositLists.Credited or DepositLists.Aside) || narrowing.Search is not null;

    /// <summary>What a list is narrowed to, as the page read it from the address.</summary>
    /// <param name="Account">The id of the account that stands for its exchange account on the page.</param>
    /// <param name="From">The first day as it was written, kept for the form.</param>
    /// <param name="TimeZone">The zone the days were read in. Null when no day narrows the list.</param>
    /// <param name="Problems">What was asked for and left out, said for the person who typed it.</param>
    private sealed record Narrowing(string? Account, string? AccountKey, string? Asset, DepositState? State,
        string? From, string? To, string? TimeZone, DateTimeOffset? Since, DateTimeOffset? Until, string? Search, List<string> Problems)
    {
        public bool Any => AccountKey is not null || Asset is not null || State is not null || Since is not null || Until is not null || Search is not null;

        public DepositFilter Apply(DepositFilter list) =>
            list with { AccountKey = AccountKey, Asset = Asset, State = State, From = Since, To = Until, Search = Search };
    }

    private Narrowing Narrow(Dictionary<string, AccountView> byKey, string? account, string? asset, string? state,
        string? from, string? to, string? searchText, string? timezone)
    {
        var problems = new List<string>();
        // An account the store does not have, an asset or a state that does not exist: such a value comes
        // from an old link or a changed address, never from the form, and the list is shown without it.
        var chosen = string.IsNullOrWhiteSpace(account) ? null : byKey.Values.FirstOrDefault(a => a.Id == account.Trim());
        var code = string.IsNullOrWhiteSpace(asset)
            ? null
            : assets.All.FirstOrDefault(a => string.Equals(a.Code, asset.Trim(), StringComparison.OrdinalIgnoreCase))?.Code;
        DepositState? reported = Enum.GetValues<DepositState>().Cast<DepositState?>()
            .FirstOrDefault(s => string.Equals(DepositsViewModel.StateValue(s!.Value), state?.Trim(), StringComparison.OrdinalIgnoreCase));

        var zone = TimeZoneInfo.Utc;
        if (timezone?.Trim() is { Length: > 0 and <= 64 } zoneId && TimeZones.TryGet(zoneId) is { } known)
            zone = known;
        var first = Day(from, problems);
        var last = Day(to, problems);
        DateTimeOffset? since = null, until = null;
        try
        {
            since = first is { } firstDay ? StartOfDay(firstDay, zone) : null;
            // The last day counts whole. PostgreSQL keeps times to the microsecond.
            until = last is { } lastDay ? StartOfDay(lastDay.AddDays(1), zone) - TimeSpan.FromMicroseconds(1) : null;
        }
        catch (ArgumentException)
        {
            // A day at the very start or end of the calendar has no day before or after it.
            (first, last, since, until) = (null, null, null, null);
            problems.Add(StringLocalizer["The days are outside what the calendar can hold, so the list is not narrowed by them."].Value);
        }
        if (first > last)
            problems.Add(StringLocalizer["The first day is after the last day, so no deposit can match."].Value);

        var text = searchText?.Trim();
        if (text is { Length: > MaxSearchLength })
        {
            text = null;
            problems.Add(StringLocalizer["The text to search for is longer than any id, so the list is not searched for it."].Value);
        }

        var days = first is not null || last is not null;
        return new Narrowing(
            chosen?.Id, chosen?.AccountKey, code, reported,
            first?.ToString(DepositsViewModel.DayFormat, CultureInfo.InvariantCulture),
            last?.ToString(DepositsViewModel.DayFormat, CultureInfo.InvariantCulture),
            days ? zone.Id : null, since, until, string.IsNullOrEmpty(text) ? null : text, problems);
    }

    private DateOnly? Day(string? text, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (DateOnly.TryParseExact(text.Trim(), DepositsViewModel.DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return day;
        problems.Add(StringLocalizer["\"{0}\" is not a day, so the list is not narrowed by it. A day is written like 2026-01-31.", Shortened(text.Trim())].Value);
        return null;
    }

    private static string Shortened(string text) => text.Length <= 40 ? text : text[..40] + "...";

    /// <summary>
    /// The moment a day starts in a time zone. Where the clocks are put forward over midnight the day
    /// starts at that moment, and where they are put back over midnight it starts at the first midnight.
    /// </summary>
    internal static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo zone)
    {
        var midnight = day.ToDateTime(TimeOnly.MinValue);
        var offset = zone.IsAmbiguousTime(midnight) ? zone.GetAmbiguousTimeOffsets(midnight).Max() : zone.GetUtcOffset(midnight);
        return new DateTimeOffset(midnight, offset);
    }

    /// <summary>The store's accounts by exchange account. Where two rows share one, the one used first wins.</summary>
    private static Dictionary<string, AccountView> ByKey(IReadOnlyList<AccountView> all)
    {
        var result = new Dictionary<string, AccountView>(StringComparer.Ordinal);
        foreach (var account in all.OrderByDescending(a => a.Enabled).ThenBy(a => a.Priority))
            result.TryAdd(account.AccountKey, account);
        return result;
    }

    /// <summary>One row per exchange account whose key works, disabled accounts included: money can still arrive there.</summary>
    private static List<AccountView> Readable(IReadOnlyList<AccountView> all) =>
        ByKey(all.Where(a => a.AuthFailedAt is null).ToList()).Values.OrderBy(a => a.Priority).ToList();

    /// <summary>
    /// The assets an invoice of the store can hold a payment for: the ones the store has settings for, and
    /// the ones earlier invoices asked for.
    /// </summary>
    private async Task<IReadOnlyList<string>> LookAssetsAsync(CancellationToken cancellationToken)
    {
        var wanted = StoreAssets.Configured(CurrentStore, assets.All).ToHashSet(StringComparer.OrdinalIgnoreCase);
        wanted.UnionWith(await deposits.ReservedAssetsAsync(StoreId, cancellationToken));
        return assets.All.Where(a => wanted.Contains(a.Code)).Select(a => a.Code).ToArray();
    }

    private static bool Accepts(InvoiceSnapshot invoice, string asset) =>
        invoice.PaymentMethodIds.Contains(ExchangePayAssets.IdOf(asset), StringComparer.OrdinalIgnoreCase);

    private async Task<DepositViewModel> DescribeAsync(DepositData deposit, CancellationToken cancellationToken)
    {
        var all = await accounts.ListAsync(StoreId, cancellationToken);
        var byKey = ByKey(all);
        var book = await names.GetAsync(StoreId, cancellationToken);
        var candidates = new List<DepositCandidateViewModel>();
        if (!deposit.HasOwner)
        {
            var reservations = await deposits.FindCandidatesAsync(StoreId, deposit, cancellationToken: cancellationToken);
            var known = await invoices.GetManyAsync(reservations.Select(r => r.InvoiceId).ToArray(), cancellationToken);
            foreach (var reservation in reservations)
            {
                if (!known.TryGetValue(reservation.InvoiceId, out var invoice) ||
                    !string.Equals(invoice.StoreId, StoreId, StringComparison.Ordinal) || !Accepts(invoice, deposit.Asset))
                    continue;
                candidates.Add(new DepositCandidateViewModel
                {
                    InvoiceId = invoice.Id,
                    Stage = invoice.Stage,
                    Price = invoice.Price,
                    Currency = invoice.Currency,
                    CreatedAt = invoice.CreatedAt,
                    AskedAt = reservation.From,
                    ExpectedAmount = reservation.ExpectedAmount,
                    NetworkName = book.Network(reservation.NetworkId, reservation.Chain),
                    SameAccount = reservation.AccountKey == deposit.AccountKey
                });
            }
        }
        return new DepositViewModel
        {
            StoreId = StoreId,
            Deposit = DepositRowViewModel.From(deposit, byKey, (await deposits.OutlookAsync([deposit], cancellationToken))[deposit.Id], book),
            Obstacle = deposit.HasOwner ? null : DepositDecisions.WhyNotAssignable(deposit),
            CanRead = Readable(all).Any(a => a.AccountKey == deposit.AccountKey),
            Candidates = candidates
        };
    }
}

/// <summary>How the pages write amounts.</summary>
public static class DepositText
{
    /// <summary>The amount as the exchange gave it, without zeros at the end and without digit grouping.</summary>
    public static string Amount(decimal amount) => Digits.Plain(amount);
}
