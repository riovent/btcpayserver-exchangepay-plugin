using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What a pass of the settlement worker looks for. Each of its lists takes on a set number of rows, so
/// what cannot be worked now must not be looked for: nothing on behalf of an exchange account that is
/// still at work on what an earlier pass gave it.
/// </summary>
public sealed class SettlementWorkerFindTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-worker-finds";
    private const string AtWork = "okx:at-work";
    private const string Free = "okx:free";

    private sealed record Setup(TestHost Host, DateTimeOffset Now)
    {
        public SettlementWorker Worker => Host.Get<SettlementWorker>();
        public PayoutWithdrawals Payouts => Host.Get<PayoutWithdrawals>();
    }

    private async Task<Setup> SetupAsync()
    {
        var host = await TestHost.CreateAsync(database);
        var now = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));
        host.Time.Now = now;
        return new Setup(host, now);
    }

    private async Task SaveAsync(params object[] rows)
    {
        await using var db = database.CreateContext();
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private static string Name(string account) => account[(account.IndexOf(':') + 1)..];

    private static SettlementRunData Run(string id, string account, DateTimeOffset createdAt, bool finished = false) => new()
    {
        Id = id, StoreId = Store, AccountId = "account-" + Name(account), AccountKey = account, HoldKey = account,
        Kind = SettlementRunKind.Forward, Asset = "USDT", PoolId = "pool-of-" + id, Amount = 10m, ReservedAmount = 0m,
        State = finished ? SettlementRunState.Failed : SettlementRunState.Ready, CreatedAt = createdAt, UpdatedAt = createdAt,
        FinishedAt = finished ? createdAt : null
    };

    private static SettlementStepData Step(string id, string runId, SettlementStepState state, DateTimeOffset at,
        DateTimeOffset? nextLookupAt = null, DateTimeOffset? lookupUntil = null) => new()
    {
        Id = id, RunId = runId, Seq = 1, Kind = SettlementStepKind.Withdraw, ClientId = "client-" + id, Asset = "USDT", Amount = 10m,
        State = state, NextLookupAt = nextLookupAt, LookupUntil = lookupUntil, CreatedAt = at, UpdatedAt = at
    };

    private static SettlementPoolData Pool(string id, string account, DateTimeOffset now, DateTimeOffset? planAfter) => new()
    {
        Id = id, StoreId = Store, AccountKey = account, Asset = "A" + id, Available = 5m, PlanAfter = planAfter, UpdatedAt = now
    };

    private static PayoutWithdrawalData Payout(string id, string account, PayoutWithdrawalState state, DateTimeOffset at,
        string? synced = null, DateTimeOffset? nextLookupAt = null, DateTimeOffset? lookupUntil = null) => new()
    {
        Id = id, PayoutId = "payout-of-" + id, StoreId = Store, AccountId = "account-" + Name(account), AccountKey = account, HoldKey = account,
        Asset = "USDT", NetworkId = "tron", Chain = "TRX", Address = "TJRyWwFs9wTFGZg3JbrVriFbNfCug5tDeC", PayoutAmount = 25m, RequestAmount = 25m,
        ConfirmedFee = 1m, FeeMode = PayoutFeeMode.OnTop, ClientId = "client-" + id, State = state, SyncedState = synced,
        NextLookupAt = nextLookupAt, LookupUntil = lookupUntil, StartedBy = "user-1", CreatedAt = at, UpdatedAt = at,
        FinishedAt = state is PayoutWithdrawalState.Completed or PayoutWithdrawalState.NotSent ? at : null
    };

    /// <summary>One piece of every kind of work a pass looks for, for one exchange account.</summary>
    private static object[] WorkOf(string account, DateTimeOffset now)
    {
        var n = Name(account);
        var before = now.AddMinutes(-10);
        return
        [
            // A run to carry on.
            Run($"run-{n}", account, before),
            // A request that was settled as not sent and is due for a late lookup.
            Run($"run-late-{n}", account, before, finished: true),
            Step($"step-late-{n}", $"run-late-{n}", SettlementStepState.NotSent, before, nextLookupAt: before, lookupUntil: now.AddHours(1)),
            // An open request of a run that has ended.
            Run($"run-ended-{n}", account, before, finished: true),
            Step($"step-open-{n}", $"run-ended-{n}", SettlementStepState.Accepted, before, nextLookupAt: before),
            // A pool that was never planned, and one that is due.
            Pool($"fresh-{n}", account, now, planAfter: null),
            Pool($"due-{n}", account, now, planAfter: before)
        ];
    }

    [Fact]
    public async Task While_no_account_is_at_work_a_pass_finds_the_work_of_every_account()
    {
        var setup = await SetupAsync();
        await SaveAsync([.. WorkOf(AtWork, setup.Now), .. WorkOf(Free, setup.Now)]);

        var found = await setup.Worker.FindAsync([], TestContext.Current.CancellationToken);

        Assert.Equal([("run-at-work", AtWork), ("run-free", Free)], found.Runs.Order());
        Assert.Equal([AtWork, Free], found.LateKeys.Order());
        Assert.Equal([("step-open-at-work", "run-ended-at-work", AtWork), ("step-open-free", "run-ended-free", Free)], found.LeftOpen.Order());
        Assert.Equal([("fresh-at-work", Store), ("fresh-free", Store)], found.Fresh.Order());
        Assert.Equal([("due-at-work", AtWork), ("due-free", Free)], found.Due.Order());
    }

    [Fact]
    public async Task Nothing_is_looked_for_on_behalf_of_an_account_that_is_at_work()
    {
        var setup = await SetupAsync();
        await SaveAsync([.. WorkOf(AtWork, setup.Now), .. WorkOf(Free, setup.Now)]);

        var found = await setup.Worker.FindAsync([AtWork, "okx:another-at-work"], TestContext.Current.CancellationToken);

        Assert.Equal(("run-free", Free), Assert.Single(found.Runs));
        Assert.Equal(Free, Assert.Single(found.LateKeys));
        Assert.Equal(("step-open-free", "run-ended-free", Free), Assert.Single(found.LeftOpen));
        Assert.Equal(("due-free", Free), Assert.Single(found.Due));
        // A pool that was never planned only gets its time: that asks no exchange, and waits for no account.
        Assert.Equal([("fresh-at-work", Store), ("fresh-free", Store)], found.Fresh.Order());
    }

    [Fact]
    public async Task A_late_lookup_of_a_payout_is_looked_for_like_one_of_a_run_and_not_for_an_account_at_work()
    {
        var setup = await SetupAsync();
        var before = setup.Now.AddMinutes(-10);
        await SaveAsync(
            Payout("late-at-work", AtWork, PayoutWithdrawalState.NotSent, before, nextLookupAt: before, lookupUntil: setup.Now.AddHours(1)),
            Payout("late-free", Free, PayoutWithdrawalState.Failed, before, nextLookupAt: before, lookupUntil: setup.Now.AddHours(1)));

        Assert.Equal([AtWork, Free], (await setup.Worker.FindAsync([], TestContext.Current.CancellationToken)).LateKeys.Order());
        Assert.Equal(Free, Assert.Single((await setup.Worker.FindAsync([AtWork], TestContext.Current.CancellationToken)).LateKeys));
    }

    [Fact]
    public async Task What_waits_for_an_account_at_work_takes_no_place_from_the_work_of_another()
    {
        var setup = await SetupAsync();
        var rows = new List<object>();
        // More of every kind than a pass takes on, all of one account and all of it older than the other
        // account's one piece of each.
        for (var i = 0; i < SettlementWorker.Batch + 5; i++)
        {
            var at = setup.Now.AddHours(-2).AddSeconds(i);
            rows.Add(Run($"run-{i:D3}", AtWork, at));
            rows.Add(Run($"run-ended-{i:D3}", AtWork, at, finished: true));
            rows.Add(Step($"step-open-{i:D3}", $"run-ended-{i:D3}", SettlementStepState.Unknown, at, nextLookupAt: at));
            rows.Add(Pool($"due-{i:D3}", AtWork, setup.Now, planAfter: at));
        }
        rows.AddRange(WorkOf(Free, setup.Now));
        await SaveAsync([.. rows]);

        // A pass that looked for everything would be full of what it cannot work.
        var all = await setup.Worker.FindAsync([], TestContext.Current.CancellationToken);
        Assert.Equal(SettlementWorker.Batch, all.Runs.Count);
        Assert.Equal(SettlementWorker.Batch, all.LeftOpen.Count);
        Assert.Equal(SettlementWorker.Batch, all.Due.Count);
        Assert.DoesNotContain(all.Runs, r => r.HoldKey == Free);
        Assert.DoesNotContain(all.LeftOpen, s => s.HoldKey == Free);
        Assert.DoesNotContain(all.Due, p => p.AccountKey == Free);

        var found = await setup.Worker.FindAsync([AtWork], TestContext.Current.CancellationToken);
        Assert.Equal(("run-free", Free), Assert.Single(found.Runs));
        Assert.Equal(("step-open-free", "run-ended-free", Free), Assert.Single(found.LeftOpen));
        Assert.Equal(("due-free", Free), Assert.Single(found.Due));
    }

    /// <summary>
    /// For one account: a payout row to send, one that has ended and is not yet told to BTCPay, and one on
    /// its way whose payout BTCPay shows as if nothing had been sent. The row to send is on its way as
    /// well, and BTCPay has no payout for it: that is to be noted too.
    /// </summary>
    private static object[] PayoutsOf(Setup setup, string account)
    {
        var n = Name(account);
        var before = setup.Now.AddMinutes(-10);
        var onItsWay = Payout($"way-{n}", account, PayoutWithdrawalState.Accepted, before, nextLookupAt: setup.Now.AddHours(1));
        setup.Host.Payouts.Put(Store, onItsWay.PayoutId, "USDT", 25m, "tron:" + onItsWay.Address);
        return
        [
            Payout($"send-{n}", account, PayoutWithdrawalState.Queued, before),
            Payout($"ended-{n}", account, PayoutWithdrawalState.Completed, before),
            onItsWay
        ];
    }

    [Fact]
    public async Task The_payout_rows_of_every_account_are_found_and_each_names_its_account()
    {
        var setup = await SetupAsync();
        await SaveAsync([.. PayoutsOf(setup, AtWork), .. PayoutsOf(setup, Free)]);

        var work = await setup.Payouts.FindWorkAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["send-at-work", "send-free"], work.Process.Order());
        Assert.Equal(["ended-at-work", "ended-free", "send-at-work", "send-free", "way-at-work", "way-free"], work.Sync.Order());
        // The worker asks for the account of every row it was given.
        Assert.Equal(work.Process.Concat(work.Sync).Distinct().Order(), work.HoldKeys.Keys.Order());
        Assert.All(work.HoldKeys, row => Assert.Equal(row.Key.EndsWith("-at-work", StringComparison.Ordinal) ? AtWork : Free, row.Value));
    }

    [Fact]
    public async Task No_payout_row_of_an_account_at_work_is_found_whichever_way_it_would_have_been()
    {
        var setup = await SetupAsync();
        await SaveAsync([.. PayoutsOf(setup, AtWork), .. PayoutsOf(setup, Free)]);

        var work = await setup.Payouts.FindWorkAsync([AtWork], TestContext.Current.CancellationToken);

        Assert.Equal("send-free", Assert.Single(work.Process));
        Assert.Equal(["ended-free", "send-free", "way-free"], work.Sync.Order());
        Assert.Equal(["ended-free", "send-free", "way-free"], work.HoldKeys.Keys.Order());
        Assert.All(work.HoldKeys.Values, key => Assert.Equal(Free, key));
    }

    [Fact]
    public async Task The_payout_rows_that_wait_for_an_account_at_work_take_no_place_from_the_rows_of_another()
    {
        var setup = await SetupAsync();
        var rows = new List<object>();
        for (var i = 0; i < PayoutWithdrawals.Batch + 5; i++)
        {
            var at = setup.Now.AddHours(-2).AddSeconds(i);
            rows.Add(Payout($"send-{i:D3}", AtWork, PayoutWithdrawalState.Queued, at));
            rows.Add(Payout($"ended-{i:D3}", AtWork, PayoutWithdrawalState.Completed, at));
        }
        var before = setup.Now.AddMinutes(-10);
        rows.Add(Payout("send-free", Free, PayoutWithdrawalState.Queued, before));
        rows.Add(Payout("ended-free", Free, PayoutWithdrawalState.Completed, before));
        await SaveAsync([.. rows]);

        var all = await setup.Payouts.FindWorkAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("send-free", all.Process);
        Assert.DoesNotContain("ended-free", all.Sync);

        var work = await setup.Payouts.FindWorkAsync([AtWork], TestContext.Current.CancellationToken);
        Assert.Equal("send-free", Assert.Single(work.Process));
        Assert.Equal(["ended-free", "send-free"], work.Sync.Order());
    }

    [Fact]
    public async Task The_exchange_of_an_account_is_read_from_the_key_its_work_is_kept_under()
    {
        // The worker gives each exchange its own places: the key of an account and the key its money is
        // held under both start with the exchange, also for an account whose exchange reports no id.
        var named = AccountService.DeriveAccountKey("okx", "12345", "api-key");
        var unnamed = AccountService.DeriveAccountKey("bitstamp", null, "api-key");

        Assert.Equal("okx", AccountService.ExchangeOfKey(AccountService.HoldKey("okx", "12345", named)));
        Assert.Equal("bitstamp", AccountService.ExchangeOfKey(AccountService.HoldKey("bitstamp", null, unnamed)));
        Assert.Equal("bitstamp", AccountService.ExchangeOfKey(unnamed));
        await Task.CompletedTask;
    }
}
