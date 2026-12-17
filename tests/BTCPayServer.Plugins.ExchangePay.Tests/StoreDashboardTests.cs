using System.Security.Claims;
using BTCPayServer.Client;
using BTCPayServer.Controllers;
using BTCPayServer.Models.StoreViewModels;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The plugin's part of a store's dashboard in BTCPay Server: the box with its numbers, the line in the
/// list of what is left to set up, and what both do when there is nothing to show or the numbers cannot
/// be read.
/// </summary>
public sealed class StoreDashboardTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-dashboard";
    private const string Other = "store-dashboard-other";
    /// <summary>A store that never had anything to do with the plugin.</summary>
    private const string Untouched = "store-dashboard-untouched";
    private const string S = ExchangePayConstants.DatabaseSchema;
    private const string Address = "TQn9Y2khEsLJW1ChVWFMSMeRDow5KcbLSE";
    private const string Box = "/Views/Shared/ExchangePay/DashboardBox.cshtml";
    private const string Line = "/Views/Shared/ExchangePay/DashboardSetupLine.cshtml";
    private const string Pages = "/plugins/" + Store + "/exchangepay";

    private sealed record World(TestHost Host, TestAccount Main, TestAccount Foreign, DateTimeOffset Now)
    {
        public StoreDashboard Dashboard => Host.Get<StoreDashboard>();

        /// <summary>The dashboard's reader with one piece of a test's own.</summary>
        public StoreDashboard DashboardWith(IDbContextFactory<ExchangePayDbContext>? db = null, DepositQueries? deposits = null, RemovalState? removal = null) =>
            new(db ?? Host.Get<IDbContextFactory<ExchangePayDbContext>>(), deposits ?? Host.DepositQueries, removal ?? Host.Get<RemovalState>(),
                Host.Logs.For<StoreDashboard>());
    }

    /// <summary>
    /// A store with three exchange accounts (one whose key the exchange refuses, one switched off whose
    /// key it refused too), and another store with one. The clock is the database's, because a payout
    /// withdrawal's wait is told by it.
    /// </summary>
    private async Task<World> WorldAsync()
    {
        var host = await TestHost.CreateAsync(database);
        foreach (var store in new[] { Store, Other, Untouched })
            host.Stores.Put(new BTCPayServer.Data.StoreData { Id = store });
        var main = await host.AddAccountAsync(Store, "okx", label: "Main account");
        var refused = await host.AddAccountAsync(Store, label: "Key refused");
        var off = await host.AddAccountAsync(Store, "okx", label: "Switched off", enabled: false);
        var foreign = await host.AddAccountAsync(Other, "okx", label: "Somebody else's");
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"AuthFailedAt\" = now() WHERE \"Id\" IN ('{refused.Id}', '{off.Id}')");
        host.Time.Now = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));
        return new World(host, main, foreign, host.Now);
    }

    // ---- The rows ---------------------------------------------------------------------------------------------

    private static DepositData Deposit(TestAccount account, string id, DateTimeOffset seen, Action<DepositData>? change = null)
    {
        var row = new DepositData
        {
            Id = "row-" + id, AccountId = account.Id, AccountKey = account.AccountKey, DepositId = id, Asset = "USDT", NetworkId = "tron", Chain = "TRX",
            Amount = 5m, State = DepositState.Settled, RawStatus = "ok", TxId = "tx-" + id, Timestamp = seen.AddMinutes(-2), FirstSeen = seen,
            LastSeen = seen, Attribution = AttributionKind.Unmatched, Reason = "Nobody waited."
        };
        change?.Invoke(row);
        return row;
    }

    /// <summary>Makes a deposit one that was credited to an invoice of the store.</summary>
    private static void Paid(DepositData row)
    {
        row.StoreId = Store;
        row.InvoiceId = "inv-" + row.DepositId;
        row.PaymentMethodId = row.Asset + "-EXCHANGEPAY";
        row.Attribution = AttributionKind.Matched;
        row.Reason = null;
        row.PaymentId = row.AccountKey + ":" + row.DepositId;
        row.PaymentStatus = "Settled";
    }

    private static SettlementRunData Run(TestAccount account, string id, SettlementRunKind kind, SettlementRunState state, DateTimeOffset at,
        string store = Store) => new()
    {
        Id = id, StoreId = store, AccountId = account.Id, AccountKey = account.AccountKey, HoldKey = account.AccountKey, Kind = kind, Asset = "USDT",
        TargetAsset = kind == SettlementRunKind.Convert ? "USDC" : null, PoolId = "pool-" + id, Amount = 9m, ReservedAmount = 9m, State = state,
        CreatedAt = at.AddMinutes(-3), UpdatedAt = at,
        FinishedAt = state is SettlementRunState.Done or SettlementRunState.Failed or SettlementRunState.Cancelled ? at : null
    };

    /// <summary>A payout withdrawal that was paid and ended; a test changes it into what it needs.</summary>
    private static PayoutWithdrawalData Withdrawal(TestAccount account, string id, DateTimeOffset at, Action<PayoutWithdrawalData>? change = null,
        string store = Store)
    {
        var row = new PayoutWithdrawalData
        {
            Id = id, PayoutId = "payout-" + id, StoreId = store, AccountId = account.Id, AccountKey = account.AccountKey, HoldKey = account.AccountKey,
            Asset = "USDT", NetworkId = "tron", Chain = "TRX", Address = Address, PayoutAmount = 4m, RequestAmount = 4m, ConfirmedFee = 1m,
            FeeMode = PayoutFeeMode.OnTop, ClientId = "client-" + id, State = PayoutWithdrawalState.Completed, SyncedState = PayoutWithdrawals.CompletedMark,
            ExternalId = "ext-" + id, TxId = "0x" + id, Fee = 1m, RequestedAt = at.AddSeconds(-40), AnsweredAt = at.AddSeconds(-30), StartedBy = "user-dashboard",
            CreatedAt = at.AddMinutes(-1), UpdatedAt = at, FinishedAt = at
        };
        change?.Invoke(row);
        return row;
    }

    /// <summary>Makes a withdrawal one whose request the exchange never answered, sent this long ago.</summary>
    private static Action<PayoutWithdrawalData> NoAnswer(DateTimeOffset now, TimeSpan ago) => row =>
    {
        row.State = PayoutWithdrawalState.Unknown;
        row.SyncedState = PayoutWithdrawals.InProgressMark;
        (row.ExternalId, row.TxId, row.Fee, row.AnsweredAt, row.FinishedAt) = (null, null, null, null, null);
        row.RequestedAt = now - ago;
        row.CreatedAt = now - ago - TimeSpan.FromMinutes(1);
        row.LookupUntil = now.AddDays(1);
    };

    /// <summary>
    /// Everything the box counts in the store, beside what it must leave out: two deposits wait, three
    /// runs wait, four payout withdrawals wait.
    /// </summary>
    private async Task FillAsync(World world)
    {
        var (main, foreign, now) = (world.Main, world.Foreign, world.Now);
        var old = now.AddDays(-3);
        await using var db = database.CreateContext();
        db.Deposits.AddRange(
            // Nobody owns them and nobody set them aside.
            Deposit(main, "waits-1", old),
            Deposit(main, "waits-2", now.AddMinutes(-1)),
            // Set aside by a person, credited to an invoice, and on another store's account.
            Deposit(main, "aside", old, row => row.SetAsideAt = old.AddHours(1)),
            Deposit(main, "paid", old, Paid),
            Deposit(foreign, "others", old));
        db.SettlementRuns.AddRange(
            // Stopped for a person, as a sale and as a transfer; and a transfer that waits to be approved.
            Run(main, "stopped-sale", SettlementRunKind.Convert, SettlementRunState.NeedsPerson, old),
            Run(main, "stopped-transfer", SettlementRunKind.Forward, SettlementRunState.NeedsPerson, now),
            Run(main, "to-approve", SettlementRunKind.Forward, SettlementRunState.AwaitingApproval, old),
            // Only a transfer is approved. The Settlement page offers no approval for a sale in that state, so it is not counted.
            Run(main, "sale-in-that-state", SettlementRunKind.Convert, SettlementRunState.AwaitingApproval, old),
            // At work, about to start, ended one way or another; and another store's that stopped.
            Run(main, "at-work", SettlementRunKind.Convert, SettlementRunState.Running, old),
            Run(main, "ready", SettlementRunKind.Forward, SettlementRunState.Ready, old),
            Run(main, "done", SettlementRunKind.Convert, SettlementRunState.Done, old),
            Run(main, "failed", SettlementRunKind.Forward, SettlementRunState.Failed, old),
            Run(main, "cancelled", SettlementRunKind.Forward, SettlementRunState.Cancelled, old),
            Run(foreign, "others-stopped", SettlementRunKind.Convert, SettlementRunState.NeedsPerson, old, Other));
        db.PayoutWithdrawals.AddRange(
            // The exchange never answered, long enough ago for a person to decide: twice.
            Withdrawal(main, "ask-1", now, NoAnswer(now, TimeSpan.FromMinutes(10))),
            Withdrawal(main, "ask-2", now, NoAnswer(now, TimeSpan.FromDays(2))),
            // Ended with a difference nobody noted.
            Withdrawal(main, "second-of-a-payout", old, row => row.State = PayoutWithdrawalState.Duplicate),
            // Both at once: it is one withdrawal, and it is counted once.
            Withdrawal(main, "ask-cancelled", now, row =>
            {
                NoAnswer(now, TimeSpan.FromMinutes(30))(row);
                row.SyncedState = PayoutWithdrawals.CancelledMark;
            }),
            // Not answered yet, and too young for a decision; queued; paid; a difference somebody noted.
            Withdrawal(main, "young", now, NoAnswer(now, TimeSpan.FromMinutes(2))),
            Withdrawal(main, "queued", now, row =>
            {
                row.State = PayoutWithdrawalState.Queued;
                row.SyncedState = PayoutWithdrawals.InProgressMark;
                (row.ExternalId, row.TxId, row.Fee, row.RequestedAt, row.AnsweredAt, row.FinishedAt) = (null, null, null, null, null, null);
            }),
            Withdrawal(main, "paid", old),
            Withdrawal(main, "noted", old, row => (row.State, row.NotedAt) = (PayoutWithdrawalState.Duplicate, old.AddHours(2))),
            // Another store's that waits for a decision.
            Withdrawal(foreign, "others-ask", now, NoAnswer(now, TimeSpan.FromMinutes(10)), Other));
        await db.SaveChangesAsync();
    }

    // ---- The numbers ------------------------------------------------------------------------------------------

    private static (int Accounts, int KeysRefused, int Deposits, int Runs, int Payouts) Numbers(DashboardBoxViewModel? box)
    {
        Assert.NotNull(box);
        return (box.Accounts, box.KeysRefused, box.DepositsWaiting, box.RunsWaiting, box.PayoutsWaiting);
    }

    [Fact]
    public async Task The_dashboard_counts_the_store_s_accounts_and_what_waits_for_a_person_in_the_store()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);

        var box = await world.Dashboard.ReadAsync(Store);

        Assert.Equal((3, 1, 2, 3, 4), Numbers(box));
        Assert.Equal(Store, box!.StoreId);
        Assert.Equal(10, box.Waiting);
        Assert.True(box.Shown);
        // Each number is the number of the list it leads to.
        Assert.Equal(box.DepositsWaiting, await host.DepositQueries.CountAsync(Store, new DepositFilter { Owned = false, SetAside = false }));
        var list = await host.Get<PayoutPages>().ReadListAsync(Store);
        Assert.Equal(box.PayoutsWaiting, list.NeedsYou.Count + list.NeedsYouMore);
        Assert.Equal(["ask-1", "ask-2", "ask-cancelled", "second-of-a-payout"], list.NeedsYou.Select(w => w.Id).Order(StringComparer.Ordinal));
        var accounts = await host.Accounts.ListAsync(Store);
        Assert.Equal(box.KeysRefused, accounts.Count(a => AccountStates.Of(a) == AccountStates.KeyRefused));
        // The other store is told its own, and none of this store's.
        Assert.Equal((1, 0, 1, 1, 1), Numbers(await world.Dashboard.ReadAsync(Other)));
        // A read is one turn that is given back: the removal waits for none that ended.
        Assert.Equal(0, host.Get<RemovalState>().AtWork);
        Assert.Empty(host.Logs.Of<StoreDashboard>());
    }

    [Fact]
    public async Task A_store_without_an_exchange_account_is_still_told_what_waits_from_the_time_it_had_one()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);
        // The store's accounts are taken away. Their runs and payout withdrawals keep the store.
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"Accounts\" WHERE \"StoreId\" = '{Store}'");

        var box = await world.Dashboard.ReadAsync(Store);

        // A deposit nobody owns is a store's through its account alone, so none is the store's any more.
        Assert.Equal((0, 0, 0, 3, 4), Numbers(box));
        Assert.True(box!.Shown);
        // Without an account the deposits are not even asked about: a reader of them that fails is not noticed.
        var failing = world.DashboardWith(deposits: new DepositQueries(new NoDatabase(), host.Time));
        Assert.Equal((0, 0, 0, 3, 4), Numbers(await failing.ReadAsync(Store)));
        Assert.Empty(host.Logs.Of<StoreDashboard>());
    }

    [Fact]
    public async Task A_store_the_plugin_never_saw_has_nothing_to_show_and_is_not_an_error()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);

        var box = await world.Dashboard.ReadAsync(Untouched);

        Assert.Equal((0, 0, 0, 0, 0), Numbers(box));
        Assert.False(box!.Shown);
        Assert.Equal(0, box.Waiting);
        // No store at all is nobody's dashboard: nothing is read, and no turn is taken.
        var unread = world.DashboardWith(db: new NoDatabase());
        Assert.Null(await unread.ReadAsync(null));
        Assert.Null(await unread.ReadAsync(""));
        Assert.Null(await unread.ReadAsync("   "));
        Assert.Empty(host.Logs.Of<StoreDashboard>());
    }

    [Theory]
    [InlineData(0, 0, 0, 0, 0, false)]
    [InlineData(1, 0, 0, 0, 0, true)]
    [InlineData(0, 0, 1, 0, 0, true)]
    [InlineData(0, 0, 0, 1, 0, true)]
    [InlineData(0, 0, 0, 0, 1, true)]
    [InlineData(2, 1, 3, 4, 5, true)]
    public void The_box_is_shown_to_a_store_that_has_an_account_or_something_waiting(int accounts, int refused, int deposits, int runs, int payouts,
        bool shown)
    {
        var box = new DashboardBoxViewModel
        {
            StoreId = Store, Accounts = accounts, KeysRefused = refused, DepositsWaiting = deposits, RunsWaiting = runs, PayoutsWaiting = payouts
        };

        Assert.Equal(shown, box.Shown);
        Assert.Equal(refused + deposits + runs + payouts, box.Waiting);
    }

    // ---- The numbers that cannot be read ----------------------------------------------------------------------

    /// <summary>A database that must not be opened.</summary>
    private sealed class NoDatabase : IDbContextFactory<ExchangePayDbContext>
    {
        public const string Words = "The database was opened.";

        public ExchangePayDbContext CreateDbContext() => throw new InvalidOperationException(Words);
    }

    /// <summary>A database that gives up with the error of a test.</summary>
    private sealed class GivesUp(Exception error) : IDbContextFactory<ExchangePayDbContext>
    {
        public ExchangePayDbContext CreateDbContext() => throw error;
    }

    private static void LoggedOnce(TestHost host, string store, string error)
    {
        var line = Assert.Single(host.Logs.Of<StoreDashboard>());
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal($"Store {store}: the dashboard's numbers could not be read ({error})", line.Message);
        // The error itself is not handed to the log: its text and its stack stay out.
        Assert.Null(line.Exception);
    }

    [Fact]
    public async Task Numbers_that_cannot_be_read_are_no_numbers_and_a_line_in_the_log_and_no_exception()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);

        // BTCPay Server takes an exception that leaves a page with a plugin in its stack as the plugin's crash.
        var box = await world.DashboardWith(db: new NoDatabase()).ReadAsync(Store);

        Assert.Null(box);
        LoggedOnce(host, Store, nameof(InvalidOperationException));
        Assert.DoesNotContain(NoDatabase.Words, host.Logs.Everything, StringComparison.Ordinal);
        // The turn the read took is given back: the removal does not wait for a dashboard that failed.
        Assert.Equal(0, host.Get<RemovalState>().AtWork);
        // The next reader is answered as if nothing had happened.
        Assert.Equal((3, 1, 2, 3, 4), Numbers(await world.Dashboard.ReadAsync(Store)));
    }

    [Fact]
    public async Task Numbers_that_fail_half_way_are_no_numbers_at_all()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);
        // The accounts are counted, and then the deposits cannot be.
        var dashboard = world.DashboardWith(deposits: new DepositQueries(new GivesUp(new TimeoutException("The deposits took too long.")), host.Time));

        var box = await dashboard.ReadAsync(Store);

        // A box with some of its numbers would say "nothing waits" about what was never counted.
        Assert.Null(box);
        LoggedOnce(host, Store, nameof(TimeoutException));
        Assert.DoesNotContain("took too long", host.Logs.Everything, StringComparison.Ordinal);
        Assert.Equal(0, host.Get<RemovalState>().AtWork);
    }

    [Fact]
    public async Task A_dashboard_whose_reader_has_left_ends_without_an_exception_and_without_a_line_in_the_log()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);
        using var left = new CancellationTokenSource();
        await left.CancelAsync();

        var box = await world.Dashboard.ReadAsync(Store, left.Token);

        Assert.Null(box);
        Assert.Empty(host.Logs.Of<StoreDashboard>());
        Assert.Equal(0, host.Get<RemovalState>().AtWork);
        // A read that was given up while its reader is still there is a read that failed, and is written down.
        var gaveUp = world.DashboardWith(db: new GivesUp(new OperationCanceledException("The database gave up.")));
        Assert.Null(await gaveUp.ReadAsync(Store, CancellationToken.None));
        LoggedOnce(host, Store, nameof(OperationCanceledException));
    }

    [Fact]
    public async Task Once_the_plugin_s_data_is_being_removed_the_dashboard_reads_nothing()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);
        var removal = new RemovalState();
        removal.Begin();

        // The database is not opened: its tables may be gone already.
        var box = await world.DashboardWith(db: new NoDatabase(), deposits: new DepositQueries(new NoDatabase(), host.Time), removal: removal).ReadAsync(Store);

        Assert.Null(box);
        Assert.Empty(host.Logs.Of<StoreDashboard>());
    }

    // ---- The box on the dashboard -----------------------------------------------------------------------------

    /// <summary>A request at the dashboard of a store, as BTCPay Server's routing leaves it.</summary>
    private static DefaultHttpContext AtDashboard(string store)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("pay.example");
        http.Request.RouteValues["storeId"] = store;
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-dashboard")], "Test"));
        return http;
    }

    /// <summary>Renders one of the plugin's two parts the way the dashboard does: as a partial, with the dashboard's own model.</summary>
    private static async Task<RenderedView> ShowAsync(StoreDashboard dashboard, string view, string store, params string[] refused)
    {
        using var renderer = new ViewRenderer(services => services.AddSingleton(dashboard));
        var http = AtDashboard(store);
        ViewRenderer.Refuse(http, refused);
        return await renderer.RenderOnAsync(http, typeof(UIStoresController), nameof(UIStoresController.Dashboard), view,
            new StoreDashboardViewModel { StoreId = store, StoreName = "A store", CryptoCode = "BTC" });
    }

    /// <summary>The number of a part of the box and where it leads.</summary>
    private static (string Number, string? Leads) NumberOf(RenderedView box, string part) =>
        (box.TextOf($"#{part} a.h3"), box.Attribute($"#{part} a.h3", "href"));

    [Fact]
    public async Task The_box_shows_each_number_with_the_way_to_the_list_that_counts_the_same()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);

        var view = await ShowAsync(world.Dashboard, Box, Store);

        var box = view.Part("#ExchangePayDashboard");
        Assert.Equal("widget", box.Attribute("class"));
        Assert.Equal("ExchangePay", box.TextOf("header h3"));
        Assert.Equal(Pages, box.Attribute("#ExchangePayDashboard-Overview", "href"));
        Assert.Equal(("3", Pages + "/accounts"), NumberOf(box, "ExchangePayDashboard-Accounts"));
        Assert.Equal("1 with a key the exchange refuses", box.TextOf("#ExchangePayDashboard-KeysRefused"));
        Assert.Equal(Pages + "/accounts?state=refused", box.Attribute("#ExchangePayDashboard-KeysRefused", "href"));
        Assert.Equal(("2", Pages + "/deposits?show=open"), NumberOf(box, "ExchangePayDashboard-Deposits"));
        Assert.Equal(("3", Pages + "/settlement"), NumberOf(box, "ExchangePayDashboard-Runs"));
        Assert.Equal(("4", Pages + "/payouts/withdrawals?show=needs"), NumberOf(box, "ExchangePayDashboard-Payouts"));
        Assert.Equal(
            ["Exchange accounts", "Deposits that wait for your decision", "Settlement runs that wait for you", "Payout withdrawals that wait for you"],
            box.TextsOf("h6"));
        Assert.Empty(view.DeadEnds);
        // The words a list is named by in an address are the lists' own.
        Assert.Equal("refused", AccountStates.KeyRefused);
        Assert.Equal("open", DepositLists.Open);
        Assert.Equal("needs", PayoutPages.NeedsList);
        // The other store's box leads to the other store's pages.
        var others = await ShowAsync(world.Dashboard, Box, Other);
        Assert.Equal(("1", $"/plugins/{Other}/exchangepay/accounts"), NumberOf(others, "ExchangePayDashboard-Accounts"));
        // No key of its accounts is refused, so nothing says so.
        Assert.False(others.Has("#ExchangePayDashboard-KeysRefused"));
        Assert.Equal(0, host.Get<RemovalState>().AtWork);
    }

    [Fact]
    public async Task The_box_is_for_those_who_may_change_the_store_and_its_payouts_for_those_who_may_manage_them()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);

        var withoutPayouts = await ShowAsync(world.Dashboard, Box, Store, Policies.CanManagePayouts);
        var withoutStore = await ShowAsync(world.Dashboard, Box, Store, Policies.CanModifyStoreSettings);

        Assert.True(withoutPayouts.Has("#ExchangePayDashboard-Runs"));
        Assert.False(withoutPayouts.Has("#ExchangePayDashboard-Payouts"));
        Assert.DoesNotContain("Payout withdrawals", withoutPayouts.Text, StringComparison.Ordinal);
        Assert.False(withoutStore.Has("#ExchangePayDashboard"));
        Assert.Equal("", withoutStore.Text);
    }

    [Fact]
    public async Task A_store_with_nothing_of_the_plugin_s_is_shown_no_box_and_one_with_something_waiting_is()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);

        var untouched = await ShowAsync(world.Dashboard, Box, Untouched);
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"Accounts\" WHERE \"StoreId\" = '{Store}'");
        var left = await ShowAsync(world.Dashboard, Box, Store);

        Assert.Equal("", untouched.Text);
        Assert.False(untouched.Has("div") || untouched.Has("a"));
        Assert.Equal(("0", Pages + "/accounts"), NumberOf(left, "ExchangePayDashboard-Accounts"));
        Assert.Equal(("0", Pages + "/deposits?show=open"), NumberOf(left, "ExchangePayDashboard-Deposits"));
        Assert.Equal(("3", Pages + "/settlement"), NumberOf(left, "ExchangePayDashboard-Runs"));
        Assert.Equal(("4", Pages + "/payouts/withdrawals?show=needs"), NumberOf(left, "ExchangePayDashboard-Payouts"));
    }

    [Theory]
    [InlineData(Box)]
    [InlineData(Line)]
    public async Task Without_its_numbers_the_dashboard_is_shown_without_the_plugin_s_part(string view)
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);
        var removal = new RemovalState();
        removal.Begin();

        // The numbers cannot be read; and the plugin's data is being removed.
        var failed = await ShowAsync(world.DashboardWith(db: new NoDatabase()), view, Store);
        var removed = await ShowAsync(world.DashboardWith(db: new NoDatabase(), removal: removal), view, Store);
        // A dashboard without a store, which BTCPay Server does not show; the part must not be what breaks it.
        using var renderer = new ViewRenderer(services => services.AddSingleton(world.DashboardWith(db: new NoDatabase())));
        var nobody = await renderer.RenderOnAsync(AtDashboard(Store), typeof(UIStoresController), nameof(UIStoresController.Dashboard), view, null);

        Assert.All([failed, removed, nobody], shown =>
        {
            Assert.Equal("", shown.Text);
            Assert.False(shown.Has("div") || shown.Has("a"));
        });
        LoggedOnce(host, Store, nameof(InvalidOperationException));
    }

    [Theory]
    [InlineData(Box)]
    [InlineData(Line)]
    public async Task A_part_that_is_drawn_for_a_reader_who_has_left_writes_nothing_into_the_log(string view)
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        // The read ends the way a database call ends once its request was given up.
        var dashboard = world.DashboardWith(db: new GivesUp(new OperationCanceledException("The request was given up.")));
        using var renderer = new ViewRenderer(services => services.AddSingleton(dashboard));
        using var left = new CancellationTokenSource();
        await left.CancelAsync();
        var http = AtDashboard(Store);
        http.RequestAborted = left.Token;

        var shown = await renderer.RenderOnAsync(http, typeof(UIStoresController), nameof(UIStoresController.Dashboard), view,
            new StoreDashboardViewModel { StoreId = Store, StoreName = "A store", CryptoCode = "BTC" });

        // The part hands the request's own end to the read, and a reader who left is not a failure to write down.
        Assert.Equal("", shown.Text);
        Assert.Empty(host.Logs.Of<StoreDashboard>());
    }

    // ---- The line in the list of what is left to set up -------------------------------------------------------

    [Fact]
    public async Task A_store_without_an_exchange_account_is_led_to_connect_one_from_the_list_of_what_is_left_to_set_up()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);

        var view = await ShowAsync(world.Dashboard, Line, Untouched);

        var line = view.Part("a");
        Assert.Equal("SetupGuide-ExchangePay", line.Attribute("id"));
        Assert.Equal($"/plugins/{Untouched}/exchangepay/accounts", line.Attribute("href"));
        Assert.Equal("Connect an exchange account", line.Text);
        // It looks like the lines of BTCPay Server's own that are still to do, and stands among them.
        Assert.Equal("list-group-item list-group-item-action d-flex align-items-center order-1", line.Attribute("class"));
        Assert.Equal("mb-0", line.Attribute("h5", "class"));
        Assert.Empty(view.DeadEnds);
        // Only those who may connect an account are told to.
        Assert.Equal("", (await ShowAsync(world.Dashboard, Line, Untouched, Policies.CanModifyStoreSettings)).Text);
    }

    [Fact]
    public async Task A_store_with_an_exchange_account_reads_the_line_as_done_with_how_much_waits_for_a_person()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await FillAsync(world);

        var view = await ShowAsync(world.Dashboard, Line, Store);
        // The other store has an account, and three things wait there; a store with an account and nothing waiting has no such line.
        var others = await ShowAsync(world.Dashboard, Line, Other);
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"Deposits\"; DELETE FROM \"{S}\".\"SettlementRuns\"; DELETE FROM \"{S}\".\"PayoutWithdrawals\"");
        var quiet = await ShowAsync(world.Dashboard, Line, Other);

        var line = view.Part("a");
        Assert.Equal("SetupGuide-ExchangePayDone", line.Attribute("id"));
        Assert.Equal(Pages, line.Attribute("href"));
        Assert.Equal("Connect an exchange account", line.TextOf("h5"));
        // It looks like the lines of BTCPay Server's own that are done.
        Assert.Equal("list-group-item list-group-item-action d-flex align-items-center", line.Attribute("class"));
        Assert.Equal("mb-0 text-success", line.Attribute("h5", "class"));
        Assert.Equal("ExchangePay: 10 thing(s) wait for you", line.TextOf("#SetupGuide-ExchangePayWaiting"));
        Assert.False(view.Has("#SetupGuide-ExchangePay"));
        Assert.Empty(view.DeadEnds);
        Assert.Equal("ExchangePay: 3 thing(s) wait for you", others.TextOf("#SetupGuide-ExchangePayWaiting"));
        Assert.Equal($"/plugins/{Other}/exchangepay", quiet.Attribute("#SetupGuide-ExchangePayDone", "href"));
        Assert.False(quiet.Has("#SetupGuide-ExchangePayWaiting"));
        Assert.Equal("Connect an exchange account", quiet.Text);
        Assert.Equal("", (await ShowAsync(world.Dashboard, Line, Store, Policies.CanModifyStoreSettings)).Text);
    }
}
