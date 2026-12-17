using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The proof of absence on an account that keeps receiving payments: two lookups that do not find a
/// request prove it was not sent only when the balance holds what it held before the request and
/// everything that was credited to the account since.
/// </summary>
public sealed partial class MoneyRequestTests
{
    /// <summary>A payment arrives at the exchange: its list of deposits shows it, and the funding wallet holds it.</summary>
    private static void Arrives(Setup setup, string id, decimal amount)
    {
        setup.Account.Exchange.Put(setup.Host.Deposit(id, amount, asset: "BTC", networkId: "bitcoin"));
        setup.Money.SetBalance("BTC", setup.Money.Balance("BTC") + amount);
    }

    /// <summary>A request the exchange did not list twice, five minutes apart: the next lookup holds it against the balance.</summary>
    private async Task TwoNullsAreDueAsync(Setup setup, string stepId)
    {
        await PassAsync(stepId, TimeSpan.FromMinutes(5));
        Assert.Equal(SettlementStepState.Unknown, (await FollowAsync(setup, stepId)).State);
        Assert.NotNull((await StepAsync(stepId)).AbsentSeenAt);
        await PassAsync(stepId, TimeSpan.FromMinutes(5));
        // A withdrawal is looked up by its client id only so often on one account: that wait has passed as well.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"ExchangeAccountLimits\" SET \"WithdrawalLookupNotBefore\" = NULL");
    }

    [Fact]
    public async Task A_payment_credited_since_the_request_keeps_a_sale_two_lookups_did_not_find_unknown_for_a_person()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        // The exchange sold the half coin and lists the order nowhere.
        Assert.Equal(SettlementStepState.Unknown, (await MakeUnknownAsync(setup, step.Id, MoneyScript.Lost with { NeverListed = true })).State);
        Assert.Equal(0.5m, setup.Money.Balance("BTC"));
        // A customer pays 0.6: the balance is higher than the 1 before the request.
        Arrives(setup, "dep-1", 0.6m);
        await TwoNullsAreDueAsync(setup, step.Id);

        var progress = await FollowAsync(setup, step.Id);

        Assert.Equal(SettlementStepState.Unknown, progress.State);
        Assert.Equal(MoneyRequests.DepositsHideText, progress.NeedsPerson);
        var stored = await StepAsync(step.Id);
        Assert.Equal(MoneyRequests.DepositsHideText, stored.Error);
        Assert.True(MoneyRequests.BalanceObjected(stored));
        // The payment was read at the exchange for this, and is stored as every deposit a read returns.
        Assert.NotNull((await setup.Host.DepositAsync("dep-1")).CreditedSeenAt);

        // Written once: later nulls prove nothing and ask the exchange for no deposits, a person decides.
        var reads = setup.Account.Exchange.DepositQueries.Count;
        await PassAsync(step.Id, TimeSpan.FromMinutes(10));
        Assert.Equal(SettlementStepState.Unknown, (await FollowAsync(setup, step.Id)).State);
        Assert.Equal(reads, setup.Account.Exchange.DepositQueries.Count);
        Assert.Empty(setup.Booking.Booked);
    }

    [Fact]
    public async Task A_withdrawal_two_lookups_did_not_find_is_held_against_what_was_credited_as_well()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Withdrawal());
        Assert.Equal(SettlementStepState.Unknown, (await MakeUnknownAsync(setup, step.Id, MoneyScript.Lost with { NeverListed = true })).State);
        Arrives(setup, "dep-1", 0.6m);
        await TwoNullsAreDueAsync(setup, step.Id);

        var progress = await FollowAsync(setup, step.Id);

        Assert.Equal(SettlementStepState.Unknown, progress.State);
        Assert.Equal(MoneyRequests.DepositsHideText, progress.NeedsPerson);
        Assert.Equal(MoneyRequests.DepositsHideText, (await StepAsync(step.Id)).Error);
        Assert.NotNull((await setup.Host.DepositAsync("dep-1")).CreditedSeenAt);
    }

    [Fact]
    public async Task A_balance_that_holds_everything_credited_since_the_request_proves_with_two_lookups_that_it_was_not_sent()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        await MakeUnknownAsync(setup, step.Id, MoneyScript.NotHappened);
        // 1 before, 0.6 credited since, 1.6 now: nothing is missing.
        Arrives(setup, "dep-1", 0.6m);
        await TwoNullsAreDueAsync(setup, step.Id);

        Assert.Equal(SettlementStepState.NotSent, (await FollowAsync(setup, step.Id)).State);

        Assert.Equal(MoneyRequests.ProvenAbsentText, (await StepAsync(step.Id)).Error);
        Assert.NotNull((await setup.Host.DepositAsync("dep-1")).CreditedSeenAt);
        // The request went to the exchange once, and nothing was sent after it.
        Assert.Single(setup.Money.Calls);
    }

    [Fact]
    public async Task One_unit_short_of_what_was_credited_since_the_request_proves_nothing()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        await MakeUnknownAsync(setup, step.Id, MoneyScript.NotHappened);
        Arrives(setup, "dep-1", 0.6m);
        setup.Money.SetBalance("BTC", 1.59999999m);
        await TwoNullsAreDueAsync(setup, step.Id);

        var progress = await FollowAsync(setup, step.Id);

        Assert.Equal(SettlementStepState.Unknown, progress.State);
        Assert.Equal(MoneyRequests.DepositsHideText, progress.NeedsPerson);
    }

    [Fact]
    public async Task A_payment_credited_before_the_request_is_in_the_balance_read_before_it_and_does_not_count()
    {
        var setup = await SetupAsync();
        Arrives(setup, "dep-0", 0.6m);
        await setup.Host.Reader.ReadAsync(new HistoryRead(setup.Account.AccountKey, setup.Host.Now.AddMinutes(-5), setup.Host.Now.AddMinutes(1), ["BTC"]));
        var seen = (await setup.Host.DepositAsync("dep-0")).CreditedSeenAt;
        Assert.NotNull(seen);
        var step = await AddAsync(setup, Sale());
        await MakeUnknownAsync(setup, step.Id, MoneyScript.NotHappened);
        var sent = await StepAsync(step.Id);
        Assert.Equal(1.6m, sent.BalanceBefore);
        Assert.True(sent.BalanceBeforeAt > seen);
        await TwoNullsAreDueAsync(setup, step.Id);

        // 1.6 before and 1.6 now, and nothing credited since: it was not sent.
        Assert.Equal(SettlementStepState.NotSent, (await FollowAsync(setup, step.Id)).State);
    }

    [Fact]
    public async Task Deposits_that_cannot_be_read_prove_nothing_and_the_next_lookup_asks_again()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        await MakeUnknownAsync(setup, step.Id, MoneyScript.NotHappened);
        await TwoNullsAreDueAsync(setup, step.Id);
        setup.Account.Exchange.DepositsError = new HttpRequestException("The exchange is down.");

        Assert.Equal(SettlementStepState.Unknown, (await FollowAsync(setup, step.Id)).State);

        // No verdict is written: the balance did not object, and nothing shows that it would have.
        var stored = await StepAsync(step.Id);
        Assert.False(MoneyRequests.BalanceObjected(stored));
        Assert.NotNull(stored.NextLookupAt);

        // The exchange answers again: the next lookup counts what was credited, and the request is settled.
        setup.Account.Exchange.DepositsError = null;
        Assert.Equal(SettlementStepState.NotSent, (await FollowAsync(setup, step.Id)).State);
        Assert.Equal(MoneyRequests.ProvenAbsentText, (await StepAsync(step.Id)).Error);
    }

    [Fact]
    public async Task A_request_without_the_time_of_its_balance_is_not_proven_absent_by_two_lookups()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        await MakeUnknownAsync(setup, step.Id, MoneyScript.NotHappened);
        // As a server that was upgraded while the request was open left it.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"BalanceBeforeAt\" = NULL WHERE \"Id\" = '{step.Id}'");
        await TwoNullsAreDueAsync(setup, step.Id);
        var reads = setup.Account.Exchange.DepositQueries.Count;

        var progress = await FollowAsync(setup, step.Id);

        // What was credited before the balance was read cannot be told from what was credited after it.
        Assert.Equal(SettlementStepState.Unknown, progress.State);
        Assert.Equal(MoneyRequests.DepositsHideText, progress.NeedsPerson);
        Assert.Equal(reads, setup.Account.Exchange.DepositQueries.Count);
    }

    [Fact]
    public async Task While_the_balance_is_lower_than_before_the_request_no_deposits_are_read()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        await MakeUnknownAsync(setup, step.Id, MoneyScript.Lost with { NeverListed = true });
        // A payment of 0.2 arrives: with it the balance is still lower than the 1 before the request.
        Arrives(setup, "dep-1", 0.2m);
        setup.Account.Exchange.DepositsError = new HttpRequestException("The exchange is down.");
        await TwoNullsAreDueAsync(setup, step.Id);
        var reads = setup.Account.Exchange.DepositQueries.Count;

        var progress = await FollowAsync(setup, step.Id);

        Assert.Equal(SettlementStepState.Unknown, progress.State);
        Assert.Equal(MoneyRequests.BalanceObjectsText, progress.NeedsPerson);
        Assert.Equal(reads, setup.Account.Exchange.DepositQueries.Count);
    }

    [Fact]
    public async Task A_sale_from_a_trading_wallet_of_its_own_is_proven_absent_without_a_read_of_the_deposits()
    {
        var setup = await SetupAsync();
        setup.Account.Exchange.HasSeparateTradingWallet = true;
        setup.Money.SetBalance("BTC", 1m, WalletKind.Trading);
        var step = await AddAsync(setup, Sale());
        await MakeUnknownAsync(setup, step.Id, MoneyScript.NotHappened);
        // A payment arrives in the funding wallet, and the deposits cannot be read. Neither says anything
        // about the trading wallet the sale takes from.
        Arrives(setup, "dep-1", 0.6m);
        setup.Account.Exchange.DepositsError = new HttpRequestException("The exchange is down.");
        await TwoNullsAreDueAsync(setup, step.Id);
        var reads = setup.Account.Exchange.DepositQueries.Count;

        Assert.Equal(SettlementStepState.NotSent, (await FollowAsync(setup, step.Id)).State);

        Assert.Equal(reads, setup.Account.Exchange.DepositQueries.Count);
        Assert.Equal(MoneyRequests.ProvenAbsentText, (await StepAsync(step.Id)).Error);
    }

    [Theory]
    [InlineData(SettlementStepKind.Sell, false, true)]
    [InlineData(SettlementStepKind.Sell, true, false)]
    [InlineData(SettlementStepKind.Withdraw, false, true)]
    [InlineData(SettlementStepKind.Withdraw, true, true)]
    [InlineData(SettlementStepKind.TransferToTrading, true, true)]
    [InlineData(SettlementStepKind.TransferToFunding, true, false)]
    public void Deposits_count_for_a_request_that_takes_from_the_wallet_they_are_credited_to(SettlementStepKind kind, bool tradingWallet, bool counts)
    {
        var client = new FakeExchangeClient(ExchangeKind.Okx, new FakeExchange { HasSeparateTradingWallet = tradingWallet });

        Assert.Equal(counts, MoneyRequests.DepositsReachWallet(client, new SettlementStepData { Kind = kind, Asset = "BTC", Amount = 1m }));
    }
}
