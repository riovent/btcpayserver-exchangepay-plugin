using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// A person's decisions about the withdrawal of a
/// payout, and a withdrawal that turns up after a person had settled it.
/// </summary>
public sealed partial class PayoutWithdrawalTests
{
    private static MoneyScript LostAndNotListed => new() { Outcome = MoneyOutcome.AnswerLost, NeverListed = true };

    /// <summary>A payout whose withdrawal left the exchange's sight: sent, the answer lost, and listed nowhere.</summary>
    private async Task<PayoutWithdrawalData> UnknownAsync(Setup setup, string payoutId = "p1", decimal amount = 25m, MoneyScript? script = null)
    {
        var started = await StartAsync(setup, payoutId, amount);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        setup.Money.Next(script ?? LostAndNotListed);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Unknown, row.State);
        return row;
    }

    /// <summary>The same, settled by a person as not sent after the look at the balance.</summary>
    private async Task<PayoutWithdrawalData> NotSentAsync(Setup setup, string payoutId = "p1")
    {
        var row = await UnknownAsync(setup, payoutId);
        await AgeAsync(TimeSpan.FromMinutes(6));
        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.NotSent, row.State);
        return row;
    }

    private async Task<List<DecisionData>> DecisionsAsync(string rowId)
    {
        await using var db = database.CreateContext();
        return await db.Decisions.AsNoTracking().Where(d => d.PayoutWithdrawalId == rowId).OrderBy(d => d.At).ToListAsync();
    }

    private async Task<List<SettlementPauseData>> LatePausesAsync(Setup setup)
    {
        await using var db = database.CreateContext();
        var scope = SettlementPauseData.AccountScope(setup.Account.AccountKey);
        return await db.SettlementPauses.AsNoTracking()
            .Where(p => p.Scope == scope && p.Reason == SettlementPauseReason.LateResult && p.LiftedAt == null).ToListAsync();
    }

    private async Task<List<SettlementEntryData>> PayoutEntriesAsync(string rowId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementEntries.AsNoTracking().Where(e => e.PayoutWithdrawalId == rowId).ToListAsync();
    }

    // ---- Did not happen ------------------------------------------------------------------------

    [Fact]
    public async Task Did_not_happen_makes_the_withdrawal_not_sent_and_the_payout_awaits_payment_again()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var row = await UnknownAsync(setup, script: MoneyScript.NotHappened);

        // Not before five minutes, and not for a row that changed since the form was made.
        var early = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);
        Assert.Equal(PayoutWithdrawals.NotOpenText, early.Refusal);
        Assert.Null(PayoutWithdrawals.NeedsDecision(row, row.RequestedAt!.Value.AddMinutes(1)));
        await AgeAsync(TimeSpan.FromMinutes(6));
        Assert.Equal(MoneyRequests.UnknownNeedsPersonText, PayoutWithdrawals.NeedsDecision(row, row.RequestedAt!.Value.AddMinutes(6)));
        var stale = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt.AddSeconds(-1));
        Assert.Equal(PayoutWithdrawals.RowChangedText, stale.Refusal);
        var other = await setup.Payouts.DidNotHappenAsync("another-store", User, row.Id, row.UpdatedAt);
        Assert.Equal(SettlementDecisions.NotThisStoreText, other.Refusal);

        // The request never reached the exchange: the balance is what it was, and no box is asked for.
        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, note: " looked ");
        Assert.True(decided.Written, decided.Refusal);

        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.NotSent, row.State);
        Assert.Equal(PayoutWithdrawals.NotSentByPersonText, row.Error);
        Assert.NotNull(row.FinishedAt);
        Assert.Equal(decided.DecisionId, row.DecisionId);
        // Still looked for: one last time shortly before its lookups end.
        Assert.Equal(row.LookupUntil!.Value - MoneyRequests.LastLateLookupBefore, row.NextLookupAt);
        Assert.Null(await HolderAsync(setup));
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Equal(PayoutWithdrawals.AwaitingPaymentMark, row.SyncedState);
        var decision = (await DecisionsAsync(row.Id)).Single(d => d.Action == PayoutWithdrawals.DidNotHappenAction);
        Assert.Equal((Store, User, "looked", setup.Account.Id), (decision.StoreId, decision.UserId, decision.Note, decision.AccountId));
        Assert.False((bool)Newtonsoft.Json.Linq.JObject.Parse(decision.Details!)["balanceLowerSeen"]!);
        Assert.Single(setup.Money.Calls);
        await BooksAreRightAsync(setup);

        // While it is looked for, the account that can look it up stays.
        Assert.False((await setup.Host.Accounts.DeleteAsync(Store, setup.Account.Id)).Ok);
    }

    [Fact]
    public async Task Did_not_happen_is_refused_while_the_balance_is_lower_until_the_box_is_ticked()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));

        var refused = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt);
        Assert.False(refused.Written);
        Assert.True(refused.NeedsBalanceBox);
        Assert.Equal((1000m, 975m), (refused.BalanceBefore, refused.BalanceNow));
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);

        setup.Money.BalanceError = new HttpRequestException("down");
        var unread = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: true);
        Assert.StartsWith("The balance could not be read", unread.Refusal);
        setup.Money.BalanceError = null;

        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        Assert.Equal(PayoutWithdrawalState.NotSent, (await RowAsync(row.Id)).State);
        Assert.True((bool)Newtonsoft.Json.Linq.JObject.Parse((await DecisionsAsync(row.Id)).Single(d => d.Action == PayoutWithdrawals.DidNotHappenAction).Details!)["balanceLowerSeen"]!);
    }

    // ---- A withdrawal that turns up later ------------------------------------------------------

    [Fact]
    public async Task A_withdrawal_settled_as_not_sent_that_turns_up_is_tracked_again_and_pauses_the_account()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var row = await NotSentAsync(setup);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));

        // The exchange lists it after all; the last lookup, shortly before the lookups end, finds it.
        setup.Money.Change(row.ClientId, r => r.NeverListed = false);
        await AgeAsync(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(45));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        Assert.Equal(PayoutLateResults.TurnedUpText, row.Error);
        Assert.NotNull(row.ExternalId);
        Assert.NotNull(row.FinishedAt);
        var pause = Assert.Single(await LatePausesAsync(setup));
        Assert.Contains(row.Id, pause.Detail);
        // On its way again, though its time of ending is written: the account stays.
        Assert.False((await setup.Host.Accounts.DeleteAsync(Store, setup.Account.Id)).Ok);

        await PassAsync(setup);
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);
        Assert.Equal(row.Id, PayoutProof.RowIdOf(setup.Gateway["p1"].Proof));

        // It completes: what left is taken from a pool that had its reservation back.
        setup.Money.Change(row.ClientId, r => r.WithdrawalState = WithdrawalState.Completed);
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Completed, row.State);
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        Assert.Equal((74m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(-26m, Assert.Single(await PayoutEntriesAsync(row.Id)).Amount);
        Assert.Single(setup.Money.Calls);
        Assert.Empty(setup.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_later_withdrawal_that_was_not_sent_yet_is_taken_back_when_the_earlier_one_turns_up()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var first = await NotSentAsync(setup);

        var second = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m, looked: true));
        Assert.Equal(PayoutStartOutcome.Started, second.Outcome);
        setup.Money.Change(first.ClientId, r => r.NeverListed = false);
        await PassAsync(setup);

        // The lookup before the send found the first one: the second is never sent.
        var taken = await RowAsync(second.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, taken.State);
        Assert.Equal(PayoutLateResults.OtherTurnedUpText, taken.Error);
        first = await RowAsync(first.Id);
        Assert.Equal(PayoutWithdrawalState.Accepted, first.State);
        Assert.Single(setup.Money.Calls);
        Assert.Single(await LatePausesAsync(setup));
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));

        await PassAsync(setup);
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);
        Assert.Equal(first.Id, PayoutProof.RowIdOf(setup.Gateway["p1"].Proof));
        Assert.Empty(setup.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_payout_of_the_same_account_is_not_sent_when_an_earlier_withdrawal_turns_up()
    {
        var setup = await SetupAsync();
        var first = await NotSentAsync(setup);

        var second = await StartAsync(setup, "p2", 40m);
        setup.Money.Change(first.ClientId, r => r.NeverListed = false);
        await PassAsync(setup);

        var taken = await RowAsync(second.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, taken.State);
        Assert.Equal(MoneyRequests.LateResultText, taken.Error);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(first.Id)).State);
        Assert.Single(setup.Money.Calls);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p2"].State);
    }

    [Fact]
    public async Task A_withdrawal_that_turns_up_after_another_one_was_sent_is_a_duplicate()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var first = await NotSentAsync(setup);

        // The person looked at the history and sent the payout again.
        var second = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m, looked: true));
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(second.RowId!)).State);
        Assert.Equal(2, setup.Money.Calls.Count);

        setup.Money.Change(first.ClientId, r => r.NeverListed = false);
        await AgeAsync(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(45));
        await PassAsync(setup);

        first = await RowAsync(first.Id);
        Assert.Equal(PayoutWithdrawalState.Duplicate, first.State);
        Assert.Equal(PayoutLateResults.DuplicatePendingText, first.Error);
        Assert.NotNull(first.NextLookupAt);
        Assert.Single(await LatePausesAsync(setup));
        Assert.True(PayoutWithdrawals.NeedsPerson(first, first.UpdatedAt));
        // Not while it can still change.
        Assert.False(PayoutWithdrawals.NoteOpen(first));
        Assert.Equal(PayoutWithdrawals.NothingToNoteText, (await setup.Payouts.NotedAsync(Store, User, first.Id)).Refusal);
        Assert.False((await setup.Host.Accounts.DeleteAsync(Store, setup.Account.Id)).Ok);
        // The payout follows its other row.
        Assert.Equal(second.RowId, PayoutProof.RowIdOf(setup.Gateway["p1"].Proof));

        // It completes: the recipient was paid twice, and the pool owes what it no longer holds for it.
        setup.Money.Change(first.ClientId, r => r.WithdrawalState = WithdrawalState.Completed);
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);

        first = await RowAsync(first.Id);
        Assert.Equal(PayoutWithdrawalState.Duplicate, first.State);
        Assert.Equal(PayoutLateResults.DuplicateCompletedText, first.Error);
        Assert.Null(first.NextLookupAt);
        Assert.Equal(-26m, Assert.Single(await PayoutEntriesAsync(first.Id)).Amount);
        Assert.Equal((48m, 26m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(second.RowId, PayoutProof.RowIdOf(setup.Gateway["p1"].Proof));

        Assert.True(PayoutWithdrawals.NoteOpen(first));
        var noted = await setup.Payouts.NotedAsync(Store, User, first.Id, "seen");
        Assert.True(noted.Written, noted.Refusal);
        first = await RowAsync(first.Id);
        Assert.NotNull(first.NotedAt);
        Assert.False(PayoutWithdrawals.NeedsPerson(first, first.UpdatedAt));
        Assert.NotNull(PayoutWithdrawals.Difference(first, "OKX"));
        Assert.Equal(PayoutWithdrawals.NothingToNoteText, (await setup.Payouts.NotedAsync(Store, User, first.Id)).Refusal);
        Assert.Single((await DecisionsAsync(first.Id)).Where(d => d.Action == PayoutWithdrawals.NotedAction));
        Assert.Empty(setup.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_duplicate_that_failed_at_the_exchange_says_that_nothing_left()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var first = await NotSentAsync(setup);
        var second = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m, looked: true));
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(second.RowId!)).State);

        setup.Money.Change(first.ClientId, r =>
        {
            r.NeverListed = false;
            r.WithdrawalState = WithdrawalState.Failed;
        });
        await AgeAsync(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(45));
        await PassAsync(setup);

        first = await RowAsync(first.Id);
        Assert.Equal(PayoutWithdrawalState.Duplicate, first.State);
        Assert.Equal(PayoutLateResults.DuplicateFailedText, first.Error);
        Assert.Null(first.NextLookupAt);
        Assert.Empty(await PayoutEntriesAsync(first.Id));
        Assert.Equal((74m, 26m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.True(PayoutWithdrawals.NoteOpen(first));
        await BooksAreRightAsync(setup);
    }

    // ---- Happened ------------------------------------------------------------------------------

    [Fact]
    public async Task Happened_by_the_exchanges_id_settles_the_withdrawal_and_refuses_an_id_that_is_not_its_own()
    {
        var setup = await SetupAsync();
        var bigger = await StartAsync(setup, "pA", 60m);
        await PassAsync(setup);
        var same = await StartAsync(setup, "pB", 25m);
        await PassAsync(setup);
        var idOfBigger = (await RowAsync(bigger.RowId!)).ExternalId!;
        var idOfSame = (await RowAsync(same.RowId!)).ExternalId!;

        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));
        setup.Money.Change(row.ClientId, r => r.NeverListed = false);
        var own = setup.Money.Requests.Single(r => r.ClientId == row.ClientId).Id;

        Assert.Equal(DecisionText.NoIdText, (await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, "  ")).Refusal);
        // The id is sent to the exchange and kept on the row: one that is long or not plain is refused.
        foreach (var odd in new[] { new string('7', DecisionText.IdLength + 1), "wd 777", "wd-777\u00e9" })
        {
            Assert.Equal(DecisionText.IdText, (await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, odd)).Refusal);
            Assert.Equal(DecisionText.IdText, (await setup.Payouts.HappenedByWordAsync(Store, User, row.Id, row.UpdatedAt, odd)).Refusal);
        }
        // Another withdrawal's id: the amount does not fit, or the id is taken.
        var misfit = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, idOfBigger);
        Assert.StartsWith("The exchange reports 60 USDT for this withdrawal", misfit.Refusal);
        var taken = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, idOfSame);
        Assert.Equal("This id already belongs to payout pB.", taken.Refusal);
        // The same exchange account is the hold key: a withdrawal made with another API key of an account
        // that reports no id has another account key, and its id is as taken. Another store's is not named.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"AccountKey\" = \"AccountKey\" || '-second-key' WHERE \"Id\" = '{same.RowId}'");
        Assert.Equal("This id already belongs to payout pB.", (await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, idOfSame)).Refusal);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"StoreId\" = 'store-of-another' WHERE \"Id\" = '{same.RowId}'");
        Assert.Equal(string.Format(SettlementDecisions.IdTakenText, SettlementDecisions.OtherStoresRequestText),
            (await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, idOfSame)).Refusal);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);
        Assert.Empty((await DecisionsAsync(row.Id)).Where(d => d.Action == PayoutWithdrawals.HappenedAction));

        var decided = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, $" {own} ");
        Assert.True(decided.Written, decided.Refusal);
        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        Assert.Equal(own, row.ExternalId);
        Assert.Null(row.Error);
        Assert.NotNull(row.NextLookupAt);
        // Tracking a withdrawal the exchange took needs no hold.
        Assert.Null(await HolderAsync(setup));
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);

        // The exchange still shows it as open: there is nothing more to say about it.
        await AgeAsync(TimeSpan.FromHours(25));
        var open = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, own);
        Assert.Equal(SettlementDecisions.StillOpenText, open.Refusal);
        Assert.Equal(3, setup.Money.Calls.Count);
    }

    [Fact]
    public async Task Happened_on_a_persons_word_completes_the_withdrawal_where_the_exchange_cannot_answer()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));

        var asked = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, "wd-777");
        Assert.True(asked.NeedsWord);
        Assert.Equal(SettlementDecisions.NeedsWordText, asked.Refusal);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);

        var decided = await setup.Payouts.HappenedByWordAsync(Store, User, row.Id, row.UpdatedAt, "wd-777");
        Assert.True(decided.Written, decided.Refusal);
        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Completed, row.State);
        Assert.Equal(("wd-777", PayoutWithdrawals.GivenByPersonStatus), (row.ExternalId, row.RawStatus));
        Assert.Null(await HolderAsync(setup));
        var entry = Assert.Single(await PayoutEntriesAsync(row.Id));
        Assert.Equal((-26m, $"figures given by {User}", decided.DecisionId), (entry.Amount, entry.Note, entry.DecisionId));
        Assert.Equal((74m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        Assert.Equal("word", (string?)Newtonsoft.Json.Linq.JObject.Parse((await DecisionsAsync(row.Id)).Single(d => d.Action == PayoutWithdrawals.HappenedAction).Details!)["by"]);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_persons_word_is_not_taken_where_the_exchange_answers_by_the_id()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));
        setup.Money.Change(row.ClientId, r => r.NeverListed = false);
        var own = setup.Money.Requests.Single(r => r.ClientId == row.ClientId).Id;

        var refused = await setup.Payouts.HappenedByWordAsync(Store, User, row.Id, row.UpdatedAt, own);
        Assert.Equal(PayoutWithdrawals.UseIdText, refused.Refusal);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);
    }

    [Fact]
    public async Task A_persons_word_is_not_taken_while_the_exchange_only_failed_to_answer()
    {
        var setup = await SetupAsync();
        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));

        // A server error is no answer. It says nothing about what the exchange can look up.
        setup.Money.LookupError = new ExchangeApiException(ExchangeKind.Okx, System.Net.HttpStatusCode.BadGateway, null, "Bad gateway", outcomeUnknown: true);
        var asked = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, "wd-777");
        Assert.False(asked.NeedsWord);
        Assert.StartsWith("The exchange could not be asked: ", asked.Refusal);
        var given = await setup.Payouts.HappenedByWordAsync(Store, User, row.Id, row.UpdatedAt, "wd-777");
        Assert.False(given.Written);
        Assert.StartsWith("The exchange could not be asked: ", given.Refusal);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(row.Id)).State);
        Assert.Empty((await DecisionsAsync(row.Id)).Where(d => d.Action == PayoutWithdrawals.HappenedAction));

        // The adapter read an answer and cannot tell by this id: that is what a person's word is for.
        setup.Money.LookupError = new ExchangeApiException(ExchangeKind.Okx, null, null, "The list cannot tell whether the withdrawal exists.", outcomeUnknown: true);
        asked = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, "wd-777");
        Assert.True(asked.NeedsWord);
        given = await setup.Payouts.HappenedByWordAsync(Store, User, row.Id, row.UpdatedAt, "wd-777");
        Assert.True(given.Written, given.Refusal);
        Assert.Equal(PayoutWithdrawalState.Completed, (await RowAsync(row.Id)).State);
    }

    // ---- Failed at the exchange ----------------------------------------------------------------

    /// <summary>A withdrawal the exchange took and then stopped listing, settled by a person as failed with the funds back.</summary>
    private async Task<PayoutWithdrawalData> FailedByPersonAsync(Setup setup)
    {
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        Assert.Equal(PayoutWithdrawals.NotOpenText, (await setup.Payouts.FailedAtExchangeAsync(Store, User, row.Id, row.UpdatedAt)).Refusal);

        setup.Money.Change(row.ClientId, r => r.NeverListed = true);
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(61));
        row = await RowAsync(row.Id);
        Assert.NotNull(row.AbsentSeenAt);
        Assert.Equal(MoneyRequests.WithdrawalNotListedText, PayoutWithdrawals.NeedsDecision(row, row.AbsentSeenAt!.Value.AddMinutes(61)));

        // The balance is still lower: the box, or the funds back first.
        var refused = await setup.Payouts.FailedAtExchangeAsync(Store, User, row.Id, row.UpdatedAt);
        Assert.True(refused.NeedsBalanceBox);
        setup.Money.SetBalance("USDT", 1000m);
        var decided = await setup.Payouts.FailedAtExchangeAsync(Store, User, row.Id, row.UpdatedAt);
        Assert.True(decided.Written, decided.Refusal);
        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Failed, row.State);
        Assert.Equal(PayoutWithdrawals.FailedByPersonText, row.Error);
        return row;
    }

    [Fact]
    public async Task A_withdrawal_the_exchange_answers_not_listed_for_by_its_own_id_needs_a_decision_after_an_hour()
    {
        // Most exchanges answer a lookup by their own id of a withdrawal they do not list with "not listed",
        // and not with nothing.
        var setup = await SetupAsync();
        setup.Money.NamesUnlistedById = true;
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        Assert.Null(row.AbsentSeenAt);

        setup.Money.Change(row.ClientId, r => r.NeverListed = true);
        await AgeAsync(TimeSpan.FromMinutes(2));
        var lookups = setup.Money.LookupCalls;
        await PassAsync(setup);
        Assert.Equal(lookups + 1, setup.Money.LookupCalls);
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Accepted, ExchangeLookup.NotListed), (row.State, row.RawStatus));
        Assert.NotNull(row.AbsentSeenAt);
        Assert.Null(PayoutWithdrawals.NeedsDecision(row, row.AbsentSeenAt!.Value.AddMinutes(59)));
        Assert.Equal(MoneyRequests.WithdrawalNotListedText, PayoutWithdrawals.NeedsDecision(row, row.AbsentSeenAt!.Value.AddMinutes(61)));

        // The hour counts from the first look that did not show it, not from the last.
        await AgeAsync(TimeSpan.FromMinutes(30));
        var first = (await RowAsync(row.Id)).AbsentSeenAt;
        await PassAsync(setup);
        Assert.Equal(lookups + 2, setup.Money.LookupCalls);
        Assert.Equal(first, (await RowAsync(row.Id)).AbsentSeenAt);

        // Listed again, it is followed as before.
        setup.Money.Change(row.ClientId, r => r.NeverListed = false);
        await AgeAsync(TimeSpan.FromMinutes(30));
        await PassAsync(setup);
        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        Assert.Null(row.AbsentSeenAt);
    }

    [Fact]
    public async Task A_withdrawal_settled_as_failed_is_polled_on_and_settled_as_turned_up_when_it_completed()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var row = await FailedByPersonAsync(setup);

        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.True(row.LookupUntil > row.UpdatedAt + TimeSpan.FromDays(13));
        Assert.Equal(row.UpdatedAt + PayoutLateResults.FailedLookupEvery, row.NextLookupAt);
        Assert.False((await setup.Host.Accounts.DeleteAsync(Store, setup.Account.Id)).Ok);

        // A poll that still does not find it plans the next one.
        await AgeAsync(TimeSpan.FromMinutes(61));
        var lookups = setup.Money.LookupCalls;
        await PassAsync(setup);
        Assert.Equal(lookups + 1, setup.Money.LookupCalls);
        var polled = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Failed, polled.State);
        Assert.NotNull(polled.NextLookupAt);
        Assert.Equal(row.UpdatedAt, polled.UpdatedAt);

        // It completed after all.
        setup.Money.Change(row.ClientId, r =>
        {
            r.NeverListed = false;
            r.WithdrawalState = WithdrawalState.Completed;
        });
        await AgeAsync(TimeSpan.FromMinutes(61));
        await PassAsync(setup);
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Completed, row.State);
        Assert.Null(row.LookupUntil);
        Assert.Single(await LatePausesAsync(setup));
        Assert.Equal((74m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        Assert.Single(setup.Money.Calls);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_withdrawal_the_exchange_reports_as_failed_again_is_no_longer_looked_for()
    {
        var setup = await SetupAsync();
        var row = await FailedByPersonAsync(setup);

        setup.Money.Change(row.ClientId, r =>
        {
            r.NeverListed = false;
            r.WithdrawalState = WithdrawalState.Failed;
        });
        await AgeAsync(TimeSpan.FromMinutes(61));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Failed, row.State);
        Assert.Null(row.LookupUntil);
        Assert.Null(row.NextLookupAt);
        Assert.Empty(await LatePausesAsync(setup));
    }

    [Fact]
    public async Task A_later_withdrawal_is_not_sent_while_the_earlier_one_cannot_be_looked_up_or_has_completed()
    {
        var setup = await SetupAsync();
        var first = await FailedByPersonAsync(setup);

        // The lookup of the earlier withdrawal throws: nothing is sent for the new one.
        var second = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m));
        Assert.Equal(PayoutStartOutcome.Started, second.Outcome);
        setup.Money.LookupError = new HttpRequestException("down");
        await PassAsync(setup);
        var taken = await RowAsync(second.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, taken.State);
        Assert.Equal(PayoutWithdrawals.EarlierNotLookedUpText, taken.Error);
        Assert.Single(setup.Money.Calls);
        await PassAsync(setup);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);

        // The earlier one completed after all: the next try finds that, and is not sent either.
        setup.Money.LookupError = null;
        setup.Money.Change(first.ClientId, r =>
        {
            r.NeverListed = false;
            r.WithdrawalState = WithdrawalState.Completed;
        });
        var third = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m));
        Assert.Equal(PayoutStartOutcome.Started, third.Outcome);
        await PassAsync(setup);
        await PassAsync(setup);

        Assert.Equal(PayoutWithdrawalState.TakenBack, (await RowAsync(third.RowId!)).State);
        Assert.Equal(PayoutWithdrawalState.Completed, (await RowAsync(first.Id)).State);
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        Assert.Equal(first.Id, PayoutProof.RowIdOf(setup.Gateway["p1"].Proof));
        Assert.Single(setup.Money.Calls);
        Assert.Empty(setup.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    // ---- How much left the account -------------------------------------------------------------

    [Fact]
    public async Task A_part_that_left_closes_the_payout_and_it_is_never_sent_again()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);

        Assert.Equal(PayoutWithdrawals.NotOpenText, (await setup.Payouts.LeftAsync(Store, User, row.Id, row.UpdatedAt, 10m)).Refusal);
        await AgeAsync(TimeSpan.FromHours(25));
        Assert.Equal(MoneyRequests.WithdrawalPendingText, PayoutWithdrawals.NeedsDecision(row, row.RequestedAt!.Value.AddHours(25)));
        Assert.Equal("Give how much left the account, the fee included: zero up to 26.", (await setup.Payouts.LeftAsync(Store, User, row.Id, row.UpdatedAt, 26.01m)).Refusal);
        Assert.Equal("Give how much left the account, the fee included: zero up to 26.", (await setup.Payouts.LeftAsync(Store, User, row.Id, row.UpdatedAt, -1m)).Refusal);
        // Nothing left: that is "failed at the exchange", with its look at the balance.
        Assert.True((await setup.Payouts.LeftAsync(Store, User, row.Id, row.UpdatedAt, 0m)).NeedsBalanceBox);

        var decided = await setup.Payouts.LeftAsync(Store, User, row.Id, row.UpdatedAt, 10m);
        Assert.True(decided.Written, decided.Refusal);
        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Completed, row.State);
        Assert.Equal(SettlementBooking.LeftByPersonStatus, row.RawStatus);
        Assert.Equal("OKX sent only a part of this payout: 10 of 25 USDT. The payout is closed so that it cannot be sent again in full. " +
                     "What the recipient is still owed is yours to send.", row.Error);
        Assert.True(PayoutWithdrawals.PartSent(row));
        var entry = Assert.Single(await PayoutEntriesAsync(row.Id));
        Assert.Equal(-10m, entry.Amount);
        Assert.StartsWith($"figures given by {User}", entry.Note);
        Assert.Equal((90m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));

        // Closed in BTCPay, so that nothing can send the whole amount on top of the part.
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        var again = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m, looked: true));
        Assert.Equal(PayoutStartOutcome.Refused, again.Outcome);
        Assert.Single(await RowsAsync());

        Assert.True(PayoutWithdrawals.NeedsPerson(row, row.UpdatedAt));
        Assert.True((await setup.Payouts.NotedAsync(Store, User, row.Id)).Written);
        row = await RowAsync(row.Id);
        Assert.False(PayoutWithdrawals.NeedsPerson(row, row.UpdatedAt));
        Assert.Equal(row.Error, PayoutWithdrawals.Difference(row, "OKX"));
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task The_whole_amount_that_left_completes_the_payout_with_nothing_to_note()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        await AgeAsync(TimeSpan.FromHours(25));

        // The amount and a fee lower than the confirmed one.
        var decided = await setup.Payouts.LeftAsync(Store, User, row.Id, row.UpdatedAt, 25.5m);
        Assert.True(decided.Written, decided.Refusal);
        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Completed, row.State);
        Assert.Null(row.Error);
        Assert.False(PayoutWithdrawals.NeedsPerson(row, row.UpdatedAt));
        Assert.Equal(-25.5m, Assert.Single(await PayoutEntriesAsync(row.Id)).Amount);
        Assert.Equal((74.5m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        await BooksAreRightAsync(setup);
    }

    // ---- Take back -----------------------------------------------------------------------------

    [Fact]
    public async Task Take_back_ends_a_withdrawal_that_was_not_sent_and_says_so_when_the_worker_was_faster()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        Assert.Equal(26m, (await PoolAsync(poolId)).Reserved);

        Assert.Equal(SettlementDecisions.NotThisStoreText, (await setup.Payouts.TakeBackByPersonAsync("another-store", User, started.RowId!)).Refusal);
        var taken = await setup.Payouts.TakeBackByPersonAsync(Store, User, started.RowId!);
        Assert.True(taken.Written, taken.Refusal);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, row.State);
        Assert.Equal(PayoutWithdrawals.TakenBackByPersonText, row.Error);
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Single((await DecisionsAsync(row.Id)).Where(d => d.Action == PayoutWithdrawals.TakeBackAction));
        await PassAsync(setup);
        Assert.Empty(setup.Money.Calls);
        Assert.Equal(PayoutWithdrawals.NotOpenText, (await setup.Payouts.TakeBackByPersonAsync(Store, User, row.Id)).Refusal);

        // BTCPay can cancel it now, and it can be sent again.
        var again = await StartAsync(setup, "p1", 25m);
        Assert.Equal(PayoutStartOutcome.Started, again.Outcome);
        await PassAsync(setup);
        var late = await setup.Payouts.TakeBackByPersonAsync(Store, User, again.RowId!);
        Assert.Equal(PayoutWithdrawals.AlreadySentText, late.Refusal);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(again.RowId!)).State);
        await BooksAreRightAsync(setup);
    }

    // ---- Differences nothing can repair --------------------------------------------------------

    [Fact]
    public async Task A_fee_out_of_the_amount_other_than_the_confirmed_one_is_listed_until_it_is_noted()
    {
        var row = new PayoutWithdrawalData
        {
            Id = "w", State = PayoutWithdrawalState.Completed, FeeMode = PayoutFeeMode.FromAmount, Asset = "USDT",
            PayoutAmount = 25m, RequestAmount = 26m, ConfirmedFee = 1m, Fee = 1.5m
        };
        Assert.Equal("The exchange took a fee of 1.5 USDT out of the amount, not the 1 USDT that were confirmed. The recipient received that much less or more.",
            PayoutWithdrawals.Difference(row, "OKX"));
        Assert.True(PayoutWithdrawals.NoteOpen(row));
        row.Fee = 1m;
        Assert.Null(PayoutWithdrawals.Difference(row, "OKX"));
        // With the fee on top the recipient receives the amount whatever the fee was.
        row.FeeMode = PayoutFeeMode.OnTop;
        row.Fee = 0.4m;
        Assert.Null(PayoutWithdrawals.Difference(row, "OKX"));

        row.SyncedState = PayoutWithdrawals.CancelledMark;
        Assert.Equal("Paid from OKX main, cancelled in BTCPay.", PayoutWithdrawals.Difference(row, "OKX main"));
        Assert.True(PayoutWithdrawals.NoteOpen(row));
        // A withdrawal still on its way under a cancelled payout is listed, and noted once it has ended.
        row.State = PayoutWithdrawalState.Accepted;
        Assert.NotNull(PayoutWithdrawals.Difference(row, "OKX main"));
        Assert.False(PayoutWithdrawals.NoteOpen(row));

        row.State = PayoutWithdrawalState.Failed;
        row.SyncedState = PayoutWithdrawals.CompletedMark;
        Assert.Equal(PayoutWithdrawals.CompletedButFailedText, PayoutWithdrawals.Difference(row, "OKX"));
        row.NotedAt = DateTimeOffset.UtcNow;
        Assert.False(PayoutWithdrawals.NoteOpen(row));
        Assert.False(PayoutWithdrawals.NeedsPerson(row, DateTimeOffset.UtcNow));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Happened_by_the_id_of_a_withdrawal_that_completed_or_failed_writes_that_end()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var row = await UnknownAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(6));
        var own = setup.Money.Requests.Single(r => r.ClientId == row.ClientId).Id;
        setup.Money.Change(row.ClientId, r =>
        {
            r.NeverListed = false;
            r.WithdrawalState = WithdrawalState.Completed;
            r.TxId = "tx-1";
        });

        var decided = await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, own);
        Assert.True(decided.Written, decided.Refusal);
        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, own, "tx-1"), (row.State, row.ExternalId, row.TxId));
        Assert.Null(row.LookupUntil);
        Assert.Null(await HolderAsync(setup));
        Assert.Equal((74m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(decided.DecisionId, Assert.Single(await PayoutEntriesAsync(row.Id)).DecisionId);
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        Assert.Equal(PayoutWithdrawals.NotOpenText, (await setup.Payouts.HappenedAsync(Store, User, row.Id, row.UpdatedAt, own)).Refusal);

        // The other end: the exchange lists it as failed, and the payout can be sent again.
        var second = await UnknownAsync(setup, "p2");
        await AgeAsync(TimeSpan.FromMinutes(6));
        var failedId = setup.Money.Requests.Single(r => r.ClientId == second.ClientId).Id;
        setup.Money.Change(second.ClientId, r =>
        {
            r.NeverListed = false;
            r.WithdrawalState = WithdrawalState.Failed;
        });
        decided = await setup.Payouts.HappenedAsync(Store, User, second.Id, second.UpdatedAt, failedId);
        Assert.True(decided.Written, decided.Refusal);
        second = await RowAsync(second.Id);
        Assert.Equal((PayoutWithdrawalState.Failed, PayoutWithdrawals.ReportedFailedText), (second.State, second.Error));
        // The exchange itself said how it ended: it is not looked for any longer.
        Assert.Null(second.LookupUntil);
        Assert.Equal((74m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p2"].State);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task A_payout_cancelled_in_BTCPay_and_paid_all_the_same_needs_a_person_until_it_is_noted()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);

        setup.Gateway.Change("p1", p => p with { State = PayoutState.Cancelled, Proof = null });
        await PassAsync(setup);
        row = await RowAsync(row.Id);
        Assert.Equal("Paid from OKX, cancelled in BTCPay.", PayoutWithdrawals.Difference(row, "OKX"));
        // Listed, and noted only when the withdrawal has ended.
        Assert.True(PayoutWithdrawals.NeedsPerson(row, row.UpdatedAt));
        Assert.Equal(PayoutWithdrawals.NothingToNoteText, (await setup.Payouts.NotedAsync(Store, User, row.Id)).Refusal);

        setup.Money.Change(row.ClientId, r => r.WithdrawalState = WithdrawalState.Completed);
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);
        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Completed, row.State);
        Assert.True(PayoutWithdrawals.NoteOpen(row));

        var noted = await setup.Payouts.NotedAsync(Store, User, row.Id, "told the recipient");
        Assert.True(noted.Written, noted.Refusal);
        var after = await RowAsync(row.Id);
        Assert.NotNull(after.NotedAt);
        // "Noted" changes no state.
        Assert.Equal((row.State, row.SyncedState, row.Error, row.FinishedAt), (after.State, after.SyncedState, after.Error, after.FinishedAt));
        Assert.False(PayoutWithdrawals.NeedsPerson(after, after.UpdatedAt));
        Assert.Equal(PayoutState.Cancelled, setup.Gateway["p1"].State);
        Assert.Equal("told the recipient", (await DecisionsAsync(row.Id)).Single(d => d.Action == PayoutWithdrawals.NotedAction).Note);
    }
}
