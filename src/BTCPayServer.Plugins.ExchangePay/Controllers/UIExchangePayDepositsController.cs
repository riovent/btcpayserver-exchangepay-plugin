using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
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
    DepositService deposits,
    AccountService accounts,
    IAccountHistoryReader reader,
    IInvoiceLookup invoices,
    ExchangePayAssets assets,
    TimeProvider time,
    IStringLocalizer stringLocalizer)
    : ExchangePayStoreController(stringLocalizer)
{
    public const int MaxInvoiceIdLength = 100;

    [HttpGet("deposits")]
    public async Task<IActionResult> Deposits(string? show = null, int skip = 0)
    {
        var list = DepositLists.Normalize(show);
        var cancellationToken = HttpContext.RequestAborted;
        var all = await accounts.ListAsync(StoreId, cancellationToken);
        var byKey = ByKey(all);
        var page = Filter(list) with { Skip = Math.Max(0, skip), Take = DepositsViewModel.PageSize };
        var rows = await deposits.ListAsync(StoreId, page, cancellationToken);
        // Only the two lists of deposits that wait for something say what the server still does about each.
        var outlooks = DepositLists.Waiting(list) ? await deposits.OutlookAsync(rows, cancellationToken) : null;
        return Page("Deposits", new DepositsViewModel
        {
            StoreId = StoreId,
            Show = list,
            Deposits = rows.Select(d => DepositRowViewModel.From(d, byKey, outlooks?[d.Id])).ToList(),
            OpenCount = await deposits.CountAsync(StoreId, Filter(DepositLists.Open), cancellationToken),
            AsideCount = await deposits.CountAsync(StoreId, Filter(DepositLists.Aside), cancellationToken),
            CreditedCount = await deposits.CountAsync(StoreId, Filter(DepositLists.Credited), cancellationToken),
            UnwrittenCount = await deposits.CountAsync(StoreId, Filter(DepositLists.Unwritten), cancellationToken),
            UnfinishedCount = await deposits.CountAsync(StoreId, Filter(DepositLists.Unfinished), cancellationToken),
            Skip = page.Skip,
            LookAccounts = Readable(all).Select(a => new LookAccountViewModel(a.Id, a.Label, a.ExchangeName)).ToList(),
            LookAssets = (await LookAssetsAsync(cancellationToken)).ToList()
        });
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
        var account = Readable(await accounts.ListAsync(StoreId, cancellationToken)).FirstOrDefault(a => a.AccountKey == deposit.AccountKey);
        if (account is null)
        {
            Failure(StringLocalizer["The exchange can't be asked: this store has no account with a working key for this deposit."].Value);
            return back;
        }

        var arrived = deposit.Timestamp < deposit.FirstSeen ? deposit.Timestamp : deposit.FirstSeen;
        var from = arrived - DepositAttributor.ClockSkew - DepositWatcher.HistoryMargin;
        try
        {
            using var deadline = ExchangeDeadline();
            var result = await reader.ReadAsync(new HistoryRead(deposit.AccountKey, from, time.GetUtcNow(), [deposit.Asset]), deadline.Token);
            var now = await deposits.GetAsync(StoreId, depositId, cancellationToken);
            if (now is null)
                return RedirectToAction(nameof(Deposits), new { storeId = StoreId });
            if (now.LastSeen < result.SeenAt)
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
        var result = await deposits.WritePaymentAsync(StoreId, depositId, cancellationToken);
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
    /// to happen; nothing is written until the person confirms on that page.
    /// </summary>
    [HttpPost("deposits/{depositId}/assign")]
    public async Task<IActionResult> Assign(string depositId, string? invoiceId, bool confirmed = false)
    {
        var cancellationToken = HttpContext.RequestAborted;
        if (await deposits.GetAsync(StoreId, depositId, cancellationToken) is not { } deposit)
            return NotFound();
        var back = RedirectToAction(nameof(Deposit), new { storeId = StoreId, depositId });
        if (DepositService.WhyNotAssignable(deposit) is { } obstacle)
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

        var row = DepositRowViewModel.From(deposit, ByKey(await accounts.ListAsync(StoreId, cancellationToken)));
        if (!confirmed)
            return Page("AssignDeposit", new AssignDepositViewModel
            {
                StoreId = StoreId,
                Deposit = row,
                InvoiceId = invoice.Id,
                Stage = invoice.Stage,
                Price = invoice.Price,
                Currency = invoice.Currency,
                CreatedAt = invoice.CreatedAt
            });

        var result = await deposits.AssignDepositAsync(StoreId, depositId, invoice.Id, cancellationToken);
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
        if (!await deposits.SetAsideAsync(StoreId, depositId, aside, cancellationToken))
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
                    NetworkName = NetworkCatalog.DisplayName(reservation.NetworkId, reservation.Chain),
                    SameAccount = reservation.AccountKey == deposit.AccountKey
                });
            }
        }
        return new DepositViewModel
        {
            StoreId = StoreId,
            Deposit = DepositRowViewModel.From(deposit, byKey, (await deposits.OutlookAsync([deposit], cancellationToken))[deposit.Id]),
            Obstacle = deposit.HasOwner ? null : DepositService.WhyNotAssignable(deposit),
            CanRead = Readable(all).Any(a => a.AccountKey == deposit.AccountKey),
            Candidates = candidates
        };
    }
}

/// <summary>How the pages write amounts.</summary>
public static class DepositText
{
    /// <summary>The amount as the exchange gave it, without zeros at the end and without digit grouping.</summary>
    public static string Amount(decimal amount) => amount.ToString("0.############################", CultureInfo.InvariantCulture);
}
