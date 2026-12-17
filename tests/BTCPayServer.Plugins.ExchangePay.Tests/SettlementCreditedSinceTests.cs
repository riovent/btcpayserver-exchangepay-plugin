using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The balance as a witness for a step of a settlement run nobody knows the outcome of, on an account that
/// keeps receiving payments: what was credited to the account since the balance was read before the
/// request is counted, where deposits are credited to the wallet the step takes from.
/// </summary>
public sealed partial class SettlementDecisionTests
{
    /// <summary>A payment arrives at the exchange: its list of deposits shows it, and the funding wallet holds it.</summary>
    private static void Arrives(Setup setup, string id, decimal amount)
    {
        setup.Account.Exchange.Put(setup.Host.Deposit(id, amount));
        setup.Money.SetBalance("USDT", setup.Money.Balance("USDT") + amount);
    }

    private async Task<JObject> DetailsAsync(string action) =>
        JObject.Parse((await DecisionsAsync()).Single(d => d.Action == action).Details!);

    private static string HiddenText(decimal now, decimal before, decimal credited) =>
        string.Format(CultureInfo.InvariantCulture, SettlementDecisions.BalanceHiddenText, Digits.Plain(now), Digits.Plain(before), Digits.Plain(credited),
            Digits.Plain(before + credited));

    /// <summary>A run on an account with a trading wallet of its own, stopped at the step the scripts leave unknown.</summary>
    private async Task<SettlementStepData> UnknownStepAsync(Setup setup, SettlementStepKind kind, params MoneyScript[] scripts)
    {
        await PaidAsync(setup, "dep-1", 25m);
        foreach (var script in scripts)
            setup.Money.Next(script);
        setup.Money.LookupError = new HttpRequestException("The exchange is down.");
        await PassAsync(setup);
        var step = (await StepsAsync(Assert.Single(await RunsAsync()).Id)).Single(s => s.Kind == kind);
        Assert.Equal(SettlementStepState.Unknown, step.State);
        await AgeStepAsync(step.Id, MoneyRequests.UnknownNeedsPersonAfter + TimeSpan.FromSeconds(1));
        setup.Money.LookupError = null;
        return await StepAsync(step.Id);
    }

    [Fact]
    public async Task A_payment_credited_since_the_sale_cannot_hide_a_sale_that_happened()
    {
        var setup = await SetupAsync();
        // The exchange made the sale and lists it nowhere: of the 25 before, nothing is left.
        var step = await UnknownSaleAsync(setup, MoneyScript.Lost with { NeverListed = true });
        Assert.NotNull(step.BalanceBeforeAt);
        Assert.Equal(0m, setup.Money.Balance("USDT"));
        // Then a customer pays 30: the balance is higher than before the request.
        Arrives(setup, "dep-2", 30m);

        var refused = await setup.Decisions.StepDidNotHappenAsync(Store, User, step.Id, step.UpdatedAt);

        Assert.False(refused.Written);
        Assert.True(refused.NeedsBalanceBox);
        Assert.False(refused.DepositsUncounted);
        Assert.Equal((25m, 30m, 30m), (refused.BalanceBefore, refused.BalanceNow, refused.CreditedSince));
        Assert.Equal("The balance is not lower than before the request (30 now, 25 before), but 30 was credited to the account since then: " +
                     "without the request it would be 55 or more. It may have happened. Look at the history of the exchange.", refused.Refusal);
        Assert.Equal(SettlementStepState.Unknown, (await StepAsync(step.Id)).State);
        Assert.Empty(await DecisionsAsync());
        // The payment was read at the exchange for this, and is stored as every deposit a read returns.
        Assert.NotNull((await setup.Host.DepositAsync("dep-2")).CreditedSeenAt);

        // A person who has looked at the exchange is taken at their word, and the figures are kept.
        var decided = await setup.Decisions.StepDidNotHappenAsync(Store, User, step.Id, step.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        Assert.Equal(SettlementStepState.NotSent, (await StepAsync(step.Id)).State);
        var details = await DetailsAsync(SettlementDecisions.StepDidNotHappenAction);
        Assert.Equal((25m, 30m, 30m, true),
            ((decimal)details["balanceBefore"]!, (decimal)details["balanceNow"]!, (decimal)details["creditedSince"]!, (bool)details["balanceLowerSeen"]!));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task The_payment_a_run_sells_was_credited_before_its_request_and_is_not_counted()
    {
        var setup = await SetupAsync();
        // The request never reached the exchange: the 25 the run was to sell are still there.
        var step = await UnknownSaleAsync(setup, MoneyScript.NotHappened);
        Assert.True((await setup.Host.DepositAsync("dep-1")).CreditedSeenAt < step.BalanceBeforeAt);
        var reads = setup.Account.Exchange.DepositQueries.Count;

        var decided = await setup.Decisions.StepDidNotHappenAsync(Store, User, step.Id, step.UpdatedAt);

        // The deposits were read, the payment the run sells among them, and nothing was credited since.
        Assert.True(decided.Written, decided.Refusal);
        Assert.True(setup.Account.Exchange.DepositQueries.Count > reads);
        var details = await DetailsAsync(SettlementDecisions.StepDidNotHappenAction);
        Assert.Equal((25m, 25m, 0m, false),
            ((decimal)details["balanceBefore"]!, (decimal)details["balanceNow"]!, (decimal)details["creditedSince"]!, (bool)details["balanceLowerSeen"]!));
        Assert.Equal(JTokenType.Null, details["depositsUncounted"]!.Type);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_balance_that_holds_the_payment_credited_since_the_sale_shows_that_nothing_was_sold()
    {
        var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.NotHappened);
        Arrives(setup, "dep-2", 30m);

        // 25 before, 30 credited since, 55 now: nothing is missing, and no box is asked for. A box that
        // is sent ticked all the same is not written down as a look nobody was asked for.
        var decided = await setup.Decisions.StepDidNotHappenAsync(Store, User, step.Id, step.UpdatedAt, balanceLowerSeen: true);

        Assert.True(decided.Written, decided.Refusal);
        var details = await DetailsAsync(SettlementDecisions.StepDidNotHappenAction);
        Assert.Equal((25m, 55m, 30m, false),
            ((decimal)details["balanceBefore"]!, (decimal)details["balanceNow"]!, (decimal)details["creditedSince"]!, (bool)details["balanceLowerSeen"]!));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_sale_the_exchange_stopped_listing_is_not_settled_as_failed_while_a_payment_hides_what_it_sold()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        setup.Money.Next(new MoneyScript { SaleState = SpotOrderState.Pending, Sold = 10m });
        await PassAsync(setup);
        var step = Assert.Single(await StepsAsync(Assert.Single(await RunsAsync()).Id));
        Assert.Equal(15m, setup.Money.Balance("USDT"));
        // A customer pays 12: with it the balance is higher than the 25 before the sale.
        Arrives(setup, "dep-2", 12m);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"AbsentSeenAt\" = now() - interval '61 minutes' WHERE \"Id\" = '{step.Id}'");

        var refused = await setup.Decisions.StepFailedAtExchangeAsync(Store, User, step.Id, step.UpdatedAt);

        Assert.True(refused.NeedsBalanceBox);
        Assert.Equal((25m, 27m, 12m), (refused.BalanceBefore, refused.BalanceNow, refused.CreditedSince));
        Assert.Equal(HiddenText(27m, 25m, 12m), refused.Refusal);
        Assert.Equal(SettlementStepState.Accepted, (await StepAsync(step.Id)).State);

        var failed = await setup.Decisions.StepFailedAtExchangeAsync(Store, User, step.Id, step.UpdatedAt, balanceLowerSeen: true);
        Assert.True(failed.Written, failed.Refusal);
        var stored = await StepAsync(step.Id);
        Assert.Equal((SettlementStepState.Failed, 10m), (stored.State, stored.Sold));
        Assert.Equal(12m, (decimal)(await DetailsAsync(SettlementDecisions.StepFailedAtExchangeAction))["creditedSince"]!);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task Deposits_that_cannot_be_read_ask_for_the_box_and_never_keep_a_person_from_settling_a_step()
    {
        var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.NotHappened);
        var down = new HttpRequestException("The exchange is down.");
        setup.Account.Exchange.DepositsError = down;

        var refused = await setup.Decisions.StepDidNotHappenAsync(Store, User, step.Id, step.UpdatedAt);

        Assert.False(refused.Written);
        Assert.True(refused.NeedsBalanceBox);
        Assert.True(refused.DepositsUncounted);
        Assert.Null(refused.CreditedSince);
        Assert.Equal((25m, 25m), (refused.BalanceBefore, refused.BalanceNow));
        Assert.Equal(string.Format(CultureInfo.InvariantCulture, SettlementDecisions.DepositsUncountedText, ErrorText.Describe(down)), refused.Refusal);
        Assert.Equal(SettlementStepState.Unknown, (await StepAsync(step.Id)).State);

        // The exchange still does not answer: the person has looked, and decides.
        var decided = await setup.Decisions.StepDidNotHappenAsync(Store, User, step.Id, step.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        var details = await DetailsAsync(SettlementDecisions.StepDidNotHappenAction);
        Assert.Equal(ErrorText.Describe(down), (string?)details["depositsUncounted"]);
        Assert.Equal(JTokenType.Null, details["creditedSince"]!.Type);
        Assert.True((bool)details["balanceLowerSeen"]!);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_step_sent_before_the_time_of_its_balance_was_kept_asks_for_the_box()
    {
        var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.NotHappened);
        // As a server that was upgraded while the request was open left it.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"BalanceBeforeAt\" = NULL WHERE \"Id\" = '{step.Id}'");
        var reads = setup.Account.Exchange.DepositQueries.Count;

        var refused = await setup.Decisions.StepDidNotHappenAsync(Store, User, step.Id, step.UpdatedAt);

        Assert.True(refused.NeedsBalanceBox);
        Assert.True(refused.DepositsUncounted);
        Assert.Equal(string.Format(CultureInfo.InvariantCulture, SettlementDecisions.DepositsUncountedText, CreditedSince.UndatedText), refused.Refusal);
        // Nothing can be counted without that time, so nothing is asked of the exchange.
        Assert.Equal(reads, setup.Account.Exchange.DepositQueries.Count);

        var decided = await setup.Decisions.StepDidNotHappenAsync(Store, User, step.Id, step.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task While_the_balance_is_lower_the_deposits_of_a_step_are_not_asked_for()
    {
        var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.Lost with { NeverListed = true });
        // A payment of 10 arrives: with it the balance is still lower than the 25 before the sale.
        Arrives(setup, "dep-2", 10m);
        setup.Account.Exchange.DepositsError = new HttpRequestException("The exchange is down.");
        var reads = setup.Account.Exchange.DepositQueries.Count;

        var refused = await setup.Decisions.StepDidNotHappenAsync(Store, User, step.Id, step.UpdatedAt);

        Assert.True(refused.NeedsBalanceBox);
        Assert.False(refused.DepositsUncounted);
        Assert.Null(refused.CreditedSince);
        Assert.Equal("The balance is lower than before the request (10 now, 25 before); it may have happened. Look at the history of the exchange.", refused.Refusal);
        Assert.Equal(reads, setup.Account.Exchange.DepositQueries.Count);
    }

    // ---- An account with a trading wallet of its own ------------------------------------------------

    [Fact]
    public async Task A_sale_from_a_trading_wallet_of_its_own_is_not_held_against_payments_which_arrive_in_the_other_wallet()
    {
        var setup = await SetupAsync(tradingWallet: true);
        // The transfer to the trading wallet is made, and the sale's request never reaches the exchange.
        var sale = await UnknownStepAsync(setup, SettlementStepKind.Sell, new MoneyScript(), MoneyScript.NotHappened);
        Assert.Equal((25m, 25m), (sale.BalanceBefore, setup.Money.Balance("USDT", WalletKind.Trading)));
        // A customer pays 30, into the funding wallet as every payment.
        Arrives(setup, "dep-2", 30m);
        setup.Account.Exchange.DepositsError = new HttpRequestException("The exchange is down.");
        var reads = setup.Account.Exchange.DepositQueries.Count;

        var decided = await setup.Decisions.StepDidNotHappenAsync(Store, User, sale.Id, sale.UpdatedAt);

        // The trading wallet holds what it held before the sale, and no payment is credited there: nothing
        // is read, nothing is asked.
        Assert.True(decided.Written, decided.Refusal);
        Assert.Equal(reads, setup.Account.Exchange.DepositQueries.Count);
        var details = await DetailsAsync(SettlementDecisions.StepDidNotHappenAction);
        Assert.Equal((25m, 25m, false), ((decimal)details["balanceBefore"]!, (decimal)details["balanceNow"]!, (bool)details["balanceLowerSeen"]!));
        Assert.Equal(JTokenType.Null, details["creditedSince"]!.Type);
        Assert.Equal(JTokenType.Null, details["depositsUncounted"]!.Type);
    }

    [Fact]
    public async Task A_transfer_to_the_trading_wallet_takes_from_the_wallet_payments_arrive_in_and_is_held_against_them()
    {
        var setup = await SetupAsync(tradingWallet: true);
        // The exchange made the transfer and lists it nowhere: the funding wallet is empty.
        var transfer = await UnknownStepAsync(setup, SettlementStepKind.TransferToTrading, MoneyScript.Lost with { NeverListed = true });
        Assert.Equal((25m, 0m), (transfer.BalanceBefore, setup.Money.Balance("USDT")));
        Arrives(setup, "dep-2", 30m);

        var refused = await setup.Decisions.StepDidNotHappenAsync(Store, User, transfer.Id, transfer.UpdatedAt);

        Assert.True(refused.NeedsBalanceBox);
        Assert.Equal((25m, 30m, 30m), (refused.BalanceBefore, refused.BalanceNow, refused.CreditedSince));
        Assert.Equal(HiddenText(30m, 25m, 30m), refused.Refusal);
        Assert.Equal(SettlementStepState.Unknown, (await StepAsync(transfer.Id)).State);
    }
}
