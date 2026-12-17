using System.Globalization;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// The pages for payouts: "Send from an exchange account", the list of a
/// store's payout withdrawals and the page of one, with the person's decisions about it.
/// They need the right to manage the store's payouts and nothing else, so a user who only pays payouts
/// needs no right over the store's settings. Every decision passes the <c>UpdatedAt</c> the page showed and
/// shows a refusal as the service words it.
/// </summary>
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = Policies.CanManagePayouts)]
public sealed class UIExchangePayPayoutsController(
    PayoutPages pages,
    PayoutWithdrawals withdrawals,
    IStringLocalizer stringLocalizer)
    : ExchangePayPageController(stringLocalizer)
{
    public const string NoAnswerText = "The exchange did not answer in time. Nothing was decided. Try again.";
    public const string NoBalanceText = "The exchange did not answer in time, so the balance could not be read. Nothing was decided. Try again.";
    public const string SendTimedOutText =
        "An exchange did not answer in time. A payout that shows a withdrawal below was written; nothing was written for the others.";
    public const string NeedsWordText =
        "The exchange cannot look this withdrawal up by that id. Say below that it happened as the exchange's website shows it.";
    public const string PageTimedOutText = "An exchange did not answer in time, so the figures could not be read. Load the page again.";

    // ---- Send from an exchange account ----------------------------------------------------------------

    [HttpGet("payouts/send")]
    public async Task<IActionResult> Send([FromQuery] string[]? payoutIds)
    {
        try
        {
            using var deadline = ExchangeDeadline();
            return Page("PayoutSend", await pages.ReadSendAsync(StoreId, payoutIds, patience: AccountPatience, cancellationToken: deadline.Token));
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            ModelState.AddModelError(string.Empty, StringLocalizer[PageTimedOutText].Value);
            return Page("PayoutSend", new PayoutSendViewModel { StoreId = StoreId });
        }
    }

    /// <summary>
    /// The press on "Send": every payout the form carries is written with what the person saw for it. A
    /// payout whose figures changed, or that cannot be sent any more, is written for nothing and shown again
    /// with the reason; the others go on.
    /// </summary>
    [HttpPost("payouts/send")]
    public async Task<IActionResult> SendPayouts(PayoutSendInput? input)
    {
        if (UserId is not { } user)
            return Forbid();
        var items = (input?.Payouts ?? []).Where(p => !string.IsNullOrWhiteSpace(p.PayoutId))
            .DistinctBy(p => p.PayoutId, StringComparer.Ordinal).Take(PayoutPages.MaxPayouts).ToList();
        if (items.Count == 0)
            return RedirectToAction(nameof(Withdrawals), new { storeId = StoreId });

        var started = new List<(string PayoutId, string RowId, PayoutPlan Plan)>();
        var notes = new Dictionary<string, string>(StringComparer.Ordinal);
        var timedOut = false;
        try
        {
            using var deadline = ExchangeDeadline();
            // What the press reads at an exchange account is read once, not once for every payout it pays.
            var reads = new PayoutReads();
            foreach (var item in items)
            {
                var offer = item.Offers.FirstOrDefault(o => o.AccountId is { Length: > 0 } && o.AccountId == item.AccountId);
                if (offer is null)
                {
                    notes[item.PayoutId!] = PayoutPages.ChooseAccountText;
                    continue;
                }
                if (Figure(item.Amount) is not { } amount || Figure(offer.Fee) is not { } fee || Figure(offer.Total) is not { } total)
                {
                    notes[item.PayoutId!] = PayoutPages.ChangedText;
                    continue;
                }
                var result = await withdrawals.StartAsync(new PayoutSendRequest
                {
                    StoreId = StoreId,
                    PayoutId = item.PayoutId!,
                    UserId = user,
                    AccountId = offer.AccountId!,
                    Amount = amount,
                    Destination = item.Destination ?? "",
                    Fee = fee,
                    Total = total,
                    LookedAtHistory = item.LookedAtHistory
                }, reads, deadline.Token);
                switch (result.Outcome)
                {
                    case PayoutStartOutcome.Started:
                        started.Add((item.PayoutId!, result.RowId!, result.Plan!));
                        break;
                    case PayoutStartOutcome.Changed:
                        notes[item.PayoutId!] = PayoutPages.ChangedText;
                        break;
                    default:
                        notes[item.PayoutId!] = result.Refusal!;
                        break;
                }
            }
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            timedOut = true;
        }

        if (timedOut)
        {
            // What was written shows its withdrawal on the page; the rest is offered again, read anew.
            Failure(StringLocalizer[SendTimedOutText].Value);
            return RedirectToAction(nameof(Send), new { storeId = StoreId, payoutIds = items.Select(i => i.PayoutId).ToArray() });
        }
        if (notes.Count == 0)
        {
            Success(started.Count == 1
                ? StringLocalizer["The withdrawal is written and is sent now."].Value
                : StringLocalizer["{0} withdrawals are written. They are sent one after the other.", started.Count].Value);
            return started.Count == 1 ? BackToWithdrawal(started[0].RowId) : RedirectToAction(nameof(Withdrawals), new { storeId = StoreId });
        }

        // Something was not written: the page again, for those payouts only, with what each press came to.
        var chosen = items.Where(i => i.AccountId is { Length: > 0 }).ToDictionary(i => i.PayoutId!, i => i.AccountId!, StringComparer.Ordinal);
        var looked = items.Where(i => i.LookedAtHistory).Select(i => i.PayoutId!).ToHashSet(StringComparer.Ordinal);
        PayoutSendViewModel model;
        try
        {
            using var deadline = ExchangeDeadline();
            model = await pages.ReadSendAsync(StoreId, notes.Keys, chosen, looked, notes, AccountPatience, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            Failure(StringLocalizer[SendTimedOutText].Value);
            return RedirectToAction(nameof(Send), new { storeId = StoreId, payoutIds = items.Select(i => i.PayoutId).ToArray() });
        }
        model.Started.AddRange(started.Select(s => new PayoutStartedViewModel
        {
            RowId = s.RowId,
            Asset = s.Plan.Asset,
            Amount = s.Plan.PayoutAmount,
            AccountLabel = model.Payouts.SelectMany(p => p.Offers).FirstOrDefault(o => o.AccountId == s.Plan.AccountId)?.AccountLabel ?? s.Plan.ExchangeName
        }));
        ModelState.Clear();
        return Page("PayoutSend", model);
    }

    // ---- The withdrawals ------------------------------------------------------------------------------

    /// <summary>
    /// The list. What narrows the ended withdrawals and which page is shown comes in the address, so that
    /// a link, the browser's "back" and the page loading itself again show the same list. None of it is needed.
    /// </summary>
    [HttpGet("payouts/withdrawals")]
    public async Task<IActionResult> Withdrawals(string? state = null, string? asset = null, string? payout = null,
        string? from = null, string? to = null, string? tz = null, string? show = null, int skip = 0, int count = 0) =>
        Page("PayoutWithdrawals", await pages.ReadListAsync(StoreId, new PayoutListQuery(state, asset, payout, from, to, tz, show, skip, count),
            HttpContext.RequestAborted));

    [HttpGet("payouts/withdrawals/{rowId}")]
    public async Task<IActionResult> Withdrawal(string rowId) =>
        await pages.ReadWithdrawalAsync(StoreId, rowId, HttpContext.RequestAborted) is { } model
            ? Page("PayoutWithdrawal", model)
            : NotFound();

    // ---- The decisions --------------------------------------------------------------------------------

    [HttpPost("payouts/withdrawals/{rowId}/take-back")]
    public async Task<IActionResult> TakeBack(string rowId, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        Report(await withdrawals.TakeBackByPersonAsync(StoreId, user, rowId, note, HttpContext.RequestAborted),
            "The withdrawal is taken back. Nothing was sent.");
        return BackToWithdrawal(rowId);
    }

    [HttpPost("payouts/withdrawals/{rowId}/happened")]
    public async Task<IActionResult> Happened(string rowId, long seen, string? externalId, bool differenceSeen, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        DecisionOutcome outcome;
        try
        {
            using var deadline = ExchangeDeadline();
            outcome = await withdrawals.HappenedAsync(StoreId, user, rowId, Seen(seen), externalId ?? "", differenceSeen, note, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            Failure(StringLocalizer[NoAnswerText].Value);
            return BackToWithdrawal(rowId);
        }
        if (outcome.NeedsWord)
            return await FollowUpAsync(rowId, NeedsWordText, _ => new PayoutFollowUpViewModel
            {
                Seen = seen, NeedsWord = true, ExternalId = externalId?.Trim()
            });
        // The exchange lists the id for a withdrawal that differs from this one: shown, and decided with a box.
        if (outcome.NeedsDifferenceBox && !differenceSeen)
            return await FollowUpAsync(rowId, outcome.Refusal!, _ => new PayoutFollowUpViewModel
            {
                Seen = seen, NeedsDifferenceBox = true, ExternalId = externalId?.Trim(), Note = note
            });
        Report(outcome, "The withdrawal is settled as the exchange shows it.");
        return BackToWithdrawal(rowId);
    }

    [HttpPost("payouts/withdrawals/{rowId}/happened-by-word")]
    public async Task<IActionResult> HappenedByWord(string rowId, long seen, string? externalId, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        DecisionOutcome outcome;
        try
        {
            using var deadline = ExchangeDeadline();
            outcome = await withdrawals.HappenedByWordAsync(StoreId, user, rowId, Seen(seen), externalId ?? "", note, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            Failure(StringLocalizer[NoAnswerText].Value);
            return BackToWithdrawal(rowId);
        }
        Report(outcome, "The withdrawal is settled as sent, on your word.");
        return BackToWithdrawal(rowId);
    }

    [HttpPost("payouts/withdrawals/{rowId}/left")]
    public async Task<IActionResult> Left(string rowId, long seen, string? left, bool balanceLowerSeen, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        if (Figure(left) is not { } amount)
        {
            Failure(StringLocalizer["Enter how much left the account, with a point for decimals."].Value);
            return BackToWithdrawal(rowId);
        }
        DecisionOutcome outcome;
        try
        {
            using var deadline = ExchangeDeadline();
            outcome = await withdrawals.LeftAsync(StoreId, user, rowId, Seen(seen), amount, balanceLowerSeen, note, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            Failure(StringLocalizer[NoBalanceText].Value);
            return BackToWithdrawal(rowId);
        }
        // Nothing left the account: that is "did not happen" or "failed at the exchange", with its balance check.
        if (outcome.NeedsBalanceBox && !balanceLowerSeen)
            return await FollowUpAsync(rowId, outcome.Refusal!, model => new PayoutFollowUpViewModel
            {
                Seen = seen, NeedsBalanceBox = true, FailedAtExchange = model.State != PayoutWithdrawalState.Unknown,
                BalanceBefore = outcome.BalanceBefore, BalanceNow = outcome.BalanceNow, CreditedSince = outcome.CreditedSince,
                DepositsUncounted = outcome.DepositsUncounted
            });
        Report(outcome, amount == 0m
            ? "The withdrawal is settled as one from which nothing left the account."
            : "The withdrawal is settled with the amount you gave.");
        return BackToWithdrawal(rowId);
    }

    [HttpPost("payouts/withdrawals/{rowId}/not-happened")]
    public Task<IActionResult> DidNotHappen(string rowId, long seen, bool balanceLowerSeen, string? note) =>
        WentNowhereAsync(rowId, seen, balanceLowerSeen, failedAtExchange: false, (user, token) =>
            withdrawals.DidNotHappenAsync(StoreId, user, rowId, Seen(seen), balanceLowerSeen, note, token));

    [HttpPost("payouts/withdrawals/{rowId}/failed-at-exchange")]
    public Task<IActionResult> FailedAtExchange(string rowId, long seen, bool balanceLowerSeen, string? note) =>
        WentNowhereAsync(rowId, seen, balanceLowerSeen, failedAtExchange: true, (user, token) =>
            withdrawals.FailedAtExchangeAsync(StoreId, user, rowId, Seen(seen), balanceLowerSeen, note, token));

    [HttpPost("payouts/withdrawals/{rowId}/noted")]
    public async Task<IActionResult> Noted(string rowId, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        Report(await withdrawals.NotedAsync(StoreId, user, rowId, note, HttpContext.RequestAborted), "Noted.");
        return BackToWithdrawal(rowId);
    }

    private async Task<IActionResult> WentNowhereAsync(string rowId, long seen, bool balanceLowerSeen, bool failedAtExchange,
        Func<string, CancellationToken, Task<DecisionOutcome>> decide)
    {
        if (UserId is not { } user)
            return Forbid();
        DecisionOutcome outcome;
        try
        {
            using var deadline = ExchangeDeadline();
            outcome = await decide(user, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            Failure(StringLocalizer[NoBalanceText].Value);
            return BackToWithdrawal(rowId);
        }
        if (outcome.NeedsBalanceBox && !balanceLowerSeen)
            return await FollowUpAsync(rowId, outcome.Refusal!, _ => new PayoutFollowUpViewModel
            {
                Seen = seen, NeedsBalanceBox = true, FailedAtExchange = failedAtExchange,
                BalanceBefore = outcome.BalanceBefore, BalanceNow = outcome.BalanceNow, CreditedSince = outcome.CreditedSince,
                DepositsUncounted = outcome.DepositsUncounted
            });
        Report(outcome, failedAtExchange
            ? "The withdrawal is settled as failed at the exchange. Nothing left the account for it."
            : "The withdrawal is settled as not sent.");
        return BackToWithdrawal(rowId);
    }

    // ---- Helpers --------------------------------------------------------------------------------------

    /// <summary>A figure as a form carries it: digits with a point, whatever the language of the page.</summary>
    private static decimal? Figure(string? text) =>
        decimal.TryParse(text?.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>The withdrawal's page again, with the second form a decision asked for and its sentence above it.</summary>
    private async Task<IActionResult> FollowUpAsync(string rowId, string sentence, Func<PayoutWithdrawalViewModel, PayoutFollowUpViewModel> followUp)
    {
        if (await pages.ReadWithdrawalAsync(StoreId, rowId, HttpContext.RequestAborted) is not { } model)
            return NotFound();
        model.FollowUp = followUp(model);
        ModelState.AddModelError(string.Empty, StringLocalizer[sentence].Value);
        return Page("PayoutWithdrawal", model);
    }

    private IActionResult BackToWithdrawal(string rowId) => RedirectToAction(nameof(Withdrawal), new { storeId = StoreId, rowId });
}
