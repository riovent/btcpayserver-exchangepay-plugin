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
/// The worker's queue of payout withdrawals when many wait: which rows a pass takes, in which order, and
/// that rows which cannot move keep no other exchange account from paying.
/// </summary>
public sealed partial class PayoutWithdrawalTests
{
    private const string OtherStore = "store-payout-queue-other";

    /// <summary>A second store with a paying account of its own, at another exchange account.</summary>
    private async Task<TestAccount> AddOtherStoreAsync(Setup setup, string exchange = "okx")
    {
        setup.Host.Stores.Put(new BTCPayServer.Data.StoreData { Id = OtherStore });
        return await AddPayingAsync(setup.Host, OtherStore, exchange, 1000m);
    }

    /// <summary>A payout of a given store and account that awaits payment, and a press on Send for it.</summary>
    private static async Task<PayoutStartResult> StartForAsync(Setup setup, string storeId, TestAccount account, string payoutId, decimal amount)
    {
        setup.Gateway.Put(storeId, payoutId, "USDT", amount, Destination);
        return await setup.Payouts.StartAsync(new PayoutSendRequest
        {
            StoreId = storeId, PayoutId = payoutId, UserId = User, AccountId = account.Id,
            Amount = amount, Destination = Destination, Fee = 1m, Total = amount + 1m
        });
    }

    private static List<FakeMoneyRequest> Withdrawals(TestAccount account) =>
        account.Exchange.Money.Requests.Where(r => r.Kind == "withdraw").ToList();

    [Fact]
    public async Task Payouts_that_wait_behind_one_account_keep_no_other_account_from_paying()
    {
        var setup = await SetupAsync(balance: 100_000m);
        var other = await AddOtherStoreAsync(setup);

        // The first payout's outcome is unknown: it keeps its account's hold until a lookup or a person settles it.
        var first = await StartAsync(setup, "a0", 25m);
        setup.Money.Next(MoneyScript.NotHappened);
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(first.RowId!)).State);

        // More payouts wait behind it than one pass of the worker takes, and all of them were queued
        // before the payout of the other store.
        for (var i = 1; i <= PayoutWithdrawals.Batch + 5; i++)
            Assert.Equal(PayoutStartOutcome.Started, (await StartAsync(setup, $"a{i}", 5m)).Outcome);
        var paid = await StartForAsync(setup, OtherStore, other, "b1", 25m);
        Assert.Equal(PayoutStartOutcome.Started, paid.Outcome);

        for (var i = 0; i < 3; i++)
            await PassAsync(setup);

        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(paid.RowId!)).State);
        Assert.Equal(25m, Assert.Single(Withdrawals(other)).Amount);

        // Nothing of the waiting account was sent, and every row of it says why it waits.
        Assert.Single(setup.Money.Calls);
        var waiting = (await RowsAsync()).Where(w => w.AccountId == setup.Account.Id && w.Id != first.RowId).ToList();
        Assert.Equal(PayoutWithdrawals.Batch + 5, waiting.Count);
        Assert.All(waiting, w => Assert.Equal((PayoutWithdrawalState.Queued, PayoutWithdrawals.WaitsForHoldText), (w.State, w.Error)));

        // A row that waits for the hold costs no pass anything until the hold is free.
        var work = await setup.Payouts.FindWorkAsync();
        Assert.Empty(work.Process.Intersect(waiting.Select(w => w.Id)));
        Assert.Empty(setup.Money.Violations);
        Assert.Empty(other.Exchange.Money.Violations);
    }

    [Fact]
    public async Task Payouts_that_waited_are_sent_in_the_order_they_were_queued_once_the_account_is_free()
    {
        var setup = await SetupAsync(balance: 100_000m);
        // The first one left the account, its answer was lost, and the exchange does not list it yet.
        var first = await StartAsync(setup, "a0", 25m);
        setup.Money.Next(MoneyScript.Lost with { NeverListed = true });
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(first.RowId!)).State);

        // More than one pass takes, each with an amount of its own.
        var queued = new List<decimal>();
        for (var i = 1; i <= PayoutWithdrawals.Batch + 20; i++)
        {
            var amount = 5m + i * 0.01m;
            queued.Add(amount);
            Assert.Equal(PayoutStartOutcome.Started, (await StartAsync(setup, $"a{i}", amount)).Outcome);
        }
        for (var i = 0; i < 3; i++)
            await PassAsync(setup);
        Assert.Single(setup.Money.Calls);

        // Now the exchange lists the first one: the next lookup finds it, and the hold is free.
        setup.Money.Change((await RowAsync(first.RowId!)).ClientId, r => r.NeverListed = false);
        await AgeAsync(TimeSpan.FromMinutes(10));
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(first.RowId!)).State);
        Assert.Null(await HolderAsync(setup));

        for (var i = 0; i < 3; i++)
            await PassAsync(setup);

        Assert.Equal(queued, Withdrawals(setup).Skip(1).Select(r => r.Amount).ToList());
        Assert.All(await RowsAsync(), w => Assert.Equal(PayoutWithdrawalState.Accepted, w.State));
        Assert.Empty(setup.Money.Violations);
    }

    [Fact]
    public async Task A_row_that_waits_for_the_hold_keeps_the_time_it_was_queued_at()
    {
        var setup = await SetupAsync();
        var first = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.NotHappened);
        await PassAsync(setup);
        var second = await StartAsync(setup, "p2", 30m);
        var queuedAt = (await RowAsync(second.RowId!)).NextLookupAt;
        Assert.NotNull(queuedAt);

        await PassAsync(setup);
        await PassAsync(setup);

        var waiting = await RowAsync(second.RowId!);
        Assert.Equal((PayoutWithdrawalState.Queued, PayoutWithdrawals.WaitsForHoldText, queuedAt), (waiting.State, waiting.Error, waiting.NextLookupAt));
        Assert.Equal(AccountLimits.PayoutHolder(first.RowId!), await HolderAsync(setup));
    }

    [Fact]
    public async Task A_row_that_waited_is_taken_again_in_the_pass_after_the_hold_is_free()
    {
        var setup = await SetupAsync();
        var first = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.NotHappened);
        await PassAsync(setup);
        var second = await StartAsync(setup, "p2", 30m);
        await PassAsync(setup);
        Assert.DoesNotContain(second.RowId!, (await setup.Payouts.FindWorkAsync()).Process);

        // A person says that the first one did not happen: its hold is free.
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"ExchangeAccountLimits\" SET \"HeldBy\" = NULL, \"HeldSince\" = NULL");
        Assert.Contains(second.RowId!, (await setup.Payouts.FindWorkAsync()).Process);

        // And so it is while a run of the same exchange account has the hold: the row waits for it at no cost.
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"ExchangeAccountLimits\" SET \"HeldBy\" = '{AccountLimits.RunHolder("run-1")}', \"HeldSince\" = now()");
        Assert.DoesNotContain(second.RowId!, (await setup.Payouts.FindWorkAsync()).Process);

        // The row that has the hold itself is always taken.
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"ExchangeAccountLimits\" SET \"HeldBy\" = '{AccountLimits.PayoutHolder(second.RowId!)}', \"HeldSince\" = now()");
        Assert.Contains(second.RowId!, (await setup.Payouts.FindWorkAsync()).Process);
    }

    [Fact]
    public async Task Withdrawals_of_an_account_the_exchange_slowed_down_keep_no_other_account_from_being_followed()
    {
        var setup = await SetupAsync(balance: 100_000m);
        var other = await AddOtherStoreAsync(setup, "whitebit");

        // More accepted withdrawals of one account than one pass takes.
        for (var i = 1; i <= PayoutWithdrawals.Batch + 5; i++)
            Assert.Equal(PayoutStartOutcome.Started, (await StartAsync(setup, $"a{i}", 5m)).Outcome);
        var followed = await StartForAsync(setup, OtherStore, other, "b1", 25m);
        for (var i = 0; i < 3; i++)
            await PassAsync(setup);
        Assert.All(await RowsAsync(), w => Assert.Equal(PayoutWithdrawalState.Accepted, w.State));

        // The exchange of the first account asked for fewer requests, for a long time.
        var slowed = (await RowAsync((await RowsAsync())[0].Id)).HoldKey;
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"ExchangeAccountLimits\" SET \"RateLimitedUntil\" = now() + interval '10 minutes' WHERE \"HoldKey\" = '{slowed}'");
        var row = await RowAsync(followed.RowId!);
        other.Exchange.Money.Change(row.ClientId, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "tx-b1"; r.Fee = 1m; });
        await AgeAsync(TimeSpan.FromMinutes(2));

        var lookups = setup.Money.LookupCalls;
        await PassAsync(setup);
        await PassAsync(setup);

        Assert.Equal((PayoutWithdrawalState.Completed, "tx-b1"), ((await RowAsync(row.Id)).State, (await RowAsync(row.Id)).TxId));
        Assert.Equal(PayoutState.Completed, setup.Gateway["b1"].State);
        // Nothing was asked of the exchange that wants fewer requests, and its rows cost the pass nothing.
        Assert.Equal(lookups, setup.Money.LookupCalls);
        Assert.Empty((await setup.Payouts.FindWorkAsync()).Process);

        // Once the wait is over they are followed again.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"ExchangeAccountLimits\" SET \"RateLimitedUntil\" = now() - interval '1 second'");
        Assert.Equal(PayoutWithdrawals.Batch, (await setup.Payouts.FindWorkAsync()).Process.Count);
    }

    [Fact]
    public async Task Every_withdrawal_on_its_way_is_compared_with_BTCPay_however_many_there_are()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);

        // As many older withdrawals on their way as one pass compares, none of which needs anything.
        await using (var db = database.CreateContext())
        {
            for (var i = 0; i < PayoutWithdrawals.CompareBatch; i++)
            {
                db.PayoutWithdrawals.Add(new PayoutWithdrawalData
                {
                    Id = $"ghost-{i:D5}", PayoutId = $"ghost-payout-{i:D5}", StoreId = row.StoreId, AccountId = row.AccountId,
                    AccountKey = row.AccountKey, HoldKey = row.HoldKey, Asset = row.Asset, NetworkId = row.NetworkId, Chain = row.Chain,
                    Address = row.Address, PayoutAmount = 5m, RequestAmount = 5m, ConfirmedFee = 1m, FeeMode = row.FeeMode,
                    ClientId = $"ghost-client-{i:D5}", State = PayoutWithdrawalState.Accepted, SyncedState = PayoutWithdrawals.MissingMark,
                    ExternalId = $"ghost-external-{i:D5}", StartedBy = User, RequestedAt = row.CreatedAt.AddHours(-1),
                    CreatedAt = row.CreatedAt.AddHours(-1).AddMilliseconds(i), UpdatedAt = row.CreatedAt
                });
            }
            await db.SaveChangesAsync();
        }

        setup.Gateway.Change("p1", p => p with { State = PayoutState.Cancelled, Proof = null });
        await PassAsync(setup);
        await PassAsync(setup);

        // The newest one was reached in the second pass.
        Assert.Equal(PayoutWithdrawals.CancelledMark, (await RowAsync(row.Id)).SyncedState);

        // And the list starts over: what changes for an old one is seen as well.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"SyncedState\" = NULL WHERE \"Id\" = 'ghost-00000'");
        await PassAsync(setup);
        await PassAsync(setup);
        await using (var db = database.CreateContext())
            Assert.Equal(PayoutWithdrawals.MissingMark, (await db.PayoutWithdrawals.AsNoTracking().SingleAsync(w => w.Id == "ghost-00000")).SyncedState);
    }
}
