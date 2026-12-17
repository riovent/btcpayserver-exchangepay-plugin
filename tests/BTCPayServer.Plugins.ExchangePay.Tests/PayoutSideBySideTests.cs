using System.Diagnostics;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The worker works every exchange account by itself. An exchange that does not answer holds up its own
/// accounts only, the payouts of one account still leave one after the other, an exchange has a set
/// number of places and takes none of another's, and a worker that is stopped has nothing under way when
/// it says so.
/// </summary>
public sealed partial class PayoutWithdrawalTests
{
    /// <summary>Far more than anything here takes; a test that waits this long has failed.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(40);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// An exchange that does not answer a request that moves money until the test lets it. The request has
    /// arrived and is decided there; only its answer does not come.
    /// </summary>
    private sealed class Silent
    {
        private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waiting;

        /// <param name="stopped">Ends the wait for the answer the way a stopped server ends a request over the network.</param>
        /// <param name="letGo">How long the request takes to end once it was stopped.</param>
        public Silent(TestAccount account, CancellationToken stopped = default, TimeSpan letGo = default)
        {
            account.Exchange.Money.BeforeAnswer = async _ =>
            {
                Interlocked.Increment(ref _waiting);
                _asked.TrySetResult();
                try
                {
                    await _answer.Task.WaitAsync(stopped);
                }
                catch (OperationCanceledException)
                {
                    await Task.Delay(letGo, CancellationToken.None);
                    throw;
                }
            };
        }

        /// <summary>Ends once a request waits for its answer.</summary>
        public Task Asked => _asked.Task.WaitAsync(Patience);

        /// <summary>How many requests have waited for an answer so far.</summary>
        public int Requests => Volatile.Read(ref _waiting);

        public void Answer() => _answer.TrySetResult();
    }

    private static async Task UntilAsync(Func<Task<bool>> done, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!await done())
        {
            Assert.True(watch.Elapsed < Patience, $"Waited too long until {what}.");
            await Task.Delay(25, Cancel);
        }
    }

    private static Task UntilAsync(Func<bool> done, string what) => UntilAsync(() => Task.FromResult(done()), what);

    private Task UntilStateAsync(string rowId, PayoutWithdrawalState state, string what) =>
        UntilAsync(async () => (await RowAsync(rowId)).State == state, what);

    /// <summary>A pass that does not wait for the accounts it gave work to.</summary>
    private async Task PassWithoutWaitingAsync(Setup setup)
    {
        await SyncAsync(setup.Host);
        await setup.Worker.PassAsync(TimeSpan.Zero, Cancel).WaitAsync(Patience);
    }

    private static Task IdleAsync(Setup setup) => setup.Worker.WhenIdleAsync().WaitAsync(Patience);

    [Fact]
    public async Task An_exchange_that_does_not_answer_holds_up_its_own_account_only()
    {
        var setup = await SetupAsync();
        var other = await AddOtherStoreAsync(setup, "whitebit");
        var silent = new Silent(setup.Account);
        var slow = await StartAsync(setup, "a1", 25m);
        var behind = await StartAsync(setup, "a2", 30m);
        var paid = await StartForAsync(setup, OtherStore, other, "b1", 25m);

        await PassWithoutWaitingAsync(setup);
        await silent.Asked;

        // The other account's payout is sent while the first exchange has not answered.
        await UntilStateAsync(paid.RowId!, PayoutWithdrawalState.Accepted, "the other account's payout was sent");
        Assert.Equal(PayoutWithdrawalState.Sending, (await RowAsync(slow.RowId!)).State);
        await UntilAsync(() => setup.Worker.AccountsAtWork == 1, "only the account of the silent exchange was at work");

        // Later passes work what is new at the other account, and nothing of the account that is at work.
        var later = await StartForAsync(setup, OtherStore, other, "b2", 40m);
        await PassWithoutWaitingAsync(setup);
        await UntilStateAsync(later.RowId!, PayoutWithdrawalState.Accepted, "the other account's later payout was sent");
        await PassWithoutWaitingAsync(setup);
        await UntilAsync(() => setup.Worker.AccountsAtWork == 1, "only the account of the silent exchange was at work again");

        Assert.Equal(["b1", "b2"], (await RowsAsync()).Where(w => w.RequestedAt != null && w.AccountId == other.Id).Select(w => w.PayoutId));
        Assert.Equal(2, Withdrawals(other).Count);
        Assert.Equal(1, silent.Requests);
        Assert.Single(setup.Money.Calls);
        Assert.Equal(PayoutWithdrawalState.Sending, (await RowAsync(slow.RowId!)).State);
        Assert.Null((await RowAsync(behind.RowId!)).RequestedAt);

        // The exchange answers: its account's work goes on where it was, in the order it was found in.
        silent.Answer();
        await IdleAsync(setup);
        await PassAsync(setup);

        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(slow.RowId!)).State);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(behind.RowId!)).State);
        Assert.Equal([25m, 30m], Withdrawals(setup.Account).Select(w => w.Amount));
        Assert.Equal(0, setup.Worker.AccountsAtWork);
        Assert.Empty(setup.Money.Violations);
        Assert.Empty(other.Exchange.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task Accounts_are_worked_side_by_side_and_the_payouts_of_each_leave_one_after_the_other()
    {
        var setup = await SetupAsync(balance: 100_000m);
        var other = await AddOtherStoreAsync(setup);
        other.Exchange.Money.SetBalance("USDT", 100_000m);

        // The first request of each exchange is answered only once the other exchange was asked too, and
        // each exchange counts how many of its requests are open at the same time.
        var asked = new[] { NewSignal(), NewSignal() };
        var open = new int[2];
        var most = new int[2];
        var met = new bool[2];
        void Watch(TestAccount account, int me)
        {
            account.Exchange.Money.BeforeAnswer = async _ =>
            {
                var now = Interlocked.Increment(ref open[me]);
                if (now > Volatile.Read(ref most[me]))
                    Volatile.Write(ref most[me], now);
                asked[me].TrySetResult();
                await asked[1 - me].Task.WaitAsync(Patience);
                met[me] = true;
                await Task.Delay(5);
                Interlocked.Decrement(ref open[me]);
            };
        }
        Watch(setup.Account, 0);
        Watch(other, 1);

        var rows = new List<string>();
        for (var i = 1; i <= 6; i++)
        {
            rows.Add((await StartAsync(setup, $"a{i}", 10m + i)).RowId!);
            rows.Add((await StartForAsync(setup, OtherStore, other, $"b{i}", 20m + i)).RowId!);
        }

        // A pass that waits for all its work.
        await PassAsync(setup);

        Assert.True(met[0] && met[1], "The two exchanges were not asked side by side.");
        Assert.Equal((1, 1), (most[0], most[1]));
        Assert.Equal(Enumerable.Range(1, 6).Select(i => 10m + i), Withdrawals(setup.Account).Select(w => w.Amount));
        Assert.Equal(Enumerable.Range(1, 6).Select(i => 20m + i), Withdrawals(other).Select(w => w.Amount));
        foreach (var rowId in rows)
            Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(rowId)).State);
        Assert.Equal(0, setup.Worker.AccountsAtWork);
        Assert.Empty(setup.Money.Violations);
        Assert.Empty(other.Exchange.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task An_exchange_has_a_set_number_of_places_and_takes_none_of_another_exchange()
    {
        var setup = await SetupAsync();
        var accounts = new List<(string Store, TestAccount Account)> { (Store, setup.Account) };
        for (var i = 1; i < SettlementWorker.AccountsOfAnExchangeAtOnce + 2; i++)
        {
            var store = $"store-side-by-side-{i}";
            setup.Host.Stores.Put(new BTCPayServer.Data.StoreData { Id = store });
            accounts.Add((store, await AddPayingAsync(setup.Host, store, "okx", 1000m)));
        }
        var elsewhere = await AddOtherStoreAsync(setup, "whitebit");

        // None of the accounts at the first exchange gets an answer.
        var answer = NewSignal();
        var waiting = 0;
        foreach (var (_, account) in accounts)
        {
            account.Exchange.Money.BeforeAnswer = async _ =>
            {
                Interlocked.Increment(ref waiting);
                await answer.Task;
            };
        }
        var rows = new List<string>();
        for (var i = 0; i < accounts.Count; i++)
            rows.Add((await StartForAsync(setup, accounts[i].Store, accounts[i].Account, $"p{i}", 25m)).RowId!);
        var paid = await StartForAsync(setup, OtherStore, elsewhere, "elsewhere", 25m);

        await PassWithoutWaitingAsync(setup);

        // As many of its accounts as the exchange has places for are asked, the others wait for a place.
        await UntilAsync(() => Volatile.Read(ref waiting) == SettlementWorker.AccountsOfAnExchangeAtOnce, "the exchange's places were taken");
        await UntilStateAsync(paid.RowId!, PayoutWithdrawalState.Accepted, "the payout at the other exchange was sent");
        await Task.Delay(300, Cancel);
        Assert.Equal(SettlementWorker.AccountsOfAnExchangeAtOnce, Volatile.Read(ref waiting));
        await UntilAsync(() => setup.Worker.AccountsAtWork == accounts.Count, "only the accounts of the silent exchange were at work");

        // A pass in the meantime gives none of them a second piece of work.
        await PassWithoutWaitingAsync(setup);
        Assert.Equal(SettlementWorker.AccountsOfAnExchangeAtOnce, Volatile.Read(ref waiting));

        answer.SetResult();
        await IdleAsync(setup);
        Assert.Equal(accounts.Count, waiting);
        foreach (var rowId in rows)
            Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(rowId)).State);
        Assert.All(accounts, a => Assert.Empty(a.Account.Exchange.Money.Violations));
        Assert.All(accounts, a => Assert.Single(a.Account.Exchange.Money.Calls));
    }

    [Fact]
    public async Task A_pass_that_waits_for_all_its_work_is_over_only_when_the_slowest_account_is()
    {
        var setup = await SetupAsync();
        var other = await AddOtherStoreAsync(setup, "whitebit");
        var silent = new Silent(setup.Account);
        var slow = await StartAsync(setup, "a1", 25m);
        var paid = await StartForAsync(setup, OtherStore, other, "b1", 25m);

        await SyncAsync(setup.Host);
        var pass = setup.Worker.PassAsync(Cancel);
        await silent.Asked;
        await UntilStateAsync(paid.RowId!, PayoutWithdrawalState.Accepted, "the other account's payout was sent");
        await Task.Delay(200, Cancel);
        Assert.False(pass.IsCompleted, "The pass was over while an account was at work.");

        silent.Answer();
        await pass.WaitAsync(Patience);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(slow.RowId!)).State);
        Assert.Equal(0, setup.Worker.AccountsAtWork);
    }

    [Fact]
    public async Task A_pass_waits_for_its_accounts_no_longer_than_it_was_told_and_not_at_all_when_they_are_done()
    {
        var setup = await SetupAsync();
        var silent = new Silent(setup.Account);
        var slow = await StartAsync(setup, "a1", 25m);

        // Told to wait a moment for an exchange that does not answer: the pass is over after that moment.
        await SyncAsync(setup.Host);
        var watch = Stopwatch.StartNew();
        await setup.Worker.PassAsync(TimeSpan.FromMilliseconds(400), Cancel).WaitAsync(Patience);
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(350), Patience / 2);
        Assert.Equal(1, setup.Worker.AccountsAtWork);
        Assert.Equal(PayoutWithdrawalState.Sending, (await RowAsync(slow.RowId!)).State);

        silent.Answer();
        await IdleAsync(setup);

        // Told to wait long for work that is done at once: the pass is over when the work is.
        var quick = await StartAsync(setup, "a2", 30m);
        await SyncAsync(setup.Host);
        watch.Restart();
        await setup.Worker.PassAsync(Patience * 4, Cancel).WaitAsync(Patience);
        Assert.True(watch.Elapsed < Patience / 2, "The pass waited although its work was done.");
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(quick.RowId!)).State);
        Assert.Equal(0, setup.Worker.AccountsAtWork);
    }

    [Fact]
    public async Task The_wait_until_the_next_pass_counts_the_time_a_pass_waited_for_an_account_at_work()
    {
        var setup = await SetupAsync();
        var worker = setup.Worker;
        var tick = SettlementWorker.Tick;

        // Nothing at work: the worker waits its whole time, however long the pass took.
        Assert.Equal(tick, worker.UntilNextPass(TimeSpan.Zero));
        Assert.Equal(tick, worker.UntilNextPass(tick / 2));
        Assert.Equal(tick, worker.UntilNextPass(tick * 3));

        var silent = new Silent(setup.Account);
        await StartAsync(setup, "a1", 25m);
        await PassWithoutWaitingAsync(setup);
        await silent.Asked;

        // An account at work: what the pass waited for it is not waited a second time.
        Assert.Equal(tick, worker.UntilNextPass(TimeSpan.Zero));
        Assert.Equal(tick - TimeSpan.FromSeconds(2), worker.UntilNextPass(TimeSpan.FromSeconds(2)));
        Assert.Equal(TimeSpan.Zero, worker.UntilNextPass(tick));
        Assert.Equal(TimeSpan.Zero, worker.UntilNextPass(tick * 3));

        silent.Answer();
        await IdleAsync(setup);
        Assert.Equal(tick, worker.UntilNextPass(tick));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pass_that_is_stopped_has_nothing_under_way_when_it_says_so(bool waitsWithoutEnd)
    {
        var setup = await SetupAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        // The request to the exchange takes a moment to end after the stop, as one over the network does.
        var silent = new Silent(setup.Account, stop.Token, letGo: TimeSpan.FromMilliseconds(400));
        var started = await StartAsync(setup, "a1", 25m);

        await SyncAsync(setup.Host);
        var pass = waitsWithoutEnd ? setup.Worker.PassAsync(stop.Token) : setup.Worker.PassAsync(Patience * 4, stop.Token);
        await silent.Asked;
        Assert.Equal(1, setup.Worker.AccountsAtWork);

        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass.WaitAsync(Patience));
        Assert.Equal(0, setup.Worker.AccountsAtWork);

        // The request had left and its answer never came. Its row says that nobody knows what became of
        // it, and a pass of the server that runs next asks the exchange.
        Assert.Equal(PayoutWithdrawalState.Unknown, (await RowAsync(started.RowId!)).State);
        silent.Answer();
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(started.RowId!)).State);
        Assert.Single(Withdrawals(setup));
        Assert.Empty(setup.Money.Violations);
    }

    [Fact]
    public async Task The_running_worker_keeps_working_the_other_accounts_while_an_exchange_does_not_answer()
    {
        var setup = await SetupAsync();
        var other = await AddOtherStoreAsync(setup, "whitebit");
        var silent = new Silent(setup.Account);
        var slow = await StartAsync(setup, "a1", 25m);
        var first = await StartForAsync(setup, OtherStore, other, "b1", 25m);
        await SyncAsync(setup.Host);

        var worker = setup.Worker;
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await silent.Asked;
            await UntilStateAsync(first.RowId!, PayoutWithdrawalState.Accepted, "the other account's payout was sent");

            // Sent by a later pass of the worker itself, which the silent exchange does not hold back.
            var second = await StartForAsync(setup, OtherStore, other, "b2", 40m);
            await UntilAsync(async () =>
            {
                await SyncAsync(setup.Host);
                return (await RowAsync(second.RowId!)).State == PayoutWithdrawalState.Accepted;
            }, "the other account's later payout was sent");

            Assert.Equal(PayoutWithdrawalState.Sending, (await RowAsync(slow.RowId!)).State);
            Assert.Single(setup.Money.Calls);
            // The other account's lane ends a moment after its payout is written as sent.
            await UntilAsync(() => worker.AccountsAtWork == 1, "only the account of the silent exchange was at work");
        }
        finally
        {
            silent.Answer();
            await worker.StopAsync(CancellationToken.None).WaitAsync(Patience);
        }
        Assert.Equal(0, worker.AccountsAtWork);
        Assert.Empty(other.Exchange.Money.Violations);
    }

    /// <summary>The database, away at the times a test says so.</summary>
    private sealed class AwayAtTimes(IDbContextFactory<ExchangePayDbContext> inner) : IDbContextFactory<ExchangePayDbContext>
    {
        public volatile bool Away;

        public ExchangePayDbContext CreateDbContext() =>
            Away ? throw new InvalidOperationException("The database is away.") : inner.CreateDbContext();
    }

    [Fact]
    public async Task A_worker_that_is_stopped_between_two_passes_has_stopped_only_when_its_accounts_have()
    {
        AwayAtTimes? away = null;
        var host = await TestHost.CreateAsync(database, configure: services =>
            services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(away = new AwayAtTimes(database.Factory)));
        await SyncAsync(host);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        var setup = new Setup(host, await AddPayingAsync(host, Store, "okx", 1000m));
        var silent = new Silent(setup.Account);
        await StartAsync(setup, "a1", 25m);
        await SyncAsync(host);

        var worker = setup.Worker;
        await worker.StartAsync(CancellationToken.None);
        Task? stopping = null;
        try
        {
            await silent.Asked;
            // The database is away: the worker's next pass fails at its first question, and the worker
            // waits for the pass after it, with an account still at work.
            away!.Away = true;
            await UntilAsync(() => host.Logs.Of<SettlementWorker>().Any(l => l.Message.StartsWith("A pass of the settlement worker failed", StringComparison.Ordinal)),
                "a pass of the worker had failed");

            stopping = worker.StopAsync(CancellationToken.None);
            await Task.Delay(400, Cancel);
            Assert.False(stopping.IsCompleted, "The worker said it had stopped while an account was at work.");
            Assert.Equal(1, worker.AccountsAtWork);
        }
        finally
        {
            away!.Away = false;
            silent.Answer();
            await (stopping ?? worker.StopAsync(CancellationToken.None)).WaitAsync(Patience);
        }
        Assert.Equal(0, worker.AccountsAtWork);
    }
}
