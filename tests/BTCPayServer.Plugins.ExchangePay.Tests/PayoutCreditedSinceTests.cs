using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The balance as a witness for a payout's withdrawal nobody knows the outcome of, on an account that
/// keeps receiving payments. What was credited to the account since the balance was read before the
/// request is counted, so that a payment that arrived cannot hide a withdrawal that left.
/// </summary>
public sealed partial class PayoutWithdrawalTests
{
    /// <summary>A payment arrives at the exchange: its list of deposits shows it, and its balance holds it.</summary>
    private static void Arrives(Setup setup, string id, decimal amount, DepositState state = DepositState.Settled)
    {
        setup.Account.Exchange.Put(setup.Host.Deposit(id, amount, state: state));
        setup.Money.SetBalance("USDT", setup.Money.Balance("USDT") + amount);
    }

    /// <summary>A read of the account's deposits, as the watcher makes one.</summary>
    private static Task ReadDepositsAsync(Setup setup) =>
        setup.Host.Reader.ReadAsync(new HistoryRead(setup.Account.AccountKey, setup.Host.Now.AddMinutes(-5), setup.Host.Now, ["USDT"]));

    private async Task<JObject> DidNotHappenDetailsAsync(string rowId) =>
        JObject.Parse((await DecisionsAsync(rowId)).Single(d => d.Action == PayoutWithdrawals.DidNotHappenAction).Details!);

    private static string Hidden(decimal now, decimal before, decimal credited) =>
        string.Format(CultureInfo.InvariantCulture, SettlementDecisions.BalanceHiddenText, Digits.Plain(now), Digits.Plain(before), Digits.Plain(credited),
            Digits.Plain(before + credited));

    // ---- A person's decision -------------------------------------------------------------------

    [Fact]
    public async Task A_payment_credited_since_the_request_cannot_hide_a_withdrawal_that_left()
    {
        var setup = await SetupAsync();
        // The exchange took the request and lists it nowhere: the balance is lower than the 1000 before.
        var row = await UnknownAsync(setup);
        var left = setup.Money.Balance("USDT");
        Assert.True(left < 1000m);
        Assert.NotNull(row.BalanceBeforeAt);
        // Then a customer pays 30: the balance is higher than before the request.
        Arrives(setup, "dep-1", 30m);
        await AgeAsync(TimeSpan.FromMinutes(6));

        var refused = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);

        Assert.False(refused.Written);
        Assert.True(refused.NeedsBalanceBox);
        Assert.False(refused.DepositsUncounted);
        Assert.Equal((1000m, left + 30m, 30m), (refused.BalanceBefore, refused.BalanceNow, refused.CreditedSince));
        Assert.Equal(Hidden(left + 30m, 1000m, 30m), refused.Refusal);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);
        Assert.DoesNotContain(await DecisionsAsync(row.Id), d => d.Action == PayoutWithdrawals.DidNotHappenAction);
        // The deposit was read at the exchange for this, and is stored as every deposit a read returns.
        Assert.NotNull((await setup.Host.DepositAsync("dep-1")).CreditedSeenAt);

        // A person who has looked at the exchange's history is taken at their word, and the figures are kept.
        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        var details = await DidNotHappenDetailsAsync(row.Id);
        Assert.Equal((1000m, left + 30m, 30m, true),
            ((decimal)details["balanceBefore"]!, (decimal)details["balanceNow"]!, (decimal)details["creditedSince"]!, (bool)details["balanceLowerSeen"]!));
    }

    [Fact]
    public async Task A_payment_the_watcher_read_after_the_request_counts_as_well_however_much_time_passed()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        var left = setup.Money.Balance("USDT");
        Arrives(setup, "dep-1", 30m);
        await ReadDepositsAsync(setup);
        var seen = (await setup.Host.DepositAsync("dep-1")).CreditedSeenAt;
        Assert.True(seen > row.BalanceBeforeAt);
        // Three hours later the exchange's list is no longer read that far back: the stored time decides.
        await AgeAsync(TimeSpan.FromHours(3));
        setup.Account.Exchange.Forget("dep-1");

        var refused = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);

        Assert.True(refused.NeedsBalanceBox);
        Assert.Equal((1000m, left + 30m, 30m), (refused.BalanceBefore, refused.BalanceNow, refused.CreditedSince));
    }

    [Fact]
    public async Task A_payment_credited_before_the_request_is_in_the_balance_before_it()
    {
        var setup = await SetupAsync();
        Arrives(setup, "dep-0", 30m);
        await ReadDepositsAsync(setup);
        var seen = (await setup.Host.DepositAsync("dep-0")).CreditedSeenAt;
        Assert.NotNull(seen);
        // The request never reached the exchange.
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);
        Assert.Equal(1030m, row.BalanceBefore);
        Assert.True(row.BalanceBeforeAt > seen);
        await AgeAsync(TimeSpan.FromMinutes(6));

        // The balance is what it was, and nothing was credited since: no box is asked for.
        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);

        Assert.True(decided.Written, decided.Refusal);
        var details = await DidNotHappenDetailsAsync(row.Id);
        Assert.Equal((1030m, 1030m, 0m, false),
            ((decimal)details["balanceBefore"]!, (decimal)details["balanceNow"]!, (decimal)details["creditedSince"]!, (bool)details["balanceLowerSeen"]!));
    }

    [Fact]
    public async Task A_balance_that_holds_everything_credited_since_shows_that_nothing_left()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);
        Arrives(setup, "dep-1", 30m);
        Arrives(setup, "dep-2", 12.5m);
        await AgeAsync(TimeSpan.FromMinutes(6));

        // 1000 before, 42.5 credited since, 1042.5 now: nothing is missing, and no box is asked for. A box
        // that is sent ticked all the same is not written down as a look nobody was asked for.
        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: true);

        Assert.True(decided.Written, decided.Refusal);
        var details = await DidNotHappenDetailsAsync(row.Id);
        Assert.Equal((1000m, 1042.5m, 42.5m, false),
            ((decimal)details["balanceBefore"]!, (decimal)details["balanceNow"]!, (decimal)details["creditedSince"]!, (bool)details["balanceLowerSeen"]!));
    }

    [Fact]
    public async Task One_unit_short_of_what_was_credited_is_enough_to_ask()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);
        Arrives(setup, "dep-1", 30m);
        setup.Money.SetBalance("USDT", 1029.99m);
        await AgeAsync(TimeSpan.FromMinutes(6));

        var refused = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);

        Assert.True(refused.NeedsBalanceBox);
        Assert.Equal(Hidden(1029.99m, 1000m, 30m), refused.Refusal);
    }

    [Theory]
    [InlineData(DepositState.Settled, true)]
    // Credited and not final yet: an exchange may count it into the balance already.
    [InlineData(DepositState.Processing, true)]
    [InlineData(DepositState.Pending, false)]
    [InlineData(DepositState.Held, false)]
    [InlineData(DepositState.Failed, false)]
    public async Task Only_what_the_exchange_has_credited_counts(DepositState state, bool counts)
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);
        // The exchange lists a deposit of 30, and the balance is the 1000 it was before the request.
        setup.Account.Exchange.Put(setup.Host.Deposit("dep-1", 30m, state: state));
        await AgeAsync(TimeSpan.FromMinutes(6));

        var outcome = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);

        Assert.Equal(!counts, outcome.Written);
        Assert.Equal(counts, outcome.NeedsBalanceBox);
        Assert.Equal(counts ? 30m : null, outcome.CreditedSince);
        if (!counts)
            Assert.Equal(0m, (decimal)(await DidNotHappenDetailsAsync(row.Id))["creditedSince"]!);
    }

    [Fact]
    public async Task Another_asset_and_another_account_do_not_count()
    {
        var setup = await SetupAsync();
        var other = await AddPayingAsync(setup.Host, Store, "whitebit", 500m, uid: "uid-other");
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);
        setup.Account.Exchange.Put(setup.Host.Deposit("dep-btc", 2m, asset: "BTC", networkId: "bitcoin"));
        other.Exchange.Put(setup.Host.Deposit("dep-other", 30m));
        await setup.Host.Reader.ReadAsync(new HistoryRead(setup.Account.AccountKey, setup.Host.Now.AddMinutes(-5), setup.Host.Now, ["BTC", "USDT"]));
        await setup.Host.Reader.ReadAsync(new HistoryRead(other.AccountKey, setup.Host.Now.AddMinutes(-5), setup.Host.Now, ["USDT"]));
        Assert.Equal(2, (await setup.Host.AllDepositsAsync()).Count(d => d.CreditedSeenAt != null));
        await AgeAsync(TimeSpan.FromMinutes(6));

        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);

        Assert.True(decided.Written, decided.Refusal);
        Assert.Equal(0m, (decimal)(await DidNotHappenDetailsAsync(row.Id))["creditedSince"]!);
    }

    [Fact]
    public async Task While_the_balance_is_lower_the_deposits_are_not_asked_for()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));
        var reads = setup.Account.Exchange.DepositQueries.Count;

        var refused = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);

        Assert.True(refused.NeedsBalanceBox);
        Assert.Null(refused.CreditedSince);
        Assert.False(refused.DepositsUncounted);
        Assert.StartsWith("The balance is lower than before the request", refused.Refusal);
        Assert.Equal(reads, setup.Account.Exchange.DepositQueries.Count);
    }

    [Fact]
    public async Task Deposits_that_cannot_be_read_ask_for_the_look_and_never_keep_a_person_from_deciding()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);
        await AgeAsync(TimeSpan.FromMinutes(6));
        var down = new HttpRequestException("The exchange is down.");
        setup.Account.Exchange.DepositsError = down;

        var refused = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);

        Assert.False(refused.Written);
        Assert.True(refused.NeedsBalanceBox);
        Assert.True(refused.DepositsUncounted);
        Assert.Null(refused.CreditedSince);
        Assert.Equal((1000m, 1000m), (refused.BalanceBefore, refused.BalanceNow));
        Assert.Equal(string.Format(CultureInfo.InvariantCulture, SettlementDecisions.DepositsUncountedText, ErrorText.Describe(down)), refused.Refusal);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);

        // The exchange still does not answer: the person has looked, and decides.
        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        var details = await DidNotHappenDetailsAsync(row.Id);
        Assert.Equal(ErrorText.Describe(down), (string?)details["depositsUncounted"]);
        Assert.Equal(JTokenType.Null, details["creditedSince"]!.Type);
        Assert.True((bool)details["balanceLowerSeen"]!);
    }

    [Fact]
    public async Task A_request_sent_before_the_time_of_its_balance_was_kept_asks_for_the_look()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);
        // As a server that was upgraded while the request was open left it.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"BalanceBeforeAt\" = NULL WHERE \"Id\" = '{row.Id}'");
        await AgeAsync(TimeSpan.FromMinutes(6));
        var reads = setup.Account.Exchange.DepositQueries.Count;

        var refused = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);

        Assert.True(refused.NeedsBalanceBox);
        Assert.True(refused.DepositsUncounted);
        Assert.Equal(string.Format(CultureInfo.InvariantCulture, SettlementDecisions.DepositsUncountedText, CreditedSince.UndatedText), refused.Refusal);
        // Nothing can be counted without that time, so nothing is asked of the exchange.
        Assert.Equal(reads, setup.Account.Exchange.DepositQueries.Count);

        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
    }

    [Fact]
    public async Task A_payment_the_exchange_dates_later_than_this_servers_clock_counts_as_well()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        var left = setup.Money.Balance("USDT");
        await AgeAsync(TimeSpan.FromMinutes(6));
        // The exchange's clock is ninety seconds ahead of this server's: it dates the payment it has just
        // credited later than this server's now.
        setup.Account.Exchange.Put(setup.Host.Deposit("dep-1", 30m, timestamp: setup.Host.Now.AddSeconds(90)));
        setup.Money.SetBalance("USDT", left + 30m);

        var refused = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);

        Assert.True(refused.NeedsBalanceBox);
        Assert.Equal((1000m, left + 30m, 30m), (refused.BalanceBefore, refused.BalanceNow, refused.CreditedSince));
        // The read ends as much later as an exchange's clock may differ from this server's.
        Assert.Equal(setup.Host.Now + DepositAttributor.ClockSkew, setup.Account.Exchange.DepositQueries[^1].To);
    }

    [Fact]
    public async Task A_payment_the_exchange_reported_long_before_the_request_and_credited_after_it_is_found()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        var left = setup.Money.Balance("USDT");
        await AgeAsync(TimeSpan.FromMinutes(6));
        // The exchange lists the payment under the time it first saw it, ninety minutes ago, when it was
        // waiting for its confirmations. No read of this server has returned it. It is credited now.
        setup.Account.Exchange.Put(setup.Host.Deposit("dep-1", 30m, timestamp: setup.Host.Now.AddMinutes(-90)));
        setup.Money.SetBalance("USDT", left + 30m);

        var refused = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);

        Assert.True(refused.NeedsBalanceBox);
        Assert.Equal((1000m, left + 30m, 30m), (refused.BalanceBefore, refused.BalanceNow, refused.CreditedSince));
        // The read began that much before the balance was read, and not at the request.
        var aged = await RowAsync(row.Id);
        Assert.True(setup.Account.Exchange.DepositQueries[^1].From <= aged.BalanceBeforeAt - CreditedSince.Reach);
    }

    [Fact]
    public async Task On_an_account_that_became_a_main_account_nothing_can_be_counted_and_the_look_is_asked_for()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);
        // The owner made the account a main account while the request was open. A payment still arrives
        // there, and nothing that arrives on a main account is stored.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"Role\" = 'Main', \"PayPayouts\" = false WHERE \"Id\" = '{setup.Account.Id}'");
        Arrives(setup, "dep-1", 30m);
        await AgeAsync(TimeSpan.FromMinutes(6));

        var refused = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);

        Assert.False(refused.Written);
        Assert.True(refused.NeedsBalanceBox);
        Assert.True(refused.DepositsUncounted);
        Assert.Null(refused.CreditedSince);
        Assert.Equal((1000m, 1030m), (refused.BalanceBefore, refused.BalanceNow));
        Assert.Equal(string.Format(CultureInfo.InvariantCulture, SettlementDecisions.DepositsUncountedText, CreditedSince.NotKeptText), refused.Refusal);
        Assert.Empty(await setup.Host.AllDepositsAsync());
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);

        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        var details = await DidNotHappenDetailsAsync(row.Id);
        Assert.Equal(CreditedSince.NotKeptText, (string?)details["depositsUncounted"]);
        Assert.True((bool)details["balanceLowerSeen"]!);
    }

    // ---- The page -------------------------------------------------------------------------------

    [Fact]
    public async Task The_page_shows_what_was_credited_since_the_request_and_what_the_balance_would_be_without_it()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        var left = setup.Money.Balance("USDT");
        Arrives(setup, "dep-1", 30m);
        await AgeAsync(TimeSpan.FromMinutes(6));
        var (page, _) = await WithdrawalPageAsync(setup, row.Id);

        var controller = PayoutPage(setup);
        var result = await controller.DidNotHappen(row.Id, page.Seen, false, null);
        var (asked, view) = await WithdrawalPageAsync(setup, row.Id, result, controller);

        Assert.True(asked.FollowUp is { NeedsBalanceBox: true, FailedAtExchange: false, DepositsUncounted: false });
        Assert.Equal((1000m, left + 30m, 30m, 1030m),
            (asked.FollowUp!.BalanceBefore, asked.FollowUp.BalanceNow, asked.FollowUp.CreditedSince, asked.FollowUp.BalanceExpected));
        Assert.Contains($"Before the request: 1000. Now: {Digits.Plain(left + 30m)}.", view.TextOf("#BalanceBox"));
        Assert.Equal("Credited to the account since the request: 30. Without the request the balance would be at least: 1030.", view.TextOf("#CreditedSince"));
        Assert.False(view.Has("#DepositsUncounted"));
        // The balance is not lower than before, so the box does not have the person say that it is.
        Assert.Contains("I have looked at the withdrawal history of OKX. This request is not there. What the balance lacks left the account for another reason.",
            view.TextOf("#BalanceBox"));
        Assert.DoesNotContain("The balance is lower for another reason.", view.TextOf("#BalanceBox"));
        Assert.Contains(Hidden(left + 30m, 1000m, 30m), view.TextOf("#WithdrawalErrors"));
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);

        var ticked = PayoutPage(setup);
        Pages.Redirect(await ticked.DidNotHappen(row.Id, asked.FollowUp.Seen, true, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("The withdrawal is settled as not sent.", Pages.StatusText(ticked));
        Assert.Equal(PayoutWithdrawalState.NotSent, (await RowAsync(row.Id)).State);
        Assert.Equal(30m, (decimal)(await DidNotHappenDetailsAsync(row.Id))["creditedSince"]!);
    }

    [Fact]
    public async Task The_page_says_so_when_what_was_credited_since_the_request_could_not_be_counted()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);
        await AgeAsync(TimeSpan.FromMinutes(6));
        var (page, _) = await WithdrawalPageAsync(setup, row.Id);
        setup.Account.Exchange.DepositsError = new HttpRequestException("The exchange is down.");

        var controller = PayoutPage(setup);
        var result = await controller.DidNotHappen(row.Id, page.Seen, false, null);
        var (asked, view) = await WithdrawalPageAsync(setup, row.Id, result, controller);

        Assert.True(asked.FollowUp is { NeedsBalanceBox: true, DepositsUncounted: true, CreditedSince: null, BalanceExpected: null });
        Assert.Contains("Before the request: 1000. Now: 1000.", view.TextOf("#BalanceBox"));
        Assert.Equal("What was credited to the account since the request could not be counted.", view.TextOf("#DepositsUncounted"));
        Assert.False(view.Has("#CreditedSince"));
        // Nothing shows that the balance lacks anything, so the box has the person say only what they saw.
        Assert.Contains("I have looked at the withdrawal history of OKX. This request is not there.", view.TextOf("#BalanceBox"));
        Assert.DoesNotContain("for another reason", view.TextOf("#BalanceBox"));
        Assert.Contains("could not be counted (The exchange could not be reached.)", view.TextOf("#WithdrawalErrors"));

        var ticked = PayoutPage(setup);
        Pages.Redirect(await ticked.DidNotHappen(row.Id, asked.FollowUp!.Seen, true, null), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("The withdrawal is settled as not sent.", Pages.StatusText(ticked));
        Assert.Equal(PayoutWithdrawalState.NotSent, (await RowAsync(row.Id)).State);
    }

    // ---- The lookups of the worker --------------------------------------------------------------

    [Fact]
    public async Task Two_lookups_that_find_nothing_write_down_that_what_was_credited_may_hide_the_withdrawal()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(LostAndNotListed);
        await PassAsync(setup);
        Arrives(setup, "dep-1", 30m);
        Assert.True(setup.Money.Balance("USDT") > 1000m);

        for (var i = 0; i < 4; i++)
        {
            await AgeAsync(TimeSpan.FromMinutes(6));
            await PassAsync(setup);
        }

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Unknown, row.State);
        Assert.True(PayoutWithdrawals.HasAbsenceEvidence(row));
        Assert.StartsWith("OKX did not list this withdrawal at ", row.Error);
        Assert.EndsWith(PayoutWithdrawals.BalanceHiddenText, row.Error);
        Assert.Equal(MoneyRequests.UnknownNeedsPersonText, PayoutWithdrawals.NeedsDecision(row, setup.Host.Now));
        // Written once: the lookups that follow ask the exchange for no deposits.
        var reads = setup.Account.Exchange.DepositQueries.Count;
        await AgeAsync(TimeSpan.FromMinutes(6));
        await PassAsync(setup);
        Assert.Equal(reads, setup.Account.Exchange.DepositQueries.Count);
        Assert.Single(setup.Money.Calls);
    }

    [Fact]
    public async Task Without_a_read_of_the_deposits_two_lookups_write_nothing_down_and_the_next_one_asks_again()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.NotHappened);
        await PassAsync(setup);
        setup.Account.Exchange.DepositsError = new HttpRequestException("The exchange is down.");

        for (var i = 0; i < 4; i++)
        {
            await AgeAsync(TimeSpan.FromMinutes(6));
            await PassAsync(setup);
        }
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Unknown, row.State);
        Assert.NotNull(row.AbsentSeenAt);
        Assert.False(PayoutWithdrawals.HasAbsenceEvidence(row));

        setup.Account.Exchange.DepositsError = null;
        for (var i = 0; i < 3; i++)
        {
            await AgeAsync(TimeSpan.FromMinutes(30));
            await PassAsync(setup);
        }
        row = await RowAsync(row.Id);
        Assert.True(PayoutWithdrawals.HasAbsenceEvidence(row));
        Assert.EndsWith(PayoutWithdrawals.BalanceNotLowerText, row.Error);
        Assert.Single(setup.Money.Calls);
    }

    [Fact]
    public async Task For_a_request_without_the_time_of_its_balance_two_lookups_do_not_say_that_the_balance_is_not_lower()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.NotHappened);
        await PassAsync(setup);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"BalanceBeforeAt\" = NULL WHERE \"Id\" = '{started.RowId}'");

        for (var i = 0; i < 4; i++)
        {
            await AgeAsync(TimeSpan.FromMinutes(6));
            await PassAsync(setup);
        }

        var row = await RowAsync(started.RowId!);
        Assert.True(PayoutWithdrawals.HasAbsenceEvidence(row));
        Assert.EndsWith(PayoutWithdrawals.BalanceHiddenText, row.Error);
    }

    // ---- The time the balance was read at -------------------------------------------------------

    [Fact]
    public async Task The_time_of_the_balance_before_is_the_databases_and_goes_when_the_balance_goes()
    {
        var setup = await SetupAsync();
        var before = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        Assert.Equal(1000m, row.BalanceBefore);
        // Taken before the exchange was asked for the balance, which was before the request was sent.
        Assert.InRange(row.BalanceBeforeAt!.Value, before, row.RequestedAt!.Value);
    }

    [Fact]
    public async Task A_request_that_did_not_leave_in_time_goes_back_to_the_queue_without_its_balance_and_its_time()
    {
        var stepped = new SteppedDatabase(database);
        var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(stepped));
        await SyncAsync(host);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        var setup = new Setup(host, await AddPayingAsync(host, Store, "okx", 1000m));
        var started = await StartAsync(setup, "p1", 25m);
        // The check right before the call finds the request eleven seconds old by the database's clock.
        stepped.BeforeNextQuery(t => t.Contains("now() - w.\"RequestedAt\""),
            () => database.ExecuteAsync(
                $"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"RequestedAt\" = \"RequestedAt\" - interval '11 seconds' WHERE \"Id\" = '{started.RowId}'"));

        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Queued, row.State);
        Assert.Empty(setup.Money.Calls);
        Assert.Null(row.RequestedAt);
        Assert.Null(row.BalanceBefore);
        Assert.Null(row.BalanceBeforeAt);

        // Queued again, it is sent the next time, with a balance read anew and the time of that read.
        await PassAsync(setup);
        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        Assert.Equal(1000m, row.BalanceBefore);
        Assert.NotNull(row.BalanceBeforeAt);
        Assert.Single(setup.Money.Calls);
        Assert.Empty(setup.Money.Violations);
    }
}
