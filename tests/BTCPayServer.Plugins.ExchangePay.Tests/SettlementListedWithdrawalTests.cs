using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// "It happened" with the exchange's id for a transfer to the main account: the withdrawal the exchange
/// lists under the id is held against the request, as it is for the withdrawal of a payout. Money that
/// did not leave must not be booked as sent on the id of a similar withdrawal.
/// </summary>
public sealed partial class SettlementForwardingTests
{
    private const string OtherTron = "TXLAQ63Xg1NAzckPwKHvzw7CSEmLMEqcdj";

    /// <summary>A transfer of 99 USDT to the main account whose request got no answer, as old as a person may settle it.</summary>
    private async Task<SettlementStepData> UnknownTransferAsync(Setup setup, MoneyScript script)
    {
        await PaidAsync(setup, "dep-1", 100m);
        setup.Money.Next(script);
        await PassAsync(setup);
        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal((SettlementStepKind.Withdraw, SettlementStepState.Unknown, 99m), (step.Kind, step.State, step.Amount));
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"RequestedAt\" = now() - interval '6 minutes' WHERE \"Id\" = '{step.Id}'");
        return Assert.Single(await StepsAsync(run.Id));
    }

    private async Task<SettlementStepData> StepOfAsync(SettlementStepData step) =>
        (await StepsAsync(step.RunId)).Single(s => s.Id == step.Id);

    [Fact]
    public async Task A_transfer_is_not_settled_by_the_id_of_a_withdrawal_another_request_of_this_server_made()
    {
        var setup = await UnconfirmedAsync();
        var step = await UnknownTransferAsync(setup, MoneyScript.NotHappened);
        // An earlier run's withdrawal and a payout's withdrawal, both settled without the exchange's id.
        await using (var db = database.CreateContext())
        {
            db.AddRange(
                new SettlementRunData
                {
                    Id = "run-earlier", StoreId = Store, AccountId = setup.Account.Id, AccountKey = setup.Account.AccountKey, HoldKey = setup.Account.AccountKey,
                    Kind = SettlementRunKind.Forward, Asset = "USDT", PoolId = "pool-earlier", Amount = 99m, ReservedAmount = 0m,
                    State = SettlementRunState.Failed, CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start, FinishedAt = TestHost.Start
                },
                new SettlementStepData
                {
                    Id = "step-earlier", RunId = "run-earlier", Seq = 1, Kind = SettlementStepKind.Withdraw, ClientId = "client-step-earlier", Asset = "USDT",
                    Amount = 99m, State = SettlementStepState.NotSent, CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start
                },
                new PayoutWithdrawalData
                {
                    Id = "payout-row", PayoutId = "pEarlier", StoreId = Store, AccountId = setup.Account.Id, AccountKey = setup.Account.AccountKey,
                    HoldKey = setup.Account.AccountKey, Asset = "USDT", NetworkId = "tron", Chain = "TRX", Address = step.Address!, PayoutAmount = 99m,
                    RequestAmount = 99m, ConfirmedFee = 1m, FeeMode = PayoutFeeMode.OnTop, ClientId = "client-payout-row",
                    State = PayoutWithdrawalState.NotSent, StartedBy = User, CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start, FinishedAt = TestHost.Start
                });
            await db.SaveChangesAsync();
        }
        // Both turn up in the exchange's history, to the same address and of the same amount as this transfer.
        setup.Money.Foreign("wd-of-run", "USDT", 99m, step.Address, clientId: "client-step-earlier");
        setup.Money.Foreign("wd-of-payout", "USDT", 99m, step.Address, clientId: "client-payout-row");

        var ofRun = await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, "wd-of-run");
        Assert.Equal("The exchange lists this withdrawal as made by a request of run run-earlier, not by this request.", ofRun.Refusal);
        Assert.False(ofRun.Written || ofRun.NeedsDifferenceBox || ofRun.NeedsWord);
        var ofPayout = await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, "wd-of-payout", differenceSeen: true);
        Assert.Equal("The exchange lists this withdrawal as made by the request of payout pEarlier, not by this request.", ofPayout.Refusal);
        Assert.False(ofPayout.Written || ofPayout.NeedsDifferenceBox);

        // Another request of the same run, and another store's request, which is not named.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"RunId\" = '{step.RunId}', \"Seq\" = 9 WHERE \"Id\" = 'step-earlier'");
        Assert.Equal("The exchange lists this withdrawal as made by another request of this run, not by this request.",
            (await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, "wd-of-run", differenceSeen: true)).Refusal);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"StoreId\" = 'store-of-another' WHERE \"Id\" = 'payout-row'");
        Assert.Equal("The exchange lists this withdrawal as made by a request another store made with this exchange account, not by this request.",
            (await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, "wd-of-payout")).Refusal);

        Assert.Equal((SettlementStepState.Unknown, (string?)null), ((await StepOfAsync(step)).State, (await StepOfAsync(step)).ExternalId));
        Assert.Empty(await DecisionsAsync(SettlementDecisions.StepHappenedAction));
        Assert.Empty(setup.Money.Violations);
    }

    public static TheoryData<string, string, string?, string?, string, string> OtherWithdrawals => new()
    {
        // What differs, then the withdrawal as the exchange lists it (asset, address, memo, client id), then the sentence
        // ({0}: the address of the request, {1}: its client id).
        { "Address", "USDT", OtherTron, null, "", "The exchange lists this withdrawal as sent to " + OtherTron + ". This request is for {0}." },
        { "Asset", "USDC", null, null, "", "The exchange lists this id for a withdrawal of USDC. This request is for USDT." },
        { "Memo", "USDT", null, "77", "", "The exchange lists this withdrawal with the memo 77. This request has no memo." },
        { "ClientId", "USDT", null, null, "another-tool-7", "The exchange lists this withdrawal under the id another-tool-7 of the request that made it. This request's id is {1}." }
    };

    [Theory]
    [MemberData(nameof(OtherWithdrawals))]
    public async Task A_transfer_is_settled_by_a_withdrawal_that_says_something_else_only_once_a_person_has_seen_the_difference(
        string differs, string asset, string? address, string? memo, string clientId, string sentence)
    {
        var setup = await UnconfirmedAsync();
        var step = await UnknownTransferAsync(setup, MoneyScript.NotHappened);
        setup.Money.Foreign("wd-hand", asset, 99m, address ?? step.Address, memo, clientId);

        var asked = await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, " wd-hand ", note: "from the history");
        Assert.True(asked.NeedsDifferenceBox);
        Assert.False(asked.Written || asked.NeedsWord || asked.NeedsBalanceBox);
        Assert.Equal(string.Format(sentence, step.Address, step.ClientId), asked.Refusal);
        Assert.Equal((SettlementStepState.Unknown, (string?)null), ((await StepOfAsync(step)).State, (await StepOfAsync(step)).ExternalId));
        Assert.Empty(await DecisionsAsync(SettlementDecisions.StepHappenedAction));

        var decided = await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, "wd-hand", differenceSeen: true, note: "from the history");
        Assert.True(decided.Written, decided.Refusal);
        Assert.False(decided.NeedsDifferenceBox);
        var stored = await StepOfAsync(step);
        Assert.Equal((SettlementStepState.Done, "wd-hand", decided.DecisionId), (stored.State, stored.ExternalId, stored.DecisionId));
        var decision = Assert.Single(await DecisionsAsync(SettlementDecisions.StepHappenedAction));
        Assert.Contains($"\"differs\": \"{differs}\"", decision.Details);
        Assert.Contains("\"differenceSeen\": true", decision.Details);
        Assert.Equal("from the history", decision.Note);
        Assert.Empty(setup.Money.Violations);
        await AssertInvariantsAsync();
    }

    public static TheoryData<string, string?, string?, string?, string?> SameWithdrawalWrittenAnotherWay => new()
    {
        // The entry as the exchange lists it: asset, address ({0}: the requested one), memo, client id.
        // Null: as it was requested. Empty: the entry does not say it.
        { "as it was requested", null, null, null, null },
        { "without the id of its request", null, null, null, "" },
        { "the asset in small letters", "usdt", null, null, "" },
        { "the chain in front of the address", null, "tron:{0}", null, "" },
        { "an entry that says nothing", "", "", "", "" },
        { "renamed by the exchange", "USDT0", "T-written-in-a-way-of-its-own", "none", null }
    };

    [Theory]
    [MemberData(nameof(SameWithdrawalWrittenAnotherWay))]
    public async Task A_transfer_s_own_withdrawal_is_settled_without_a_question_however_the_exchange_writes_it(
        string written, string? asset, string? address, string? memo, string? clientId)
    {
        var setup = await UnconfirmedAsync();
        var step = await UnknownTransferAsync(setup, MoneyScript.Lost with { NeverListed = true, WithdrawalState = WithdrawalState.Completed });
        setup.Money.Change(step.ClientId!, r =>
        {
            r.NeverListed = false;
            (r.ListedAsset, r.ListedAddress, r.ListedMemo, r.ListedClientId) = (asset, address is null ? null : string.Format(address, step.Address), memo, clientId);
        });
        var own = Assert.Single(Withdrawals(setup)).Id;

        var decided = await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, own);

        Assert.True(decided.Written, $"{written}: {decided.Refusal}");
        Assert.False(decided.NeedsDifferenceBox);
        var stored = await StepOfAsync(step);
        Assert.Equal((SettlementStepState.Done, own), (stored.State, stored.ExternalId));
        var decision = Assert.Single(await DecisionsAsync(SettlementDecisions.StepHappenedAction));
        Assert.Contains("\"differs\": null", decision.Details);
        Assert.Contains("\"differenceSeen\": false", decision.Details);
    }

    [Fact]
    public async Task The_run_page_shows_the_difference_and_settles_the_transfer_only_with_its_box_ticked()
    {
        var setup = await UnconfirmedAsync();
        var step = await UnknownTransferAsync(setup, MoneyScript.NotHappened);
        setup.Money.Foreign("wd-hand", "USDT", 99m, OtherTron);
        var (model, _) = await RunPageAsync(setup, step.RunId);
        var shown = Assert.Single(model.Steps);
        Assert.True(shown.CanSayHappened);

        var controller = Controller(setup);
        var result = await controller.StepHappened(step.RunId, step.Id, shown.Seen, " wd-hand ", false, "from the history");
        var asked = Pages.Model<SettlementRunViewModel>(result);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Run), result);
        Assert.True(asked.FollowUp is { NeedsDifferenceBox: true, NeedsWord: false, NeedsBalanceBox: false, ExternalId: "wd-hand", Note: "from the history" });
        Assert.Equal(step.Id, asked.FollowUp!.StepId);
        Assert.Contains($"The exchange lists this withdrawal as sent to {OtherTron}. This request is for {step.Address}.", page.TextOf("#RunErrors"));
        Assert.Contains("Open the withdrawal with this id at the exchange and compare it with this request", page.TextOf("#DifferenceBox"));
        Assert.Contains("Settling it here would book money as sent that was not.", page.TextOf("#DifferenceBox"));
        Assert.Contains("I have compared the two at the exchange. It is the withdrawal of this request, written another way.", page.TextOf("#DifferenceBox"));
        Assert.Equal($"/plugins/{Store}/exchangepay/settlement/runs/{step.RunId}/steps/{step.Id}/happened", page.Attribute("#DifferenceBox form", "action"));
        Assert.Equal("wd-hand", page.Attribute("#DifferenceBox input[name=externalId]", "value"));
        Assert.Equal("from the history", page.Attribute("#DifferenceBox input[name=note]", "value"));
        Assert.Equal(asked.FollowUp.Seen.ToString(System.Globalization.CultureInfo.InvariantCulture), page.Attribute("#DifferenceBox input[name=seen]", "value"));
        Assert.Equal("true", page.Attribute("#DifferenceBox input[name=differenceSeen]", "value"));
        Assert.NotNull(page.Attribute("#DifferenceBox input[name=differenceSeen]", "required"));
        Assert.False(page.Has("#BalanceBox"));
        Assert.Empty(page.DeadEnds);
        Assert.Equal(SettlementStepState.Unknown, (await StepOfAsync(step)).State);

        var ticked = Controller(setup);
        Pages.Redirect(await ticked.StepHappened(step.RunId, step.Id, asked.FollowUp.Seen, asked.FollowUp.ExternalId, true, asked.FollowUp.Note), "Run");
        Assert.Contains("The request is settled as it happened.", Pages.StatusText(ticked));
        var stored = await StepOfAsync(step);
        Assert.Equal((SettlementStepState.Done, "wd-hand"), (stored.State, stored.ExternalId));
        var decision = Assert.Single(await DecisionsAsync(SettlementDecisions.StepHappenedAction));
        Assert.Equal("from the history", decision.Note);
        Assert.Contains("\"differs\": \"Address\"", decision.Details);
    }
}
