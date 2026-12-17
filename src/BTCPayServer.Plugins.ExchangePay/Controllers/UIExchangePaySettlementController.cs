using System.Globalization;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// The page "Settlement" and the page of one run, with the person's decisions and the pauses. Every decision passes the <c>UpdatedAt</c> the page showed,
/// so a row that changed meanwhile is refused with a sentence that says so, and shows a refusal as the
/// service words it. Only users who may change the store's settings reach these pages, the page that
/// only shows included.
/// </summary>
public sealed class UIExchangePaySettlementController(
    SettlementOverview overview,
    SettlementDecisions decisions,
    SettlementLedger ledger,
    IStringLocalizer stringLocalizer)
    : ExchangePayStoreController(stringLocalizer)
{
    /// <summary>
    /// The page. What narrows each of its lists and which page of each is shown comes in the address, so
    /// that a link, the browser's "back" and a reload show the same lists again. None of it is needed. The
    /// ended runs have the plain names; the pools, the addresses and the open runs have names of their own
    /// (<see cref="SettlementListNames"/>).
    /// </summary>
    [HttpGet("settlement")]
    public async Task<IActionResult> Settlement(string? account = null, string? kind = null, string? state = null,
        string? from = null, string? to = null, string? tz = null, int skip = 0, int count = 0,
        string? poolAccount = null, string? poolAsset = null, string? poolShow = null, int poolSkip = 0, int poolCount = 0,
        string? destAsset = null, string? destShow = null, int destSkip = 0, int destCount = 0,
        string? openState = null, int openSkip = 0, int openCount = 0) =>
        Page("Settlement", await overview.ReadPageAsync(StoreId, new RunListQuery(account, kind, state, from, to, tz, skip, count),
            new SettlementListsQuery(poolAccount, poolAsset, poolShow, poolSkip, poolCount, destAsset, destShow, destSkip, destCount,
                openState, openSkip, openCount),
            HttpContext.RequestAborted));

    [HttpGet("settlement/runs/{runId}")]
    public async Task<IActionResult> Run(string runId) =>
        await overview.ReadRunAsync(StoreId, runId, HttpContext.RequestAborted) is { } model
            ? Page("SettlementRun", model)
            : NotFound();

    // ---- The store ------------------------------------------------------------------------------------

    [HttpPost("settlement/settle-now")]
    public Task<IActionResult> SettleNow(string? note) =>
        DecideAsync(user => decisions.SettleNowAsync(StoreId, user, note, HttpContext.RequestAborted),
            "Every pool with something to settle is planned now.");

    [HttpPost("settlement/pause")]
    public Task<IActionResult> Pause(string? note) =>
        DecideAsync(user => decisions.PauseAsync(StoreId, user, note, HttpContext.RequestAborted),
            "Settlement is paused for this store. Requests that are already out are still followed and booked.");

    [HttpPost("settlement/resume")]
    public Task<IActionResult> Resume(string? note) =>
        DecideAsync(user => decisions.ResumeAsync(StoreId, user, note, HttpContext.RequestAborted), "Settlement goes on.");

    /// <summary>
    /// Asks first. A new ledger brings every pool of the store to zero and cannot be taken back, so it is
    /// reached only from the pause it ends and only by a second step: the dialog with a word to type where
    /// the page's script runs, this page where it does not.
    /// </summary>
    [HttpGet("settlement/pauses/{pauseId}/new-ledger")]
    public async Task<IActionResult> NewLedger(string pauseId) =>
        await ledger.EndsWithNewLedgerAsync(StoreId, pauseId, HttpContext.RequestAborted)
            ? View("Confirm", new ConfirmModel(
                StringLocalizer[SettlementPageViewModel.NewLedgerTitle].Value,
                StringLocalizer[SettlementPageViewModel.NewLedgerQuestion].Value,
                StringLocalizer[SettlementPageViewModel.NewLedgerWord].Value))
            : NotFound();

    [HttpPost("settlement/pauses/{pauseId}/new-ledger")]
    public async Task<IActionResult> NewLedgerPost(string pauseId, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        if (await ledger.ResetLedgerAsync(StoreId, user, pauseId, note, HttpContext.RequestAborted) is { } refusal)
            Failure(StringLocalizer[refusal].Value);
        else
            Success(StringLocalizer["A new ledger was started. Payments credited from now on are settled; payments credited before stay as they are."].Value);
        return BackToPage();
    }

    // ---- Pauses ---------------------------------------------------------------------------------------

    [HttpPost("settlement/pauses/{pauseId}/lift")]
    public async Task<IActionResult> LiftPause(string pauseId, bool looked, bool sameAccount, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        DecisionOutcome outcome;
        try
        {
            using var deadline = ExchangeDeadline();
            outcome = await decisions.LiftPauseAsync(StoreId, user, pauseId, looked, sameAccount, note, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            Failure(StringLocalizer["The exchange did not answer in time, so the balance could not be checked. The pause stays. Try again."].Value);
            return BackToPage();
        }
        Report(outcome, "The pause is lifted.");
        return BackToPage();
    }

    // ---- Pools ----------------------------------------------------------------------------------------

    [HttpPost("settlement/pools/{poolId}/retry")]
    public Task<IActionResult> RetryPool(string poolId, long seen, string? note) =>
        DecideAsync(user => decisions.RetryPoolAsync(StoreId, user, poolId, Seen(seen), note, HttpContext.RequestAborted),
            "The pool is planned again.");

    [HttpPost("settlement/pools/{poolId}/write-off")]
    public Task<IActionResult> WriteOff(string poolId, long seen, string? note) =>
        DecideAsync(user => decisions.ShortfallWriteOffAsync(StoreId, user, poolId, Seen(seen), note, HttpContext.RequestAborted),
            "What was missing is written off. The next payments are settled in full.");

    [HttpPost("settlement/pools/{poolId}/take-out")]
    public Task<IActionResult> TakeOut(string poolId, long seen, string? amount, string? note)
    {
        if (!decimal.TryParse(amount?.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            Failure(StringLocalizer["Enter the amount to take out, with a point for decimals."].Value);
            return Task.FromResult(BackToPage());
        }
        return DecideAsync(user => decisions.TakeOutOfPoolAsync(StoreId, user, poolId, value, Seen(seen), note, HttpContext.RequestAborted),
            "The amount was taken out of the pool. It is no longer settled.");
    }

    // ---- Transfers to the main account ---------------------------------------------------------------

    [HttpPost("settlement/destinations/{destinationId}/confirm")]
    public Task<IActionResult> ConfirmDestination(string destinationId, string? proofAmount, string? note)
    {
        decimal? amount = null;
        if (!string.IsNullOrWhiteSpace(proofAmount))
        {
            if (!decimal.TryParse(proofAmount.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
            {
                Failure(StringLocalizer["Enter the amount of the proof transfer, with a point for decimals."].Value);
                return Task.FromResult(BackToPage());
            }
            amount = value;
        }
        return DecideAsync(user => decisions.ConfirmDestinationAsync(StoreId, user, destinationId, amount, note, HttpContext.RequestAborted),
            "The address is confirmed. The first transfer to it is the small proof transfer.");
    }

    [HttpPost("settlement/destinations/{destinationId}/replace")]
    public async Task<IActionResult> ReplaceDestination(string destinationId, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        DecisionOutcome outcome;
        try
        {
            using var deadline = ExchangeDeadline();
            outcome = await decisions.ReplaceDestinationAsync(StoreId, user, destinationId, note, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            Failure(StringLocalizer["The exchange did not answer in time, so the address could not be read. Nothing was changed. Try again."].Value);
            return BackToPage();
        }
        Report(outcome, "The main account's address was read again. Compare it with the exchange's website, then confirm it.");
        return BackToPage();
    }

    [HttpPost("settlement/runs/{runId}/approve")]
    public Task<IActionResult> ApproveForward(string runId, long seen, string? from, string? note) =>
        DecideAsync(user => decisions.ApproveForwardAsync(StoreId, user, runId, Seen(seen), note, HttpContext.RequestAborted),
            "The transfer is approved.", from == "run" ? runId : null);

    [HttpPost("settlement/runs/{runId}/decline")]
    public Task<IActionResult> DeclineForward(string runId, long seen, string? from, string? note) =>
        DecideAsync(user => decisions.DeclineForwardAsync(StoreId, user, runId, Seen(seen), note, HttpContext.RequestAborted),
            "The transfer is declined. What was reserved is back in the pool.", from == "run" ? runId : null);

    [HttpPost("settlement/runs/{runId}/arrived")]
    public Task<IActionResult> ConfirmArrival(string runId, long seen, string? from, string? note) =>
        DecideAsync(user => decisions.ConfirmArrivalAsync(StoreId, user, runId, Seen(seen), note, HttpContext.RequestAborted),
            "The transfer is marked as arrived at the main account.", from == "run" ? runId : null);

    [HttpPost("settlement/runs/{runId}/steps/{stepId}/left")]
    public async Task<IActionResult> WithdrawalLeft(string runId, string stepId, long seen, string? left, bool balanceLowerSeen, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        if (!decimal.TryParse(left?.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
        {
            Failure(StringLocalizer["Enter how much left the account, with a point for decimals."].Value);
            return BackToRun(runId);
        }
        DecisionOutcome outcome;
        try
        {
            using var deadline = ExchangeDeadline();
            outcome = await decisions.WithdrawalLeftAsync(StoreId, user, stepId, Seen(seen), amount, balanceLowerSeen, note, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            Failure(StringLocalizer["The exchange did not answer in time, so the balance could not be read. Nothing was decided. Try again."].Value);
            return BackToRun(runId);
        }
        // Nothing left the account: that is "failed at the exchange", with its balance check.
        if (outcome.NeedsBalanceBox && !balanceLowerSeen)
            return await FollowUpAsync(runId, outcome.Refusal!, _ => new StepFollowUpViewModel
            {
                StepId = stepId, Seen = seen, NeedsBalanceBox = true, FailedAtExchange = true,
                BalanceBefore = outcome.BalanceBefore, BalanceNow = outcome.BalanceNow, CreditedSince = outcome.CreditedSince,
                DepositsUncounted = outcome.DepositsUncounted
            });
        Report(outcome, amount == 0m
            ? "The withdrawal is settled as failed at the exchange."
            : "The withdrawal is settled with the amount you gave.");
        return BackToRun(runId);
    }

    // ---- A run ----------------------------------------------------------------------------------------

    [HttpPost("settlement/runs/{runId}/retry-transfer-back")]
    public Task<IActionResult> RetryTransferBack(string runId, long seen, string? note) =>
        DecideAsync(user => decisions.RetryTransferBackAsync(StoreId, user, runId, Seen(seen), note, HttpContext.RequestAborted),
            "The transfer back is planned again.", runId);

    [HttpPost("settlement/runs/{runId}/moved-by-hand")]
    public Task<IActionResult> MovedByHand(string runId, long seen, string? note) =>
        DecideAsync(user => decisions.MovedByHandAsync(StoreId, user, runId, Seen(seen), note, HttpContext.RequestAborted),
            "The run goes on as if the transfer back were done.", runId);

    [HttpPost("settlement/runs/{runId}/steps/{stepId}/happened")]
    public async Task<IActionResult> StepHappened(string runId, string stepId, long seen, string? externalId, bool differenceSeen, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        DecisionOutcome outcome;
        try
        {
            using var deadline = ExchangeDeadline();
            outcome = await decisions.StepHappenedAsync(StoreId, user, stepId, Seen(seen), externalId ?? "", differenceSeen, note, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            Failure(StringLocalizer["The exchange did not answer in time. Nothing was decided. Try again."].Value);
            return BackToRun(runId);
        }
        if (outcome.NeedsWord)
            return await FollowUpAsync(runId, outcome.Refusal!, model => new StepFollowUpViewModel
            {
                StepId = stepId, Seen = seen, NeedsWord = true, ExternalId = externalId?.Trim(),
                IsSale = model.Steps.FirstOrDefault(s => s.Id == stepId)?.Kind == Data.SettlementStepKind.Sell
            });
        // The exchange lists the id for a withdrawal that differs from this one: shown, and decided with a box.
        if (outcome.NeedsDifferenceBox && !differenceSeen)
            return await FollowUpAsync(runId, outcome.Refusal!, _ => new StepFollowUpViewModel
            {
                StepId = stepId, Seen = seen, NeedsDifferenceBox = true, ExternalId = externalId?.Trim(), Note = note
            });
        Report(outcome, "The request is settled as it happened.");
        return BackToRun(runId);
    }

    [HttpPost("settlement/runs/{runId}/steps/{stepId}/happened-by-word")]
    public async Task<IActionResult> StepHappenedByWord(string runId, string stepId, long seen, string? externalId, string? sold,
        string? received, string? fee, string? feeAsset, string? note)
    {
        if (UserId is not { } user)
            return Forbid();
        decimal? Read(string? text) =>
            string.IsNullOrWhiteSpace(text) ? 0m :
            decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : null;
        var (s, r, f) = (Read(sold), Read(received), Read(fee));
        if (s is null || r is null || f is null)
        {
            Failure(StringLocalizer["Enter the figures as numbers, with a point for decimals."].Value);
            return BackToRun(runId);
        }
        DecisionOutcome outcome;
        try
        {
            using var deadline = ExchangeDeadline();
            outcome = await decisions.StepHappenedByWordAsync(StoreId, user, stepId, Seen(seen), externalId ?? "",
                new GivenFigures(s.Value, r.Value, f.Value, feeAsset), note, deadline.Token);
        }
        catch (OperationCanceledException ex) when (TimedOut(ex))
        {
            Failure(StringLocalizer["The exchange did not answer in time. Nothing was decided. Try again."].Value);
            return BackToRun(runId);
        }
        Report(outcome, "The request is settled with the figures you gave.");
        return BackToRun(runId);
    }

    [HttpPost("settlement/runs/{runId}/steps/{stepId}/close-sale")]
    public Task<IActionResult> CloseSale(string runId, string stepId, long seen, string? note) =>
        DecideAsync(user => decisions.CloseOpenSaleAsync(StoreId, user, stepId, Seen(seen), note, HttpContext.RequestAborted),
            "The order is closed as it was last seen.", runId);

    [HttpPost("settlement/runs/{runId}/steps/{stepId}/not-happened")]
    public Task<IActionResult> StepDidNotHappen(string runId, string stepId, long seen, bool balanceLowerSeen, string? note) =>
        WentNowhereAsync(runId, stepId, seen, balanceLowerSeen, failedAtExchange: false, (user, token) =>
            decisions.StepDidNotHappenAsync(StoreId, user, stepId, Seen(seen), balanceLowerSeen, note, token));

    [HttpPost("settlement/runs/{runId}/steps/{stepId}/failed-at-exchange")]
    public Task<IActionResult> StepFailedAtExchange(string runId, string stepId, long seen, bool balanceLowerSeen, string? note) =>
        WentNowhereAsync(runId, stepId, seen, balanceLowerSeen, failedAtExchange: true, (user, token) =>
            decisions.StepFailedAtExchangeAsync(StoreId, user, stepId, Seen(seen), balanceLowerSeen, note, token));

    private async Task<IActionResult> WentNowhereAsync(string runId, string stepId, long seen, bool balanceLowerSeen, bool failedAtExchange,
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
            Failure(StringLocalizer["The exchange did not answer in time, so the balance could not be read. Nothing was decided. Try again."].Value);
            return BackToRun(runId);
        }
        if (outcome.NeedsBalanceBox && !balanceLowerSeen)
            return await FollowUpAsync(runId, outcome.Refusal!, _ => new StepFollowUpViewModel
            {
                StepId = stepId, Seen = seen, NeedsBalanceBox = true, FailedAtExchange = failedAtExchange,
                BalanceBefore = outcome.BalanceBefore, BalanceNow = outcome.BalanceNow, CreditedSince = outcome.CreditedSince,
                DepositsUncounted = outcome.DepositsUncounted
            });
        Report(outcome, failedAtExchange ? "The request is settled as failed at the exchange." : "The request is settled as not sent.");
        return BackToRun(runId);
    }

    // ---- Helpers --------------------------------------------------------------------------------------

    private async Task<IActionResult> DecideAsync(Func<string, Task<DecisionOutcome>> decide, string done, string? runId = null)
    {
        if (UserId is not { } user)
            return Forbid();
        Report(await decide(user), done);
        return runId is null ? BackToPage() : BackToRun(runId);
    }

    /// <summary>The run's page again, with the second form a decision asked for and its sentence above it.</summary>
    private async Task<IActionResult> FollowUpAsync(string runId, string sentence, Func<SettlementRunViewModel, StepFollowUpViewModel> followUp)
    {
        if (await overview.ReadRunAsync(StoreId, runId, HttpContext.RequestAborted) is not { } model)
            return NotFound();
        model.FollowUp = followUp(model);
        ModelState.AddModelError(string.Empty, StringLocalizer[sentence].Value);
        return Page("SettlementRun", model);
    }

    private IActionResult BackToPage() => RedirectToAction(nameof(Settlement), new { storeId = StoreId });

    private IActionResult BackToRun(string runId) => RedirectToAction(nameof(Run), new { storeId = StoreId, runId });
}
