using System.Globalization;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What the exchange says of a withdrawal that completed, held against what the payout was confirmed
/// with: the amount it lists, and the fee it took. An amount the request does not explain is shown to a
/// person, because the recipient may have received something else than the payout. A fee on top above
/// the confirmed one took more from the account than was confirmed: it is shown, and the pool pays it as
/// far as it can.
/// </summary>
public sealed partial class PayoutWithdrawalTests
{
    private static decimal? Number(string? text) => text is null ? null : decimal.Parse(text, CultureInfo.InvariantCulture);

    /// <summary>A completed withdrawal of a payout of 25 with a confirmed fee of 1, as its row says it.</summary>
    private static PayoutWithdrawalData CompletedRow(PayoutFeeMode mode, decimal? fee = null, decimal? listed = null) => new()
    {
        Id = "w", State = PayoutWithdrawalState.Completed, FeeMode = mode, Asset = "USDT", PayoutAmount = 25m,
        RequestAmount = mode == PayoutFeeMode.OnTop ? 25m : 26m, ConfirmedFee = 1m, Fee = fee, ReportedAmount = listed
    };

    private static string AmountText(decimal listed, decimal named, decimal withFee) =>
        $"The exchange lists this withdrawal with an amount of {Digits.Plain(listed)} USDT. That is neither the {Digits.Plain(named)} USDT the request named " +
        $"nor the {Digits.Plain(withFee)} USDT that amount makes with the fee. Look at the withdrawal at the exchange: the recipient may not have received " +
        "the payout's 25 USDT.";

    private const string FeeAbove25 =
        "The exchange took a fee of 2.5 USDT on top of the amount, not the 1 USDT that were confirmed. The recipient received the amount, " +
        "and 1.5 USDT more left the account than this payout was confirmed with.";

    /// <summary>The exchange moves a withdrawal on, and the worker looks it up.</summary>
    private async Task ReportAsync(Setup setup, PayoutWithdrawalData row, Action<FakeMoneyRequest> change, TimeSpan? after = null)
    {
        setup.Money.Change(row.ClientId, change);
        await AgeAsync(after ?? TimeSpan.FromMinutes(1));
        await PassAsync(setup);
    }

    private async Task<PayoutWithdrawalData> AcceptedAsync(Setup setup, string payoutId = "p1")
    {
        var started = await StartAsync(setup, payoutId, 25m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        return row;
    }

    // ---- The rule ------------------------------------------------------------------------------

    [Theory]
    // The fee comes on top: the request names the payout's amount, and amount and fee leave the account.
    [InlineData("OnTop", null, "25", true)]
    [InlineData("OnTop", null, "26", true)]
    [InlineData("OnTop", "1", "26", true)]
    [InlineData("OnTop", "2", "27", true)]
    [InlineData("OnTop", "0.4", "25.4", true)]
    [InlineData("OnTop", "0.4", "25", true)]
    [InlineData("OnTop", "2", "26", false)]
    [InlineData("OnTop", "0.4", "26", false)]
    [InlineData("OnTop", null, "24", false)]
    [InlineData("OnTop", null, "25.01", false)]
    [InlineData("OnTop", null, "24.99", false)]
    [InlineData("OnTop", null, "26.01", false)]
    [InlineData("OnTop", null, "0", false)]
    [InlineData("OnTop", null, "250", false)]
    // The fee comes out of the amount: the request names amount and fee, and the recipient gets the rest.
    [InlineData("FromAmount", null, "26", true)]
    [InlineData("FromAmount", null, "25", true)]
    [InlineData("FromAmount", "1", "25", true)]
    [InlineData("FromAmount", "1.5", "24.5", true)]
    [InlineData("FromAmount", "1.5", "26", true)]
    [InlineData("FromAmount", "1.5", "25", false)]
    [InlineData("FromAmount", "1", "24", false)]
    [InlineData("FromAmount", null, "27", false)]
    [InlineData("FromAmount", null, "25.99", false)]
    [InlineData("FromAmount", null, "0", false)]
    public void A_listed_amount_fits_when_it_is_the_amount_of_the_request_or_that_amount_with_the_fee(string mode, string? fee, string listed, bool fits)
    {
        var row = CompletedRow(Enum.Parse<PayoutFeeMode>(mode), Number(fee), Number(listed));

        Assert.Equal(fits, PayoutWithdrawals.ListedAmountFits(row, row.ReportedAmount!.Value));
        // The fee is told by its own rule; the amount adds its sentence exactly when it does not fit.
        var said = PayoutWithdrawals.Difference(row, "OKX");
        Assert.Equal(!fits, said?.StartsWith("The exchange lists this withdrawal with an amount of", StringComparison.Ordinal) ?? false);
        if (fits && (row.Fee is null || row.Fee == row.ConfirmedFee || (row.FeeMode == PayoutFeeMode.OnTop && row.Fee < row.ConfirmedFee)))
            Assert.Null(said);
    }

    [Fact]
    public void An_amount_the_request_does_not_explain_is_told_with_its_figures_until_it_is_noted()
    {
        var onTop = CompletedRow(PayoutFeeMode.OnTop, listed: 20m);
        Assert.Equal(26m, PayoutWithdrawals.WithFee(onTop));
        Assert.Equal(AmountText(20m, 25m, 26m), PayoutWithdrawals.Difference(onTop, "OKX"));
        Assert.True(PayoutWithdrawals.NoteOpen(onTop));
        Assert.True(PayoutWithdrawals.NeedsPerson(onTop, DateTimeOffset.UtcNow));

        var fromAmount = CompletedRow(PayoutFeeMode.FromAmount, listed: 20m);
        Assert.Equal(25m, PayoutWithdrawals.WithFee(fromAmount));
        Assert.Equal(AmountText(20m, 26m, 25m), PayoutWithdrawals.Difference(fromAmount, "WhiteBIT"));
        // The fee the exchange reports is the one the amount is held against.
        fromAmount.Fee = 1m;
        fromAmount.ReportedAmount = 24.5m;
        Assert.Equal(AmountText(24.5m, 26m, 25m), PayoutWithdrawals.Difference(fromAmount, "WhiteBIT"));

        // Noted, it needs nobody any more, and is still told on its page.
        onTop.NotedAt = DateTimeOffset.UtcNow;
        Assert.False(PayoutWithdrawals.NoteOpen(onTop));
        Assert.False(PayoutWithdrawals.NeedsPerson(onTop, DateTimeOffset.UtcNow));
        Assert.Equal(AmountText(20m, 25m, 26m), PayoutWithdrawals.Difference(onTop, "OKX"));

        // An exchange that lists no amount, and a withdrawal that has not completed, say nothing.
        Assert.Null(PayoutWithdrawals.Difference(CompletedRow(PayoutFeeMode.OnTop), "OKX"));
        var open = CompletedRow(PayoutFeeMode.OnTop, listed: 20m);
        foreach (var state in Enum.GetValues<PayoutWithdrawalState>().Where(s => s is not (PayoutWithdrawalState.Completed or PayoutWithdrawalState.Duplicate)))
        {
            open.State = state;
            Assert.Null(PayoutWithdrawals.Difference(open, "OKX"));
        }
    }

    [Fact]
    public void A_fee_on_top_above_the_confirmed_one_is_told_and_a_lower_one_is_not()
    {
        var row = CompletedRow(PayoutFeeMode.OnTop, fee: 2.5m);
        Assert.Equal(1.5m, PayoutWithdrawals.FeeAbove(row));
        Assert.Equal(FeeAbove25, PayoutWithdrawals.Difference(row, "OKX"));
        Assert.True(PayoutWithdrawals.NoteOpen(row));
        // What was confirmed to leave, and the most that can have left now that the exchange named its fee.
        Assert.Equal((26m, 27.5m), (PayoutWithdrawals.Confirmed(row), PayoutWithdrawals.MostLeft(row)));

        foreach (var fee in new decimal?[] { null, 0m, 0.4m, 1m })
        {
            row.Fee = fee;
            Assert.Equal(0m, PayoutWithdrawals.FeeAbove(row));
            Assert.Null(PayoutWithdrawals.Difference(row, "OKX"));
            Assert.Equal((26m, 26m), (PayoutWithdrawals.Confirmed(row), PayoutWithdrawals.MostLeft(row)));
        }
        // The smallest step above counts.
        row.Fee = 1.00000001m;
        Assert.Equal(0.00000001m, PayoutWithdrawals.FeeAbove(row));
        Assert.StartsWith("The exchange took a fee of 1.00000001 USDT on top of the amount", PayoutWithdrawals.Difference(row, "OKX"));

        // Out of the amount, a fee takes nothing more from the account: the recipient gets less or more.
        var fromAmount = CompletedRow(PayoutFeeMode.FromAmount, fee: 2.5m);
        Assert.Equal(0m, PayoutWithdrawals.FeeAbove(fromAmount));
        Assert.Equal((26m, 26m), (PayoutWithdrawals.Confirmed(fromAmount), PayoutWithdrawals.MostLeft(fromAmount)));
        Assert.Equal("The exchange took a fee of 2.5 USDT out of the amount, not the 1 USDT that were confirmed. The recipient received that much less or more.",
            PayoutWithdrawals.Difference(fromAmount, "WhiteBIT"));
    }

    [Fact]
    public void An_amount_and_a_fee_that_both_differ_are_told_together_and_a_part_a_person_gave_stands_alone()
    {
        var row = CompletedRow(PayoutFeeMode.OnTop, fee: 2.5m, listed: 20m);
        Assert.Equal(AmountText(20m, 25m, 27.5m) + " " + FeeAbove25, PayoutWithdrawals.Difference(row, "OKX"));

        var fromAmount = CompletedRow(PayoutFeeMode.FromAmount, fee: 2.5m, listed: 20m);
        Assert.Equal(
            AmountText(20m, 26m, 23.5m) + " The exchange took a fee of 2.5 USDT out of the amount, not the 1 USDT that were confirmed. " +
            "The recipient received that much less or more.",
            PayoutWithdrawals.Difference(fromAmount, "WhiteBIT"));

        // A person said that only a part left: that sentence is the difference, whatever the exchange lists.
        row.RawStatus = SettlementBooking.LeftByPersonStatus;
        row.Error = "Only 3 USDT left the account.";
        Assert.Equal("Only 3 USDT left the account.", PayoutWithdrawals.Difference(row, "OKX"));
        // BTCPay's own contradiction comes before the figures.
        row.SyncedState = PayoutWithdrawals.CancelledMark;
        Assert.Equal("Paid from OKX, cancelled in BTCPay.", PayoutWithdrawals.Difference(row, "OKX"));
    }

    [Fact]
    public void What_an_answer_does_not_say_stays_as_it_was_and_what_it_says_replaces_it()
    {
        var row = CompletedRow(PayoutFeeMode.FromAmount, fee: 1.5m, listed: 98.5m);
        row.ExternalId = "wd-1";
        row.RawStatus = "completed";
        row.TxId = "0xfirst";

        // A later answer that only names a state: no figure of the row is forgotten for it.
        PayoutWithdrawals.KeepFigures(row, new MoneyRequests.Answer { State = SettlementStepState.Done });

        Assert.Equal("wd-1", row.ExternalId);
        Assert.Equal("completed", row.RawStatus);
        Assert.Equal(1.5m, row.Fee);
        Assert.Equal(98.5m, row.ReportedAmount);
        Assert.Equal("0xfirst", row.TxId);

        // An answer that names all five: each takes the place of what the row had.
        PayoutWithdrawals.KeepFigures(row, new MoneyRequests.Answer
        {
            State = SettlementStepState.Done, ExternalId = "wd-2", RawStatus = "success", Fee = 2m, Received = 97m, TxId = "0xsecond"
        });

        Assert.Equal("wd-2", row.ExternalId);
        Assert.Equal("success", row.RawStatus);
        Assert.Equal(2m, row.Fee);
        Assert.Equal(97m, row.ReportedAmount);
        Assert.Equal("0xsecond", row.TxId);
    }

    // ---- The amount the exchange lists ---------------------------------------------------------

    [Theory]
    [InlineData("okx", null, 25)]
    [InlineData("okx", "26", 26)]
    [InlineData("whitebit", null, 26)]
    [InlineData("whitebit", "25", 25)]
    public async Task The_amount_an_exchange_lists_is_kept_once_the_withdrawal_completed_and_one_that_fits_needs_nobody(string exchange, string? lists, int kept)
    {
        var setup = await SetupAsync(exchange);
        var poolId = await AddPoolAsync(setup, 100m);
        var row = await AcceptedAsync(setup);

        // On its way, the exchange's figure is not the withdrawal's yet.
        await ReportAsync(setup, row, r => { r.ListedAmount = Number(lists); r.Fee = 1m; });
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Accepted, (decimal?)1m, (decimal?)null), (row.State, row.Fee, row.ReportedAmount));

        await ReportAsync(setup, row, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "0xabc"; }, TimeSpan.FromMinutes(30));
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, (decimal?)kept), (row.State, row.ReportedAmount));
        Assert.Null(PayoutWithdrawals.Difference(row, "the exchange"));
        Assert.False(PayoutWithdrawals.NeedsPerson(row, row.UpdatedAt));

        var (list, _) = await ListPageAsync(setup);
        Assert.Empty(list.NeedsYou);
        var (page, view) = await WithdrawalPageAsync(setup, row.Id);
        Assert.Equal((decimal?)kept, page.ReportedAmount);
        Assert.Equal($"{kept} USDT", view.TextOf("#ReportedAmount td"));
        Assert.False(view.Has("#Difference"));
        Assert.Equal(-26m, Assert.Single(await PayoutEntriesAsync(row.Id)).Amount);
        Assert.Equal((74m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    [InlineData("okx", 25, 26)]
    [InlineData("whitebit", 26, 25)]
    public async Task A_completed_withdrawal_whose_listed_amount_the_request_does_not_explain_needs_a_person_until_it_is_noted(string exchange, int named,
        int withFee)
    {
        var setup = await SetupAsync(exchange);
        var poolId = await AddPoolAsync(setup, 100m);
        var row = await AcceptedAsync(setup);

        await ReportAsync(setup, row, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "0xabc"; r.Fee = 1m; r.ListedAmount = 20m; });

        row = await RowAsync(row.Id);
        var text = AmountText(20m, named, withFee);
        Assert.Equal((PayoutWithdrawalState.Completed, (decimal?)20m, (decimal?)1m), (row.State, row.ReportedAmount, row.Fee));
        Assert.Equal(text, PayoutWithdrawals.Difference(row, "the exchange"));
        // The withdrawal is over and the money left: the payout is completed, and the books hold what left.
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        Assert.Equal(-26m, Assert.Single(await PayoutEntriesAsync(row.Id)).Amount);
        Assert.Equal((74m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));

        // It is under "needs you", on the list and on the short list of the Settlement page.
        var (list, _) = await ListPageAsync(setup);
        Assert.Equal(row.Id, Assert.Single(list.NeedsYou).Id);
        await using (var db = database.CreateContext())
            Assert.Equal(row.Id, Assert.Single((await PayoutPages.ReadShortListAsync(db, Store)).NeedsYou).Id);
        var (page, view) = await WithdrawalPageAsync(setup, row.Id);
        Assert.Equal((text, true, (decimal?)20m), (page.Difference, page.CanNote, page.ReportedAmount));
        Assert.Contains(text, view.TextOf("#Difference"));
        Assert.Equal(("Amount the exchange lists", "20 USDT"), (view.TextOf("#ReportedAmount th"), view.TextOf("#ReportedAmount td")));
        Assert.True(view.Has("#Noted"));

        var noting = PayoutPage(setup);
        Pages.Redirect(await noting.Noted(row.Id, "asked the recipient"), nameof(UIExchangePayPayoutsController.Withdrawal));
        row = await RowAsync(row.Id);
        Assert.NotNull(row.NotedAt);
        var details = JObject.Parse((await DecisionsAsync(row.Id)).Single(d => d.Action == PayoutWithdrawals.NotedAction).Details!);
        Assert.Equal((20m, (decimal)named, 1m), (details.Value<decimal>("reportedAmount"), details.Value<decimal>("requestAmount"), details.Value<decimal>("Fee")));
        Assert.StartsWith("The exchange lists this withdrawal with an amount of 20 USDT.", details.Value<string>("what"));

        (list, _) = await ListPageAsync(setup);
        Assert.Empty(list.NeedsYou);
        (page, view) = await WithdrawalPageAsync(setup, row.Id);
        Assert.Equal((text, false), (page.Difference, page.CanNote));
        Assert.True(view.Has("#WasNoted"));
        Assert.False(view.Has("#Noted"));
        // Nothing asks the exchange for it again, and the amount stays what the exchange said.
        var lookups = setup.Money.LookupCalls;
        await AgeAsync(TimeSpan.FromHours(3));
        await PassAsync(setup);
        Assert.Equal(lookups, setup.Money.LookupCalls);
        Assert.Equal(20m, (await RowAsync(row.Id)).ReportedAmount);
        Assert.Empty(setup.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    // ---- A fee on top above the confirmed one --------------------------------------------------

    [Theory]
    // The pool, what it gave the payout, what is booked out, what the pool has left, and what the entry says it lacked.
    [InlineData("100", "26", "-27.5", "72.5", "")]
    [InlineData("27.5", "26", "-27.5", "0", "")]
    [InlineData("27", "26", "-27", "0", "1.5 USDT more than confirmed left the account, 1 of that booked")]
    [InlineData("26", "26", "-26", "0", "1.5 USDT more than confirmed left the account, 0 of that booked")]
    [InlineData("4", "4", "-4", "0", "1.5 USDT more than confirmed left the account, 0 of that booked")]
    public async Task A_fee_on_top_above_the_confirmed_one_is_shown_and_the_pool_pays_it_as_far_as_it_has_it(string pool, string gave, string booked,
        string left, string note)
    {
        var setup = await SetupAsync("okx");
        var poolId = await AddPoolAsync(setup, Number(pool)!.Value);
        var row = await AcceptedAsync(setup);
        Assert.Equal(Number(gave), row.PoolAmount);

        await ReportAsync(setup, row, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "0xabc"; r.Fee = 2.5m; });

        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, (decimal?)2.5m, (decimal?)25m), (row.State, row.Fee, row.ReportedAmount));
        var entry = Assert.Single(await PayoutEntriesAsync(row.Id));
        Assert.Equal((SettlementEntryKind.PayoutOut, Number(booked), note), (entry.Kind, entry.Amount, entry.Note ?? ""));
        // The pool never owes what it did not have for the fee.
        var after = await PoolAsync(poolId);
        Assert.Equal((Number(left), 0m, 0m), (after.Available, after.Reserved, after.Shortfall));

        // The recipient has the amount; a person sees that more left the account.
        Assert.Equal(FeeAbove25, PayoutWithdrawals.Difference(row, "OKX"));
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        var (list, _) = await ListPageAsync(setup);
        Assert.Equal(row.Id, Assert.Single(list.NeedsYou).Id);
        var (_, view) = await WithdrawalPageAsync(setup, row.Id);
        Assert.Contains(FeeAbove25, view.TextOf("#Difference"));

        Assert.True((await setup.Payouts.NotedAsync(Store, User, row.Id)).Written);
        (list, _) = await ListPageAsync(setup);
        Assert.Empty(list.NeedsYou);
        Assert.Empty(setup.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_payout_no_pool_gave_anything_for_books_nothing_and_still_shows_the_higher_fee()
    {
        var setup = await SetupAsync("okx");
        var row = await AcceptedAsync(setup);
        Assert.Equal((null, 0m), (row.PoolId, row.PoolAmount));

        await ReportAsync(setup, row, r => { r.WithdrawalState = WithdrawalState.Completed; r.Fee = 2.5m; });

        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Completed, row.State);
        Assert.Empty(await PayoutEntriesAsync(row.Id));
        Assert.Equal(FeeAbove25, PayoutWithdrawals.Difference(row, "OKX"));
        Assert.Equal(row.Id, Assert.Single((await ListPageAsync(setup)).Model.NeedsYou).Id);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_fee_on_top_below_the_confirmed_one_gives_the_rest_back_and_shows_nothing()
    {
        var setup = await SetupAsync("okx");
        var poolId = await AddPoolAsync(setup, 100m);
        var row = await AcceptedAsync(setup);

        await ReportAsync(setup, row, r => { r.WithdrawalState = WithdrawalState.Completed; r.Fee = 0.4m; r.ListedAmount = 25.4m; });

        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, (decimal?)0.4m, (decimal?)25.4m), (row.State, row.Fee, row.ReportedAmount));
        var entry = Assert.Single(await PayoutEntriesAsync(row.Id));
        Assert.Equal((-25.4m, ""), (entry.Amount, entry.Note ?? ""));
        Assert.Equal((74.6m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Null(PayoutWithdrawals.Difference(row, "OKX"));
        Assert.Empty((await ListPageAsync(setup)).Model.NeedsYou);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    // A pool that still has all of it, and one that another payout took most of meanwhile: such a pool owes
    // the amount it had given, and never the fee too.
    // It turns up on its way and completes later, or it turns up completed: then the entry says that it was late.
    [InlineData(0, false, "-27.5", "72.5", "0", "")]
    [InlineData(89, false, "-26", "0", "16", "1.5 USDT more than confirmed left the account, 0 of that booked")]
    [InlineData(0, true, "-27.5", "72.5", "0", PayoutLateResults.LateNote)]
    [InlineData(89, true, "-26", "0", "16", PayoutLateResults.LateNote + "; 1.5 USDT more than confirmed left the account, 0 of that booked")]
    public async Task A_withdrawal_that_turns_up_after_its_reservation_went_back_books_the_higher_fee_the_same_way(int paidMeanwhile, bool completed,
        string booked, string left, string owed, string note)
    {
        var setup = await SetupAsync("okx");
        var poolId = await AddPoolAsync(setup, 100m);
        var row = await NotSentAsync(setup);
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        if (paidMeanwhile > 0)
        {
            var other = await StartAsync(setup, "p2", paidMeanwhile);
            Assert.Equal(PayoutStartOutcome.Started, other.Outcome);
            await PassAsync(setup);
            var sent = await RowAsync(other.RowId!);
            Assert.Equal(PayoutWithdrawalState.Accepted, sent.State);
            await ReportAsync(setup, sent, r => { r.WithdrawalState = WithdrawalState.Completed; r.Fee = 1m; });
            Assert.Equal(PayoutWithdrawalState.Completed, (await RowAsync(sent.Id)).State);
            Assert.Equal((99m - paidMeanwhile, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        }

        // The exchange lists it after all, with a fee above the confirmed one.
        setup.Money.Change(row.ClientId, r =>
        {
            r.NeverListed = false;
            r.Fee = 2.5m;
            if (completed)
                r.WithdrawalState = WithdrawalState.Completed;
        });
        await AgeAsync(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(40));
        await PassAsync(setup);
        if (!completed)
        {
            // Tracked again, with the fee the exchange names for it already on the row.
            row = await RowAsync(row.Id);
            Assert.Equal((PayoutWithdrawalState.Accepted, (decimal?)2.5m, (decimal?)null), (row.State, row.Fee, row.ReportedAmount));
            setup.Money.Change(row.ClientId, r => r.WithdrawalState = WithdrawalState.Completed);
            await AgeAsync(TimeSpan.FromMinutes(2));
            await PassAsync(setup);
        }
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, (decimal?)2.5m, (decimal?)25m), (row.State, row.Fee, row.ReportedAmount));
        var entry = Assert.Single(await PayoutEntriesAsync(row.Id));
        Assert.Equal((Number(booked), note), (entry.Amount, entry.Note ?? ""));
        var after = await PoolAsync(poolId);
        Assert.Equal((Number(left), 0m, Number(owed)), (after.Available, after.Reserved, after.Shortfall));
        Assert.Equal(FeeAbove25, PayoutWithdrawals.Difference(row, "OKX"));
        Assert.Empty(setup.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_duplicate_that_completed_keeps_what_the_exchange_lists_and_books_its_higher_fee()
    {
        var setup = await SetupAsync("okx");
        var poolId = await AddPoolAsync(setup, 100m);
        var first = await NotSentAsync(setup);
        var second = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m, looked: true));
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(second.RowId!)).State);

        setup.Money.Change(first.ClientId, r => r.NeverListed = false);
        await AgeAsync(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(45));
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Duplicate, (await RowAsync(first.Id)).State);
        setup.Money.Change(first.ClientId, r => { r.WithdrawalState = WithdrawalState.Completed; r.Fee = 2.5m; r.ListedAmount = 27.5m; });
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);

        first = await RowAsync(first.Id);
        Assert.Equal((PayoutWithdrawalState.Duplicate, (decimal?)2.5m, (decimal?)27.5m), (first.State, first.Fee, first.ReportedAmount));
        // That the recipient was paid twice is what a person is told.
        Assert.Equal(PayoutLateResults.DuplicateCompletedText, PayoutWithdrawals.Difference(first, "OKX"));
        var entry = Assert.Single(await PayoutEntriesAsync(first.Id));
        Assert.Equal((-27.5m, PayoutLateResults.LateNote), (entry.Amount, entry.Note));
        Assert.Equal((46.5m, 26m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved, (await PoolAsync(poolId)).Shortfall));
        Assert.Empty(setup.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_duplicate_that_is_still_on_its_way_keeps_the_fee_the_exchange_names_for_it()
    {
        var setup = await SetupAsync("okx");
        await AddPoolAsync(setup, 100m);
        var first = await NotSentAsync(setup);
        var second = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m, looked: true));
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(second.RowId!)).State);

        setup.Money.Change(first.ClientId, r => r.NeverListed = false);
        await AgeAsync(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(45));
        await PassAsync(setup);
        first = await RowAsync(first.Id);
        Assert.Equal((PayoutWithdrawalState.Duplicate, (decimal?)null), (first.State, first.Fee));

        // The exchange names a fee and no end yet. Should it never report the end, this figure is
        // all a person has of what the second sending took.
        setup.Money.Change(first.ClientId, r => r.Fee = 2.5m);
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);

        first = await RowAsync(first.Id);
        Assert.Equal((PayoutWithdrawalState.Duplicate, (decimal?)2.5m, (decimal?)null), (first.State, first.Fee, first.ReportedAmount));
        // Nothing is booked for it before the exchange reports its end.
        Assert.Empty(await PayoutEntriesAsync(first.Id));
        Assert.Empty(setup.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    // ---- A person settles it -------------------------------------------------------------------

    [Fact]
    public async Task Happened_by_the_exchanges_id_keeps_the_listed_amount_and_fee_and_shows_what_they_differ_in()
    {
        var setup = await SetupAsync("okx");
        var poolId = await AddPoolAsync(setup, 100m);
        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));
        var own = setup.Money.Requests.Single(r => r.ClientId == row.ClientId).Id;
        setup.Money.Change(row.ClientId, r =>
        {
            r.NeverListed = false;
            r.WithdrawalState = WithdrawalState.Completed;
            r.TxId = "tx-1";
            r.Fee = 2.5m;
            r.ListedAmount = 24.5m;
        });

        var decided = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, own);

        Assert.True(decided.Written, decided.Refusal);
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, own, (decimal?)2.5m, (decimal?)24.5m), (row.State, row.ExternalId, row.Fee, row.ReportedAmount));
        Assert.Equal(AmountText(24.5m, 25m, 27.5m) + " " + FeeAbove25, PayoutWithdrawals.Difference(row, "OKX"));
        Assert.Equal(-27.5m, Assert.Single(await PayoutEntriesAsync(row.Id)).Amount);
        Assert.Equal((72.5m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(row.Id, Assert.Single((await ListPageAsync(setup)).Model.NeedsYou).Id);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    // What the person says left, what is booked out of a pool of 100, and what the pool has left.
    [InlineData("27.5", "-27.5", "72.5")]
    [InlineData("27", "-27", "73")]
    [InlineData("26", "-26", "74")]
    [InlineData("25.4", "-25.4", "74.6")]
    public async Task A_person_may_say_that_as_much_left_as_the_fee_the_exchange_named_makes_it_and_that_figure_is_booked(string says, string booked,
        string available)
    {
        var setup = await SetupAsync("okx");
        var poolId = await AddPoolAsync(setup, 100m);
        var row = await AcceptedAsync(setup);
        // The exchange names its fee while the withdrawal is on its way, and never lists an end the plugin can read.
        await ReportAsync(setup, row, r => r.Fee = 2.5m);
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Accepted, (decimal?)2.5m), (row.State, row.Fee));
        await AgeAsync(TimeSpan.FromHours(25));

        var (page, view) = await WithdrawalPageAsync(setup, row.Id);
        Assert.Equal(27.5m, page.LeftMost);
        Assert.Contains("0 up to 27.5 USDT.", view.TextOf("#LeftForm"));
        Assert.Equal("Give how much left the account, the fee included: zero up to 27.5.",
            (await setup.Payouts.LeftAsync(Store, User, row.Id, row.UpdatedAt, 27.51m)).Refusal);

        var decided = await setup.Payouts.LeftAsync(Store, User, row.Id, row.UpdatedAt, Number(says)!.Value);

        Assert.True(decided.Written, decided.Refusal);
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, SettlementBooking.LeftByPersonStatus, (string?)null), (row.State, row.RawStatus, row.Error));
        Assert.False(PayoutWithdrawals.PartSent(row));
        var entry = Assert.Single(await PayoutEntriesAsync(row.Id));
        Assert.Equal((Number(booked), SettlementBooking.Note(User, "the amount that left the account, the fee included")), (entry.Amount, entry.Note));
        Assert.Equal((Number(available), 0m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved, (await PoolAsync(poolId)).Shortfall));
        // The fee the exchange named stays a difference a person notes.
        Assert.Equal(FeeAbove25, PayoutWithdrawals.Difference(row, "OKX"));
        await BooksAreRightAsync(setup);
    }

    // ---- The database asks the same ------------------------------------------------------------

    [Fact]
    public async Task What_the_database_lists_as_a_difference_nobody_noted_is_what_the_rule_says_of_every_amount_and_fee()
    {
        var setup = await SetupAsync();
        var now = setup.Host.Time.Now;
        // Every state and mark, with every fee and listed amount on either side of what fits.
        var rows = new List<PayoutWithdrawalData>();
        var stores = 0;
        foreach (var state in Enum.GetValues<PayoutWithdrawalState>())
        foreach (var noted in new[] { false, true })
        foreach (var synced in new[] { null, PayoutWithdrawals.CompletedMark, PayoutWithdrawals.CancelledMark })
        foreach (var (raw, error) in new (string?, string?)[] { (null, null), (SettlementBooking.LeftByPersonStatus, "Only 3 USDT left the account."), (SettlementBooking.LeftByPersonStatus, null) })
        foreach (var mode in Enum.GetValues<PayoutFeeMode>())
        foreach (var fee in new decimal?[] { null, 0m, 0.4m, 1m, 1.00000001m, 2.5m })
        foreach (var listed in new decimal?[] { null, 0m, 20m, 23.5m, 24m, 24.5m, 25m, 25.4m, 25.6m, 26m, 26.00000001m, 27m, 27.5m, 28.5m })
        {
            var i = rows.Count;
            if (i % 40 == 0)
                stores++;
            rows.Add(new PayoutWithdrawalData
            {
                Id = $"figure-{i:D6}", PayoutId = $"payout-figure-{i:D6}", StoreId = $"store-figure-{stores:D4}", AccountId = setup.Account.Id,
                AccountKey = setup.Account.AccountKey, HoldKey = setup.Account.AccountKey, Asset = "USDT", NetworkId = "tron", Chain = "TRX",
                Address = TronAddress, PayoutAmount = 25m, RequestAmount = mode == PayoutFeeMode.OnTop ? 25m : 26m, ConfirmedFee = 1m, FeeMode = mode,
                ClientId = $"client-figure-{i:D6}", State = state, SyncedState = synced, RawStatus = raw, Error = error, Fee = fee, ReportedAmount = listed,
                StartedBy = User, NotedAt = noted ? now : null,
                // Not in the order of the ids, so that "the oldest first" is told by the time alone.
                CreatedAt = now.AddDays(-2).AddSeconds(i * 7919 % 86_400), UpdatedAt = now,
                FinishedAt = state is PayoutWithdrawalState.Created or PayoutWithdrawalState.Queued or PayoutWithdrawalState.Sending
                    or PayoutWithdrawalState.Accepted or PayoutWithdrawalState.Unknown ? null : now
            });
        }
        await using (var db = database.CreateContext())
        {
            db.PayoutWithdrawals.AddRange(rows);
            await db.SaveChangesAsync();
        }
        var read = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

        var pages = setup.Host.Get<PayoutPages>();
        var needing = 0;
        foreach (var store in rows.GroupBy(r => r.StoreId))
        {
            var decisions = store.Where(r => PayoutWithdrawals.NeedsDecision(r, read) is not null).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id, StringComparer.Ordinal);
            var notes = store.Where(r => PayoutWithdrawals.NeedsDecision(r, read) is null && PayoutWithdrawals.NeedsPerson(r, read))
                .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id, StringComparer.Ordinal);
            string[] expected = [.. decisions.Select(r => r.Id), .. notes.Select(r => r.Id)];
            needing += expected.Length;

            var model = await pages.ReadListAsync(store.Key);
            Assert.Equal(expected, Ids(model.NeedsYou));
            Assert.Equal(0, model.NeedsYouMore);
            await using var db = database.CreateContext();
            var part = await PayoutPages.ReadShortListAsync(db, store.Key);
            Assert.Equal(expected.Take(PayoutPages.ShortLength), Ids(part.NeedsYou));
            Assert.Equal(expected.Length - part.NeedsYou.Count, part.NeedsYouMore);
        }
        // Rows of both kinds were there, and among the completed ones every kind of difference and none.
        Assert.InRange(needing, 1000, rows.Count - 1000);
        var completed = rows.Where(r => r is { NotedAt: null, State: PayoutWithdrawalState.Completed, SyncedState: null } && !PayoutWithdrawals.PartSent(r)).ToList();
        Assert.Contains(completed, r => r.ReportedAmount is { } a && !PayoutWithdrawals.ListedAmountFits(r, a) && PayoutWithdrawals.FeeAbove(r) == 0m);
        Assert.Contains(completed, r => r.ReportedAmount is { } a && PayoutWithdrawals.ListedAmountFits(r, a) && PayoutWithdrawals.FeeAbove(r) > 0m);
        Assert.Contains(completed, r => r.ReportedAmount is { } a && PayoutWithdrawals.ListedAmountFits(r, a) && PayoutWithdrawals.Difference(r, "") is null);
        Assert.Contains(completed, r => r.ReportedAmount is { } a && PayoutWithdrawals.ListedAmountFits(r, a) && a != r.RequestAmount);
    }

    [Fact]
    public async Task The_differences_nobody_noted_are_found_by_their_index_however_many_withdrawals_a_store_has()
    {
        var recording = new RecordingDatabase(database);
        var setup = await SetupAsync();
        // Years of payouts of one store that ended without anything to note, and a handful that show a difference.
        await database.ExecuteAsync(
            $"""
             INSERT INTO "{S}"."PayoutWithdrawals" ("Id","PayoutId","StoreId","AccountId","AccountKey","HoldKey","Asset","NetworkId","Chain","Address",
                 "PayoutAmount","RequestAmount","ConfirmedFee","FeeMode","ClientId","PoolAmount","State","SyncedState","Fee","ReportedAmount","LookupCount",
                 "StartedBy","CreatedAt","UpdatedAt","FinishedAt")
             SELECT 'plan-' || i, 'payout-plan-' || i, '{Store}', '{setup.Account.Id}', '{setup.Account.AccountKey}', '{setup.Account.AccountKey}',
                 'USDT', 'tron', 'TRX', '{TronAddress}', 25, 25, 1, 'OnTop', 'client-plan-' || i, 0, 'Completed', 'Completed',
                 CASE WHEN i % 10000 = 1 THEN 2.5 ELSE 1 END, CASE WHEN i % 10000 = 2 THEN 20 ELSE 25 END, 0, '{User}', t, t, t
             FROM (SELECT i, now() - i * interval '1 minute' AS t FROM generate_series(1, 40000) i) history;
             ANALYZE "{S}"."PayoutWithdrawals";
             """);
        recording.Clear();

        string[] listed;
        int more;
        await using (var db = recording.CreateDbContext())
        {
            var part = await PayoutPages.ReadShortListAsync(db, Store);
            (listed, more) = (Ids(part.NeedsYou), part.NeedsYouMore);
        }

        // Eight rows differ: four by their fee, four by their amount. The oldest come first.
        Assert.Equal(["plan-30002", "plan-30001", "plan-20002", "plan-20001", "plan-10002", "plan-10001", "plan-2", "plan-1"], listed);
        Assert.Equal(0, more);
        // The statements that ask for the column, and not the ones that only read it with a row.
        static bool AsksForUnnoted(string sql) =>
            sql.LastIndexOf("WHERE", StringComparison.Ordinal) is >= 0 and var where && sql[where..].Contains("\"Unnoted\"", StringComparison.Ordinal);
        var unnoted = (await recording.PlansAsync()).Where(p => AsksForUnnoted(p.Statement.Text)).ToList();
        // They are counted, and their first rows are read.
        Assert.Equal(2, unnoted.Count);
        Assert.All(unnoted, plan =>
        {
            Assert.True(plan.Uses(ExchangePayDbContext.UnnotedPayoutIndex), plan.ToString());
            Assert.False(plan.ReadsAllOf("PayoutWithdrawals"), plan.ToString());
        });
    }
}
