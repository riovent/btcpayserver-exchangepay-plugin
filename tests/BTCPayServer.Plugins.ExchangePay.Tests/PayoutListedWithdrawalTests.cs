using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// "It happened" with the exchange's id: the withdrawal the exchange lists under the id is held against
/// the payout's request. An id that fits by its amount can be the id of a similar withdrawal, and a payout
/// that was not paid must not be booked as paid by it.
/// </summary>
public sealed partial class PayoutWithdrawalTests
{
    private const string OtherTronAddress = "TXLAQ63Xg1NAzckPwKHvzw7CSEmLMEqcdj";

    private async Task<List<DecisionData>> HappenedDecisionsAsync(string rowId) =>
        (await DecisionsAsync(rowId)).Where(d => d.Action == PayoutWithdrawals.HappenedAction).ToList();

    [Fact]
    public async Task The_id_of_the_withdrawal_another_request_of_this_server_made_is_refused_and_the_request_named()
    {
        var setup = await SetupAsync();
        // The first request was settled as not sent, and its withdrawal had left the account all the same.
        var first = await NotSentAsync(setup);
        // The second request for the same payout never reached the exchange.
        var second = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m, looked: true));
        Assert.Equal(PayoutStartOutcome.Started, second.Outcome);
        setup.Money.Next(MoneyScript.NotHappened);
        await PassAsync(setup);
        var row = await RowAsync(second.RowId!);
        Assert.Equal(PayoutWithdrawalState.Unknown, row.State);
        await AgeAsync(TimeSpan.FromMinutes(6));

        // The first withdrawal turns up in the exchange's history: the same asset, address and amount.
        setup.Money.Change(first.ClientId, r =>
        {
            r.NeverListed = false;
            r.WithdrawalState = WithdrawalState.Completed;
        });
        var idOfFirst = setup.Money.Requests.Single(r => r.ClientId == first.ClientId).Id;
        Assert.Null((await RowAsync(first.Id)).ExternalId);

        var refused = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, idOfFirst);
        Assert.Equal("The exchange lists this withdrawal as made by another request of this payout, not by this request.", refused.Refusal);
        Assert.False(refused.Written || refused.NeedsDifferenceBox || refused.NeedsWord);
        // It is not a difference in writing: a tick does not take it.
        var ticked = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, idOfFirst, differenceSeen: true);
        Assert.Equal(refused.Refusal, ticked.Refusal);
        Assert.False(ticked.Written || ticked.NeedsDifferenceBox);

        // Another payout's request is named by its payout, and another store's is not named.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"PayoutId\" = 'pOther' WHERE \"Id\" = '{first.Id}'");
        Assert.Equal("The exchange lists this withdrawal as made by the request of payout pOther, not by this request.",
            (await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, idOfFirst)).Refusal);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"StoreId\" = 'store-of-another' WHERE \"Id\" = '{first.Id}'");
        Assert.Equal("The exchange lists this withdrawal as made by a request another store made with this exchange account, not by this request.",
            (await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, idOfFirst)).Refusal);

        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Unknown, (string?)null), (row.State, row.ExternalId));
        Assert.Empty(await HappenedDecisionsAsync(row.Id));
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);

        // The request itself can still be closed for what it is: it did not happen.
        var closed = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: false);
        Assert.True(closed.Written, closed.Refusal);
        Assert.Equal(PayoutWithdrawalState.NotSent, (await RowAsync(row.Id)).State);
        Assert.Empty(setup.Money.Violations);
    }

    public static TheoryData<string, string, string?, string?, string, string> OtherWithdrawals => new()
    {
        // What differs, then the withdrawal as the exchange lists it (asset, address, memo, client id), then the sentence.
        { "Address", "USDT", OtherTronAddress, null, "", $"The exchange lists this withdrawal as sent to {OtherTronAddress}. This request is for {TronAddress}." },
        { "Address", "USDT", TronAddress + "x9", null, "", $"The exchange lists this withdrawal as sent to {TronAddress}x9. This request is for {TronAddress}." },
        { "Asset", "USDC", TronAddress, null, "", "The exchange lists this id for a withdrawal of USDC. This request is for USDT." },
        { "Memo", "USDT", TronAddress, "77", "", "The exchange lists this withdrawal with the memo 77. This request has no memo." },
        { "Memo", "USDT", TronAddress + "?memo=77", null, "", $"The exchange lists this withdrawal as sent to {TronAddress}?memo=77. This request is for {TronAddress} without a memo." },
        { "ClientId", "USDT", TronAddress, null, "another-tool-7", "The exchange lists this withdrawal under the id another-tool-7 of the request that made it. This request's id is {0}." }
    };

    [Theory]
    [MemberData(nameof(OtherWithdrawals))]
    public async Task A_withdrawal_that_says_something_else_than_the_request_is_settled_only_once_a_person_has_seen_the_difference(
        string differs, string asset, string address, string? memo, string clientId, string sentence)
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);
        await AgeAsync(TimeSpan.FromMinutes(6));
        // A withdrawal of the same amount that no request of this server made: by hand on the exchange's pages, or by another tool.
        setup.Money.Foreign("wd-hand", asset, 25m, address, memo, clientId);

        var asked = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, " wd-hand ", note: "from the history");
        Assert.True(asked.NeedsDifferenceBox);
        Assert.False(asked.Written || asked.NeedsWord || asked.NeedsBalanceBox);
        Assert.Equal(string.Format(sentence, row.ClientId), asked.Refusal);
        Assert.Equal((PayoutWithdrawalState.Unknown, (string?)null), ((await RowAsync(row.Id)).State, (await RowAsync(row.Id)).ExternalId));
        Assert.Empty(await HappenedDecisionsAsync(row.Id));
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);

        // The person compared the two at the exchange and says that it is this payout's withdrawal.
        var decided = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, "wd-hand", differenceSeen: true, note: "from the history");
        Assert.True(decided.Written, decided.Refusal);
        Assert.False(decided.NeedsDifferenceBox);
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, "wd-hand"), (row.State, row.ExternalId));
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        // What was seen stays with the decision.
        var decision = Assert.Single(await HappenedDecisionsAsync(row.Id));
        Assert.Contains($"\"differs\": \"{differs}\"", decision.Details);
        Assert.Contains("\"differenceSeen\": true", decision.Details);
        Assert.Equal("from the history", decision.Note);
        Assert.Null(await HolderAsync(setup));
        Assert.Empty(setup.Money.Violations);
    }

    public static TheoryData<string, string?, string?, string?, string?> SameWithdrawalWrittenAnotherWay => new()
    {
        // The entry as the exchange lists it: asset, address, memo, client id. Null: as it was requested. Empty: the entry does not say it.
        { "as it was requested", null, null, null, null },
        { "without the id of its request", null, null, null, "" },
        { "the asset in small letters", "usdt", null, null, "" },
        { "the chain in front of the address", null, "tron:" + TronAddress, null, "" },
        { "the address in other letters", null, "tjrywwfs9wtfgzg3jbrvrifbnfcug5tdec", null, "" },
        { "an entry that says nothing", "", "", "", "" },
        // Under the id of this request it is this request's withdrawal, whatever else the entry says.
        { "renamed by the exchange", "USDT0", "T-written-in-a-way-of-its-own", "none", null }
    };

    [Theory]
    [MemberData(nameof(SameWithdrawalWrittenAnotherWay))]
    public async Task The_request_s_own_withdrawal_is_settled_without_a_question_however_the_exchange_writes_it(
        string written, string? asset, string? address, string? memo, string? clientId)
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));
        setup.Money.Change(row.ClientId, r =>
        {
            r.NeverListed = false;
            r.WithdrawalState = WithdrawalState.Completed;
            (r.ListedAsset, r.ListedAddress, r.ListedMemo, r.ListedClientId) = (asset, address, memo, clientId);
        });
        var own = setup.Money.Requests.Single(r => r.ClientId == row.ClientId).Id;

        var decided = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, own);

        Assert.True(decided.Written, $"{written}: {decided.Refusal}");
        Assert.False(decided.NeedsDifferenceBox);
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, own), (row.State, row.ExternalId));
        var decision = Assert.Single(await HappenedDecisionsAsync(row.Id));
        Assert.Contains("\"differs\": null", decision.Details);
        Assert.Contains("\"differenceSeen\": false", decision.Details);
    }

    [Fact]
    public async Task A_tick_that_no_difference_called_for_is_not_recorded_as_a_difference_seen()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));
        setup.Money.Change(row.ClientId, r => r.NeverListed = false);
        var own = setup.Money.Requests.Single(r => r.ClientId == row.ClientId).Id;

        var decided = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, own, differenceSeen: true);

        Assert.True(decided.Written, decided.Refusal);
        Assert.Contains("\"differenceSeen\": false", Assert.Single(await HappenedDecisionsAsync(row.Id)).Details);
    }

    [Fact]
    public async Task The_amount_and_an_id_another_request_has_are_checked_before_the_difference_is_asked_about()
    {
        var setup = await SetupAsync();
        var other = await StartAsync(setup, "pB", 25m);
        await PassAsync(setup);
        var idOfOther = (await RowAsync(other.RowId!)).ExternalId!;
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);
        await AgeAsync(TimeSpan.FromMinutes(6));

        // Another address and too much: the amount is what is said, and no box is offered for it.
        setup.Money.Foreign("wd-big", "USDT", 60m, OtherTronAddress);
        var misfit = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, "wd-big", differenceSeen: true);
        Assert.StartsWith("The exchange reports 60 USDT for this withdrawal", misfit.Refusal);
        Assert.False(misfit.NeedsDifferenceBox || misfit.Written);

        // The id of payout pB's withdrawal, which the exchange lists under pB's request: it is taken.
        var taken = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, idOfOther, differenceSeen: true);
        Assert.Equal("This id already belongs to payout pB.", taken.Refusal);
        Assert.False(taken.NeedsDifferenceBox || taken.Written);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);
        Assert.Empty(await HappenedDecisionsAsync(row.Id));
    }

    [Fact]
    public async Task The_page_shows_the_difference_and_settles_the_withdrawal_only_with_its_box_ticked()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);
        await AgeAsync(TimeSpan.FromMinutes(6));
        setup.Money.Foreign("wd-hand", "USDT", 25m, OtherTronAddress);
        var (page, _) = await WithdrawalPageAsync(setup, row.Id);

        var controller = PayoutPage(setup);
        var result = await controller.Happened(row.Id, page.Seen, " wd-hand ", false, "from the history");
        var (asked, view) = await WithdrawalPageAsync(setup, row.Id, result, controller);
        Assert.True(asked.FollowUp is { NeedsDifferenceBox: true, NeedsWord: false, NeedsBalanceBox: false, ExternalId: "wd-hand", Note: "from the history" });
        Assert.Contains($"The exchange lists this withdrawal as sent to {OtherTronAddress}. This request is for {TronAddress}.", view.TextOf("#WithdrawalErrors"));
        Assert.Contains("Open the withdrawal with this id at OKX and compare it with the withdrawal on this page", view.TextOf("#DifferenceBox"));
        Assert.Contains("Settling it here would mark a payout as paid that was not.", view.TextOf("#DifferenceBox"));
        Assert.Contains("I have compared the two at OKX. It is the withdrawal of this payout, written another way.", view.TextOf("#DifferenceBox"));
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/{row.Id}/happened", view.Attribute("#DifferenceBox form", "action"));
        Assert.Equal("wd-hand", view.Attribute("#DifferenceBox input[name=externalId]", "value"));
        Assert.Equal("from the history", view.Attribute("#DifferenceBox input[name=note]", "value"));
        Assert.Equal(asked.FollowUp!.Seen.ToString(System.Globalization.CultureInfo.InvariantCulture), view.Attribute("#DifferenceBox input[name=seen]", "value"));
        Assert.Equal("true", view.Attribute("#DifferenceBox input[name=differenceSeen]", "value"));
        Assert.NotNull(view.Attribute("#DifferenceBox input[name=differenceSeen]", "required"));
        Assert.False(view.Has("#BalanceBox") || view.Has("#ByWord"));
        Assert.Empty(view.DeadEnds);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);

        // Sent again without the tick, the page asks again.
        var again = PayoutPage(setup);
        var (unticked, _) = await WithdrawalPageAsync(setup, row.Id, await again.Happened(row.Id, asked.FollowUp.Seen, asked.FollowUp.ExternalId, false, null), again);
        Assert.True(unticked.FollowUp is { NeedsDifferenceBox: true });
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);

        var ticked = PayoutPage(setup);
        Pages.Redirect(await ticked.Happened(row.Id, asked.FollowUp.Seen, asked.FollowUp.ExternalId, true, asked.FollowUp.Note),
            nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("The withdrawal is settled as the exchange shows it.", Pages.StatusText(ticked));
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, "wd-hand"), (row.State, row.ExternalId));
        var decision = Assert.Single(await HappenedDecisionsAsync(row.Id));
        Assert.Equal((Pages.UserId, "from the history"), (decision.UserId, decision.Note));
        Assert.Contains("\"differs\": \"Address\"", decision.Details);
    }
}
