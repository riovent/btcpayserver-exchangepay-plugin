using System.Net;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>Which exchange accounts are read, how often, for which window, and what happens when a read fails.</summary>
public sealed class DepositWatcherTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WindowMargin = DepositAttributor.ClockSkew + TimeSpan.FromMinutes(1);

    private static int Reads(TestAccount account) => account.Exchange.DepositQueries.Count;

    private static ExchangeApiException RateLimited() =>
        new(ExchangeKind.Binance, HttpStatusCode.TooManyRequests, "-1003", "Too many requests.");

    private static ExchangeApiException Rejected(HttpStatusCode status = HttpStatusCode.Unauthorized) =>
        new(ExchangeKind.Binance, status, "-2015", "Invalid API-key, IP, or permissions for action.");

    // ---- Which accounts ---------------------------------------------------------------------------

    [Fact]
    public async Task An_account_no_invoice_waits_on_is_never_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);

        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await host.WatchAsync());

        Assert.Equal(0, Reads(account));
    }

    [Fact]
    public async Task Only_the_account_with_the_reservation_is_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var reserved = await host.AddAccountAsync(Store);
        var idle = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");

        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal(reserved.AccountKey, Assert.Single(await host.Watcher.LoadTargetsAsync()).AccountKey);
        // The baseline read of the reservation and the watcher's read.
        Assert.Equal(2, Reads(reserved));
        Assert.Equal(0, Reads(idle));
    }

    [Fact]
    public async Task A_released_reservation_is_still_read_until_its_late_window_ends()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.Reservations.ReleaseAsync(reservation.Id);

        var late = Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.False(late.Waiting);
        Assert.Equal(DepositWatcher.LateInterval, late.Interval);

        host.Time.Now = reservation.LateUntil - Second;
        Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(1, await host.WatchAsync());

        // The late window is over: the account has nothing to wait for and is left alone.
        host.Time.Now = reservation.LateUntil;
        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        host.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(2, Reads(account));
    }

    // ---- How often --------------------------------------------------------------------------------

    [Fact]
    public async Task A_waiting_account_is_read_once_per_interval_of_the_store()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        Assert.Equal(1, Reads(account));

        // The baseline read counts as a read: the next one is due a whole interval later.
        host.Advance(TimeSpan.FromSeconds(14));
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(0, await host.WatchAsync());

        host.Advance(TimeSpan.FromSeconds(14));
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(3, Reads(account));
    }

    public static TheoryData<string> Exchanges() => new(ExchangeRegistry.All.Select(d => d.Id));

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task The_interval_is_never_below_what_the_exchange_allows(string exchange)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, exchange);
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = ExchangePayStoreSettings.MinPollSeconds);
        await host.ReserveAsync(Store, "inv-1");
        var minimum = ExchangeRegistry.Find(exchange)!.MinPollInterval;
        var expected = minimum > TimeSpan.FromSeconds(ExchangePayStoreSettings.MinPollSeconds)
            ? minimum
            : TimeSpan.FromSeconds(ExchangePayStoreSettings.MinPollSeconds);

        var target = Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.True(target.Waiting);
        Assert.Equal(expected, target.Interval);

        host.Advance(expected - Second);
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(2, Reads(account));
    }

    [Fact]
    public void Some_exchange_allows_fewer_reads_than_the_fastest_setting_asks_for()
    {
        // Without such an exchange the test above would prove nothing about the lower limit.
        Assert.Contains(ExchangeRegistry.All, d => d.MinPollInterval > TimeSpan.FromSeconds(ExchangePayStoreSettings.MinPollSeconds));
    }

    [Theory]
    [InlineData(15)]
    [InlineData(45)]
    [InlineData(600)]
    public async Task A_longer_interval_of_the_store_is_kept(int pollSeconds)
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = pollSeconds);
        await host.ReserveAsync(Store, "inv-1");

        Assert.Equal(TimeSpan.FromSeconds(pollSeconds), Assert.Single(await host.Watcher.LoadTargetsAsync()).Interval);

        host.Advance(TimeSpan.FromSeconds(pollSeconds - 1));
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
    }

    [Fact]
    public async Task An_exchange_account_shared_by_two_stores_is_read_at_the_shorter_interval_of_the_two()
    {
        await using var host = await TestHost.CreateAsync(database);
        void Both(FakeExchange e) => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX");
        var a = await host.AddAccountAsync("store-a", uid: "777", configure: Both);
        var b = await host.AddAccountAsync("store-b", uid: "777", configure: Both);
        await host.SaveSettingsAsync("store-a", s => s.PollSeconds = 40);
        await host.SaveSettingsAsync("store-b", s => s.PollSeconds = 25);
        await host.ReserveAsync("store-a", "inv-a", "USDT");
        Assert.Equal(TimeSpan.FromSeconds(40), Assert.Single(await host.Watcher.LoadTargetsAsync()).Interval);

        // The claim is per asset, so the second store can wait on the same exchange account with another asset.
        await host.ReserveAsync("store-b", "inv-b", "USDC");

        var target = Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(a.AccountKey, target.AccountKey);
        Assert.Equal(b.AccountKey, target.AccountKey);
        Assert.Equal(TimeSpan.FromSeconds(25), target.Interval);
        Assert.Equal(["USDC", "USDT"], target.Assets.ToArray());
    }

    [Fact]
    public async Task With_a_push_connection_the_history_is_read_every_minute()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Push.Enabled = true;
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();
        var client = Assert.Single(host.Push.Created);

        Assert.Equal(DepositWatcher.PushedInterval, Assert.Single(await host.Watcher.LoadTargetsAsync()).Interval);
        Assert.Equal(TimeSpan.FromSeconds(60), DepositWatcher.PushedInterval);
        host.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(2, Reads(account));

        // A connection that dropped triggers nothing: the timer takes over again.
        client.IsConnected = false;
        Assert.Equal(TimeSpan.FromSeconds(15), Assert.Single(await host.Watcher.LoadTargetsAsync()).Interval);
        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(1, await host.WatchAsync());

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task With_a_push_connection_a_slower_setting_of_the_store_does_not_slow_the_safety_net_down()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Push.Enabled = true;
        await host.AddAccountAsync(Store);
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 600);
        await host.ReserveAsync(Store, "inv-1");
        await host.PushHub.SyncAsync();

        Assert.Equal(TimeSpan.FromSeconds(60), Assert.Single(await host.Watcher.LoadTargetsAsync()).Interval);

        await host.PushHub.StopAllAsync();
    }

    [Fact]
    public async Task An_account_that_can_only_get_late_payments_is_read_every_three_minutes()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var reservation = await host.ReserveAsync(Store, "inv-1");
        await host.Reservations.ReleaseAsync(reservation.Id);
        Assert.Equal(TimeSpan.FromMinutes(3), DepositWatcher.LateInterval);

        host.Advance(TimeSpan.FromMinutes(3) - Second);
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        host.Advance(TimeSpan.FromMinutes(3) - Second);
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(3, Reads(account));
    }

    [Fact]
    public async Task One_waiting_invoice_keeps_the_account_on_the_short_interval()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var first = await host.ReserveAsync(Store, "inv-1");
        await host.Reservations.ReleaseAsync(first.Id);
        await host.ReserveAsync(Store, "inv-2");

        var target = Assert.Single(await host.Watcher.LoadTargetsAsync());

        Assert.True(target.Waiting);
        Assert.Equal(TimeSpan.FromSeconds(15), target.Interval);
    }

    [Fact]
    public async Task After_a_restart_every_watched_account_is_read_at_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        Assert.Equal(0, await host.WatchAsync());

        var restarted = host.Fork();

        Assert.Equal(1, await restarted.WatchAsync());
        Assert.Equal(0, await restarted.WatchAsync());
        Assert.Equal(2, Reads(account));
    }

    [Fact]
    public async Task A_clock_that_was_set_back_does_not_stop_the_reading()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");

        host.Time.Now -= TimeSpan.FromMinutes(5);

        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(2, Reads(account));
    }

    // ---- What is asked ----------------------------------------------------------------------------

    [Fact]
    public async Task The_read_asks_for_the_reserved_assets_from_before_the_reservation_until_now()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e
            .Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX").Offer("ETH", "ethereum", "ETH"));
        var reservation = await host.ReserveAsync(Store, "inv-1");

        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();

        var query = account.Exchange.DepositQueries[^1];
        Assert.Equal(reservation.From - WindowMargin, query.From);
        Assert.Equal(TimeSpan.FromMinutes(3), WindowMargin);
        Assert.Equal(host.Now, query.To);
        Assert.Equal(TimeSpan.Zero, query.From.Offset);
        Assert.Equal(TimeSpan.Zero, query.To.Offset);
        // Only the asset an invoice waits for, not everything the account offers.
        Assert.Equal(["USDT"], query.Assets!.ToArray());
    }

    [Fact]
    public async Task Every_asset_with_a_reservation_on_the_account_is_asked_for_in_one_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e
            .Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX").Offer("ETH", "ethereum", "ETH"));
        host.OpenInvoice(Store, "inv-1", "USDT", "USDC");
        var usdt = await host.ReserveAsync(Store, "inv-1", "USDT");
        host.Advance(TimeSpan.FromMinutes(2));
        await host.ReserveAsync(Store, "inv-1", "USDC");
        var before = Reads(account);

        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal(before + 1, Reads(account));
        var query = account.Exchange.DepositQueries[^1];
        Assert.Equal(["USDC", "USDT"], query.Assets!.ToArray());
        // The window starts before the oldest of the reservations.
        Assert.Equal(usdt.From - WindowMargin, query.From);
    }

    [Fact]
    public async Task The_window_reaches_back_to_the_oldest_reservation_that_can_still_be_paid()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var old = await host.ReserveAsync(Store, "inv-1");
        await host.Reservations.ReleaseAsync(old.Id);
        host.Advance(TimeSpan.FromHours(2));
        var current = await host.ReserveAsync(Store, "inv-2");

        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        // The first invoice can still be paid late, so its start still counts.
        Assert.Equal(old.From - WindowMargin, account.Exchange.DepositQueries[^1].From);

        // Once its late window is over only the second reservation matters.
        host.Time.Now = old.LateUntil;
        var second = await host.Invoices.GetAsync("inv-2");
        host.Invoices.Set(second! with { ExpiresAt = host.Now.AddHours(1) });
        await host.WatchAsync();
        Assert.Equal(current.From - WindowMargin, account.Exchange.DepositQueries[^1].From);
    }

    // ---- One read at a time -----------------------------------------------------------------------

    [Fact]
    public async Task A_read_that_is_still_running_is_not_started_again()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        account.Exchange.BeforeRead = async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };

        host.Advance(TimeSpan.FromSeconds(15));
        var running = await host.Watcher.StartDueReadsAsync(CancellationToken.None);
        _ = Assert.Single(running);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Much later the first read still hangs: neither the timer nor a push starts a second one.
        host.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(await host.Watcher.StartDueReadsAsync(CancellationToken.None));
        host.Watcher.RequestRead(account.AccountKey, TimeSpan.Zero);
        Assert.Empty(await host.Watcher.StartDueReadsAsync(CancellationToken.None));
        Assert.Equal(1, Reads(account));

        release.SetResult();
        await Task.WhenAll(running);
        account.Exchange.BeforeRead = null;
        // The push that came during the read is not lost: it is the reason for the next read.
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(3, Reads(account));
    }

    [Fact]
    public async Task Two_reads_of_one_exchange_account_never_overlap()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var inFlight = 0;
        var most = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        account.Exchange.BeforeRead = async (_, _) =>
        {
            var now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref most, now);
            entered.TrySetResult();
            await release.Task;
            Interlocked.Decrement(ref inFlight);
        };
        var read = new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"]);

        var first = host.Reader.ReadAsync(read);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // A baseline read for a reservation and the watcher's read can meet like this.
        var second = host.Reader.ReadAsync(read);
        await host.AllDepositsAsync();
        Assert.False(second.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref inFlight));
        Assert.Equal(0, Reads(account));

        release.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(2, Reads(account));
        Assert.Equal(1, most);
    }

    [Fact]
    public async Task Different_accounts_are_read_at_the_same_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        var a = await host.AddAccountAsync(Store);
        var b = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.ReserveAsync(Store, "inv-2");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Exchange.BeforeRead = async (_, _) => { enteredA.TrySetResult(); await release.Task; };
        b.Exchange.BeforeRead = async (_, _) => { enteredB.TrySetResult(); await release.Task; };

        host.Advance(TimeSpan.FromSeconds(15));
        var running = await host.Watcher.StartDueReadsAsync(CancellationToken.None);

        Assert.Equal(2, running.Count);
        // Both are inside the exchange call while neither has answered: one slow exchange holds nobody up.
        await Task.WhenAll(enteredA.Task, enteredB.Task).WaitAsync(TimeSpan.FromSeconds(30));
        release.SetResult();
        await Task.WhenAll(running);
    }

    // ---- How many at once -------------------------------------------------------------------------

    /// <summary>More accounts than the watcher reads at once, each with an invoice waiting on it.</summary>
    private static async Task<TestAccount[]> ManyWaitingAccountsAsync(TestHost host, int count)
    {
        var accounts = new TestAccount[count];
        for (var i = 0; i < count; i++)
            accounts[i] = await host.AddAccountAsync(Store);
        for (var i = 0; i < count; i++)
            await host.ReserveAsync(Store, "inv-" + i);
        Assert.Equal(count, (await host.AllReservationsAsync()).Select(r => r.AccountKey).Distinct().Count());
        return accounts;
    }

    private static async Task UntilAsync(Func<bool> reached)
    {
        for (var waited = 0; !reached() && waited < 30_000; waited += 20)
            await Task.Delay(20);
        Assert.True(reached());
    }

    private static void NoteMost(ref int most, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref most)) < value && Interlocked.CompareExchange(ref most, value, seen) != seen)
        {
        }
    }

    [Fact]
    public async Task No_more_accounts_are_read_at_the_same_moment_than_the_server_s_connections_bear()
    {
        await using var host = await TestHost.CreateAsync(database);
        var accounts = await ManyWaitingAccountsAsync(host, DepositWatcher.MaxReadsAtOnce + 5);
        var before = accounts.ToDictionary(account => account.Id, Reads);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int inside = 0, most = 0, done = 0;
        foreach (var account in accounts)
        {
            account.Exchange.BeforeRead = async (_, _) =>
            {
                NoteMost(ref most, Interlocked.Increment(ref inside));
                await release.Task;
                Interlocked.Decrement(ref inside);
                Interlocked.Increment(ref done);
            };
        }

        // After a restart every one of them is due in the same look.
        host.Advance(TimeSpan.FromSeconds(15));
        var running = await host.Watcher.StartDueReadsAsync(CancellationToken.None);

        Assert.Equal(accounts.Length, running.Count);
        await UntilAsync(() => Volatile.Read(ref inside) == DepositWatcher.MaxReadsAtOnce);
        // The others wait for their turn while the exchanges take their time, and no look starts them twice.
        await Task.Delay(300);
        Assert.Equal(DepositWatcher.MaxReadsAtOnce, Volatile.Read(ref inside));
        Assert.Empty(await host.Watcher.StartDueReadsAsync(CancellationToken.None));

        release.SetResult();
        await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(accounts.Length, Volatile.Read(ref done));
        Assert.Equal(DepositWatcher.MaxReadsAtOnce, Volatile.Read(ref most));
        Assert.All(accounts, account => Assert.Equal(before[account.Id] + 1, Reads(account)));
    }

    [Fact]
    public async Task Exchanges_that_do_not_answer_hold_up_only_as_many_reads_as_they_are()
    {
        await using var host = await TestHost.CreateAsync(database);
        var accounts = await ManyWaitingAccountsAsync(host, DepositWatcher.MaxReadsAtOnce + 5);
        var before = accounts.ToDictionary(account => account.Id, Reads);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var silent = accounts.Take(3).ToArray();
        foreach (var account in silent)
            account.Exchange.BeforeRead = async (_, _) => await release.Task;

        host.Advance(TimeSpan.FromSeconds(15));
        var running = await host.Watcher.StartDueReadsAsync(CancellationToken.None);

        // Every other account is read, those that had to wait for a turn as well.
        await UntilAsync(() => running.Count(read => read.IsCompleted) == accounts.Length - silent.Length);
        Assert.All(accounts.Except(silent), account => Assert.Equal(before[account.Id] + 1, Reads(account)));
        Assert.All(silent, account => Assert.Equal(before[account.Id], Reads(account)));

        release.SetResult();
        await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.All(silent, account => Assert.Equal(before[account.Id] + 1, Reads(account)));
    }

    [Fact]
    public async Task A_read_that_waits_for_its_turn_gives_up_when_the_server_stops()
    {
        await using var host = await TestHost.CreateAsync(database);
        var accounts = await ManyWaitingAccountsAsync(host, DepositWatcher.MaxReadsAtOnce + 2);
        var before = accounts.ToDictionary(account => account.Id, Reads);
        var asked = 0;
        foreach (var account in accounts)
        {
            account.Exchange.BeforeRead = (_, token) =>
            {
                Interlocked.Increment(ref asked);
                return Task.Delay(Timeout.Infinite, token);
            };
        }
        using var stopping = new CancellationTokenSource();

        host.Advance(TimeSpan.FromSeconds(15));
        var running = await host.Watcher.StartDueReadsAsync(stopping.Token);
        await UntilAsync(() => Volatile.Read(ref asked) == DepositWatcher.MaxReadsAtOnce);
        stopping.Cancel();

        await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(60));
        // Those that never got their turn asked nothing, and no account counts as failed.
        Assert.Equal(DepositWatcher.MaxReadsAtOnce, Volatile.Read(ref asked));
        Assert.All(accounts, account => Assert.Null(host.Watcher.NotBefore(account.AccountKey)));

        // Started again, every account is read: no turn was lost.
        foreach (var account in accounts)
            account.Exchange.BeforeRead = null;
        Assert.Equal(accounts.Length, await host.WatchAsync().WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.All(accounts, account => Assert.Equal(before[account.Id] + 1, Reads(account)));
    }

    // ---- Failures ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_rate_limit_makes_the_watcher_leave_the_account_alone_for_longer_each_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        account.Exchange.DepositsError = RateLimited();

        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(host.Now.AddSeconds(60), host.Watcher.NotBefore(account.AccountKey));

        // The interval has long passed, a push arrives: still nothing is sent to the exchange.
        host.Advance(TimeSpan.FromSeconds(59));
        host.Watcher.RequestRead(account.AccountKey, TimeSpan.Zero);
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(2, Reads(account));

        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(host.Now.AddSeconds(120), host.Watcher.NotBefore(account.AccountKey));
        host.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(host.Now.AddSeconds(240), host.Watcher.NotBefore(account.AccountKey));
        Assert.Equal(4, Reads(account));

        // A rate limit says nothing against the key: the account stays usable.
        var row = await host.AccountRowAsync(account.Id);
        Assert.Null(row.AuthFailedAt);
        Assert.Contains("Too many requests", row.LastError);
        Assert.Single(await host.Watcher.LoadTargetsAsync());
    }

    [Fact]
    public async Task A_read_that_works_again_ends_the_back_off()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        account.Exchange.FailNextRead(RateLimited());
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();

        host.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(1, await host.WatchAsync());

        Assert.Null(host.Watcher.NotBefore(account.AccountKey));
        Assert.Null((await host.AccountRowAsync(account.Id)).LastError);
        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(1, await host.WatchAsync());
        // And the next failure starts small again.
        account.Exchange.FailNextRead(RateLimited());
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        Assert.Equal(host.Now.AddSeconds(60), host.Watcher.NotBefore(account.AccountKey));
    }

    [Fact]
    public async Task Any_other_failure_is_retried_sooner_than_a_rate_limit()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        account.Exchange.FailNextRead(new HttpRequestException("connection refused"));

        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal(host.Now.AddSeconds(30), host.Watcher.NotBefore(account.AccountKey));
        Assert.Equal("The exchange could not be reached.", (await host.AccountRowAsync(account.Id)).LastError);
        host.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
    }

    [Theory]
    // interval, failures in a row, rate limited, seconds to wait
    [InlineData(15, 1, true, 60)]
    [InlineData(15, 2, true, 120)]
    [InlineData(15, 3, true, 240)]
    [InlineData(15, 5, true, 900)]
    [InlineData(15, 50, true, 900)]
    [InlineData(60, 1, true, 120)]
    [InlineData(180, 1, true, 360)]
    [InlineData(600, 1, true, 900)]
    [InlineData(15, 1, false, 30)]
    [InlineData(15, 2, false, 60)]
    [InlineData(60, 1, false, 60)]
    [InlineData(60, 4, false, 480)]
    [InlineData(60, 5, false, 900)]
    [InlineData(15, 0, false, 30)]
    public void The_wait_after_a_failure_doubles_up_to_a_quarter_of_an_hour(int interval, int failures, bool rateLimited, int expected)
    {
        Assert.Equal(TimeSpan.FromSeconds(expected), DepositWatcher.Backoff(TimeSpan.FromSeconds(interval), failures, rateLimited));
        Assert.Equal(TimeSpan.FromMinutes(15), DepositWatcher.MaxBackoff);
    }

    [Fact]
    public async Task One_failing_account_does_not_keep_the_others_from_being_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var failing = await host.AddAccountAsync(Store);
        var working = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.ReserveAsync(Store, "inv-2");
        failing.Exchange.DepositsError = new InvalidOperationException("boom");
        working.Exchange.Put(host.Deposit("d-1", 10m, timestamp: host.Now.AddSeconds(5)));

        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(2, await host.WatchAsync());

        Assert.Equal("inv-2", (await host.DepositAsync("d-1")).InvoiceId);
        Assert.Equal("Unexpected error (InvalidOperationException).", (await host.AccountRowAsync(failing.Id)).LastError);
        Assert.Null(host.Watcher.NotBefore(working.AccountKey));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_rejected_key_marks_the_account_and_stops_the_reading(HttpStatusCode status)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        account.Exchange.DepositsError = Rejected(status);

        host.Advance(TimeSpan.FromSeconds(15));
        var failedAt = host.Now;
        Assert.Equal(1, await host.WatchAsync());

        var row = await host.AccountRowAsync(account.Id);
        Assert.Equal(failedAt, row.AuthFailedAt);
        Assert.Equal(failedAt, row.LastErrorAt);
        Assert.Contains("Invalid API-key", row.LastError);
        Assert.Equal(failedAt, (await host.Accounts.GetAsync(Store, account.Id))!.AuthFailedAt);

        // Not after the back-off, not after a day, not for a push: the key has to be saved again first.
        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        foreach (var wait in new[] { TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(15), TimeSpan.FromHours(20) })
        {
            host.Advance(wait);
            host.Watcher.RequestRead(account.AccountKey, TimeSpan.Zero);
            Assert.Equal(0, await host.WatchAsync());
        }
        Assert.Equal(2, Reads(account));
    }

    [Fact]
    public async Task Saving_the_account_again_resumes_the_reading_at_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        account.Exchange.FailNextRead(Rejected());
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        Assert.NotNull(host.Watcher.NotBefore(account.AccountKey));

        // One second later the merchant saves the account: no new key needed for "try again".
        host.Advance(Second);
        var saved = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { Label = "Fixed" });

        Assert.True(saved.Ok);
        Assert.Null(saved.Account!.AuthFailedAt);
        Assert.Null(saved.Account.LastError);
        Assert.Null(host.Watcher.NotBefore(account.AccountKey));
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(3, Reads(account));
        Assert.Equal(host.Now, (await host.AccountRowAsync(account.Id)).LastReadAt);
    }

    [Fact]
    public async Task When_one_of_two_keys_of_an_exchange_account_is_rejected_the_other_key_is_used()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync("store-a", uid: "555");
        // The row connected first is the one tried first.
        host.Advance(Second);
        var second = await host.AddAccountAsync("store-b", uid: "555");
        var baselineAt = host.Now;
        await host.ReserveAsync("store-b", "inv-1");
        first.Exchange.DepositsError = Rejected();
        second.Exchange.Put(host.Deposit("d-1", 10m, timestamp: host.Now.AddSeconds(5)));

        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(1, await host.WatchAsync());
        Assert.NotNull((await host.AccountRowAsync(first.Id)).AuthFailedAt);
        Assert.Null((await host.AccountRowAsync(second.Id)).AuthFailedAt);
        Assert.Single(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(0, Reads(second));

        host.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, await host.WatchAsync());

        Assert.Equal(1, Reads(second));
        Assert.Equal("inv-1", (await host.DepositAsync("d-1")).InvoiceId);
        Assert.Equal(host.Now, (await host.AccountRowAsync(second.Id)).LastReadAt);
        // The row with the rejected key keeps the time of the last read that worked through it.
        Assert.Equal(baselineAt, (await host.AccountRowAsync(first.Id)).LastReadAt);
    }

    // ---- Hints ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_hint_makes_the_next_pass_read_the_account_whatever_the_timer_says()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        Assert.Equal(0, await host.WatchAsync());

        host.Watcher.RequestRead(account.AccountKey, TimeSpan.Zero);

        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(2, Reads(account));
    }

    [Fact]
    public async Task A_delayed_hint_waits_for_its_time()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");

        host.Watcher.RequestRead(account.AccountKey, TimeSpan.FromSeconds(5));

        host.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(Second);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(0, await host.WatchAsync());
    }

    [Fact]
    public async Task A_burst_of_hints_is_one_reason_to_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");

        for (var i = 0; i < 50; i++)
            host.Watcher.RequestRead(account.AccountKey, TimeSpan.Zero);

        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(2, Reads(account));
    }

    [Fact]
    public async Task A_hint_for_an_account_nothing_waits_on_is_dropped()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);

        host.Watcher.RequestRead(account.AccountKey, TimeSpan.Zero);
        host.Watcher.RequestRead("binance:nobody", TimeSpan.Zero);
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(0, Reads(account));

        // The hint is gone for good: a reservation made later is read on its own schedule.
        await host.ReserveAsync(Store, "inv-1");
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(1, Reads(account));
    }

    // ---- The reader -------------------------------------------------------------------------------

    [Fact]
    public async Task A_read_notes_when_it_happened_and_clears_an_old_error()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron", "TRX").Offer("USDC", "tron", "TRX"));
        await host.AccountMarks.MarkErrorAsync(account.Id, "old trouble", false);
        Assert.Null(host.Reader.LastRead(account.AccountKey, "USDT"));

        host.Advance(TimeSpan.FromSeconds(3));
        var result = await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["usdt", "USDT", "Usdt"]));

        Assert.Equal(host.Now, result.SeenAt);
        Assert.Equal(["USDT"], Assert.Single(account.Exchange.DepositQueries).Assets!.ToArray());
        Assert.Equal(host.Now, host.Reader.LastRead(account.AccountKey, "usdt"));
        // Another asset of the same account was not asked for and does not count as read.
        Assert.Null(host.Reader.LastRead(account.AccountKey, "USDC"));
        var row = await host.AccountRowAsync(account.Id);
        Assert.Equal(host.Now, row.LastReadAt);
        Assert.Null(row.LastError);
        Assert.Null(row.LastErrorAt);
    }

    [Fact]
    public async Task A_failed_read_does_not_count_as_a_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        account.Exchange.FailNextRead(RateLimited());

        var error = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, ["USDT"])));

        Assert.True(error.IsRateLimited);
        Assert.Null(host.Reader.LastRead(account.AccountKey, "USDT"));
        var row = await host.AccountRowAsync(account.Id);
        Assert.Null(row.LastReadAt);
        Assert.Equal(host.Now, row.LastErrorAt);
    }

    [Fact]
    public async Task A_read_without_assets_asks_the_exchange_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);

        var result = await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddMinutes(-5), host.Now, []));

        Assert.Equal(ProcessSummary.Empty, result.Summary);
        Assert.Equal(0, Reads(account));
        Assert.Null((await host.AccountRowAsync(account.Id)).LastReadAt);
    }

    [Fact]
    public async Task Reading_an_unknown_exchange_account_fails_without_a_request()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);

        var clients = host.Exchanges.Created.Count;

        await Assert.ThrowsAsync<AccountUnavailableException>(() =>
            host.Reader.ReadAsync(new HistoryRead("binance:unknown", host.Now.AddMinutes(-5), host.Now, ["USDT"])));

        Assert.Equal(clients, host.Exchanges.Created.Count);
    }

    [Fact]
    public async Task A_stored_key_that_can_no_longer_be_read_stops_the_account_like_a_rejected_key()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await using (var db = database.CreateContext())
            await db.Accounts.Where(a => a.Id == account.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Credentials, "not-what-was-stored"));

        host.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(1, await host.WatchAsync());

        var row = await host.AccountRowAsync(account.Id);
        Assert.NotNull(row.AuthFailedAt);
        Assert.Equal("The stored API key can't be read on this server. Enter the key again.", row.LastError);
        Assert.Empty(await host.Watcher.LoadTargetsAsync());
        Assert.Equal(1, Reads(account));
        // The exchange was never asked, so the log must not say that it turned the key down.
        Assert.Contains(host.Logs.Of<DepositReader>(), l => l.Message.Contains("the stored API key can't be used"));
        Assert.DoesNotContain(host.Logs.Of<DepositReader>(), l => l.Message.Contains("rejected the API key"));
    }

    [Fact]
    public async Task A_deposit_counts_as_seen_when_the_read_began_not_when_it_ended()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var began = host.Now;
        account.Exchange.Put(host.Deposit("d-1", 5m));
        // The exchange takes a while to answer.
        account.Exchange.BeforeRead = (_, _) =>
        {
            host.Advance(TimeSpan.FromSeconds(40));
            return Task.CompletedTask;
        };

        var result = await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, began.AddMinutes(-5), began, ["USDT"]));

        Assert.Equal(began, result.SeenAt);
        Assert.Equal(began, (await host.DepositAsync("d-1")).FirstSeen);
        Assert.Equal(began, host.Reader.LastRead(account.AccountKey, "USDT"));
    }

    [Fact]
    public async Task A_failed_read_is_logged_without_any_part_of_the_key()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        // An exchange that echoes the key back in its error text.
        account.Exchange.DepositsError = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015",
            $"API-key {account.ApiKey} is not allowed here.");

        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();

        Assert.DoesNotContain(account.ApiKey, host.Logs.Everything);
        Assert.DoesNotContain(account.ApiKey, (await host.AccountRowAsync(account.Id)).LastError);
        Assert.Contains(host.Logs.Of<DepositWatcher>(), l => l.Message.Contains("reading deposits failed"));
        Assert.Contains(host.Logs.Of<DepositReader>(), l => l.Message.Contains("rejected the API key"));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        do
        {
            seen = Volatile.Read(ref target);
        } while (value > seen && Interlocked.CompareExchange(ref target, value, seen) != seen);
    }
}
