using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The page of a run, for a request nobody knows the outcome of on an account that received a payment
/// since: the box shows what was credited and what the balance would be without the request.
/// </summary>
public sealed partial class SettlementPagesTests
{
    [Fact]
    public async Task The_page_of_a_run_shows_what_was_credited_since_the_request_when_it_may_hide_a_sale()
    {
        await using var setup = await SetupAsync();
        // The exchange made the sale and lists it nowhere. Then a customer pays 30.
        var step = await UnknownSaleAsync(setup, MoneyScript.Lost with { NeverListed = true });
        setup.Account.Exchange.Put(setup.Host.Deposit("dep-2", 30m));
        setup.Money.SetBalance("USDT", setup.Money.Balance("USDT") + 30m);
        var seen = (await RunPageAsync(setup.Host, step.RunId)).Steps.Single().Seen;

        var controller = Controller(setup.Host);
        var result = await controller.StepDidNotHappen(step.RunId, step.Id, seen, balanceLowerSeen: false, null);
        var asked = Pages.Model<SettlementRunViewModel>(result);
        Assert.True(asked.FollowUp is { NeedsBalanceBox: true, FailedAtExchange: false, DepositsUncounted: false });
        Assert.Equal((25m, 30m, 30m, 55m),
            (asked.FollowUp!.BalanceBefore, asked.FollowUp.BalanceNow, asked.FollowUp.CreditedSince, asked.FollowUp.BalanceExpected));
        var page = await RenderRunAsync(setup.Host, step.RunId, result, controller);
        Assert.Contains("Before the request: 25. Now: 30.", page.TextOf("#BalanceBox"));
        Assert.Equal("Credited to the account since the request: 30. Without the request the balance would be at least: 55.", page.TextOf("#CreditedSince"));
        Assert.False(page.Has("#DepositsUncounted"));
        Assert.Contains("but 30 was credited to the account since then: without the request it would be 55 or more.", page.TextOf("#RunErrors"));
        Assert.Equal(SettlementStepState.Unknown, (await StepAsync(step.RunId)).State);

        var decided = Controller(setup.Host);
        Pages.Redirect(await decided.StepDidNotHappen(step.RunId, step.Id, seen, balanceLowerSeen: true, null), "Run");
        Assert.Contains("The request is settled as not sent.", Pages.StatusText(decided));
        Assert.Equal(SettlementStepState.NotSent, (await StepAsync(step.RunId)).State);
    }

    [Fact]
    public async Task The_page_of_a_run_says_so_when_what_was_credited_since_the_request_could_not_be_counted()
    {
        await using var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.NotHappened);
        var seen = (await RunPageAsync(setup.Host, step.RunId)).Steps.Single().Seen;
        setup.Account.Exchange.DepositsError = new HttpRequestException("The exchange is down.");

        var controller = Controller(setup.Host);
        var result = await controller.StepDidNotHappen(step.RunId, step.Id, seen, balanceLowerSeen: false, null);
        var asked = Pages.Model<SettlementRunViewModel>(result);
        Assert.True(asked.FollowUp is { NeedsBalanceBox: true, DepositsUncounted: true, CreditedSince: null, BalanceExpected: null });
        var page = await RenderRunAsync(setup.Host, step.RunId, result, controller);
        Assert.Contains("Before the request: 25. Now: 25.", page.TextOf("#BalanceBox"));
        Assert.Equal("What was credited to the account since the request could not be counted.", page.TextOf("#DepositsUncounted"));
        Assert.False(page.Has("#CreditedSince"));
        Assert.Contains("could not be counted (The exchange could not be reached.)", page.TextOf("#RunErrors"));
        Assert.Equal(SettlementStepState.Unknown, (await StepAsync(step.RunId)).State);

        // The exchange still does not answer: the person has looked, and decides.
        var decided = Controller(setup.Host);
        Pages.Redirect(await decided.StepDidNotHappen(step.RunId, step.Id, seen, balanceLowerSeen: true, null), "Run");
        Assert.Contains("The request is settled as not sent.", Pages.StatusText(decided));
        Assert.Equal(SettlementStepState.NotSent, (await StepAsync(step.RunId)).State);
    }
}
