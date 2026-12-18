using System.Diagnostics;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The removal of the plugin's data as a whole: in which order its steps are taken, what the database holds
/// afterwards, what it waits for, and what becomes of it when a step fails. BTCPay Server's own tables are
/// pretended here; they have tests of their own.
/// <para>
/// Every test has a database of its own: a removal takes the plugin's tables away.
/// </para>
/// </summary>
public sealed class PluginRemovalTests
{
    private const string Schema = ExchangePayConstants.DatabaseSchema;

    private sealed class Setup(TestDatabase database, TimeSpan patience, PluginWorker[] workers) : IAsyncDisposable
    {
        public TestDatabase Database => database;
        public RemovalState State { get; } = new();
        public FakeBTCPayRemoval BTCPay { get; } = new();
        public FakePluginUninstall Uninstall { get; } = new();
        public CapturedLogs Logs { get; } = new();

        public PluginRemoval Removal => field ??=
            new PluginRemoval(State, workers, BTCPay, Uninstall, database.Factory, Logs.For<PluginRemoval>()) { Patience = patience };

        public async Task<bool> HasSchemaAsync() =>
            await database.ScalarAsync<long>($"SELECT count(*) FROM pg_namespace WHERE nspname = '{Schema}'") == 1;

        public async Task<bool> HasHistoryAsync() =>
            await database.ScalarAsync<long>(
                $"SELECT count(*) FROM pg_class WHERE relname = '{ExchangePayConstants.MigrationsHistoryTable}'") == 1;

        public async Task<RemovalProgress> RunAsync()
        {
            Assert.True(Removal.Start());
            await Removal.Run;
            return Removal.Progress;
        }

        public async ValueTask DisposeAsync()
        {
            await Removal.Run;
            await database.DisposeAsync();
        }
    }

    private static async Task<Setup> NewAsync(TimeSpan? patience = null, params PluginWorker[] workers)
    {
        var database = new TestDatabase();
        await database.InitializeAsync();
        return new Setup(database, patience ?? TimeSpan.FromSeconds(30), workers);
    }

    private static async Task WaitUntilAsync(Func<bool> reached)
    {
        var waited = Stopwatch.StartNew();
        while (!reached())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "What the test waits for did not happen.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task The_steps_go_from_what_can_be_put_back_to_what_cannot()
    {
        var order = new List<string>();
        var worker = new PluginWorker("Watcher", _ =>
        {
            lock (order)
                order.Add("worker stopped");
            return Task.CompletedTask;
        });
        await using var setup = await NewAsync(workers: worker);
        // Each step of BTCPay Server's side notes whether the plugin's tables still stand while it runs.
        setup.BTCPay.OnStep = async step =>
        {
            var tables = await setup.HasSchemaAsync();
            lock (order)
                order.Add($"{step}, tables {(tables ? "there" : "gone")}");
        };
        setup.Uninstall.OnQueue = () =>
        {
            var tables = setup.HasSchemaAsync().GetAwaiter().GetResult();
            lock (order)
                order.Add($"uninstall, tables {(tables ? "there" : "gone")}");
        };
        Assert.Equal(new RemovalProgress(RemovalStage.NotStarted), setup.Removal.Progress);
        Assert.False(setup.State.Begun);

        var progress = await setup.RunAsync();

        Assert.Equal(
            ["worker stopped", "stores, tables there", "payouts, tables there", "invoices, tables there", "uninstall, tables gone"],
            order);
        Assert.Equal(
            new RemovalProgress(RemovalStage.Done, null, setup.BTCPay.Stores, setup.BTCPay.Payouts, setup.BTCPay.Invoices,
                TablesDropped: true, UninstallQueued: true),
            progress);
        Assert.True(setup.State.Begun);
        Assert.Equal(1, setup.Uninstall.Asked);
        // Said in the log once, with what was done, for whoever looks later why the data is gone.
        var said = Assert.Single(setup.Logs.Of<PluginRemoval>());
        Assert.Equal(LogLevel.Warning, said.Level);
        Assert.Contains("2 stores cleaned, 3 payouts cancelled, 5 prompts removed from invoices and 4 kept", said.Message);
    }

    [Fact]
    public async Task After_a_removal_the_database_holds_what_a_database_without_the_plugin_holds()
    {
        await using var setup = await NewAsync();
        await using var never = await DatabaseWithoutThePlugin.CreateAsync();
        // Rows in the tables, among them the kind a trigger refuses to change or delete.
        await using (var host = await TestHost.CreateAsync(setup.Database))
        {
            await host.AddAccountAsync("store-1");
            await using var db = setup.Database.CreateContext();
            db.Deposits.Add(Deposit("dep-1"));
            db.Decisions.Add(new DecisionData
            {
                Id = "decision-1", StoreId = "store-1", UserId = "user-1", At = TestHost.Start, Action = "TakeOutOfPool", PoolId = "pool-1",
                Details = "{\"amount\": \"1\"}", Note = "A row that a trigger keeps from being changed or deleted."
            });
            await db.SaveChangesAsync();
        }
        var before = await DatabaseCatalog.ReadAsync(setup.Database.ConnectionString);
        Assert.Contains(before, line => line.Contains(Schema, StringComparison.Ordinal));
        Assert.True(await setup.HasHistoryAsync());

        var progress = await setup.RunAsync();

        Assert.Equal(RemovalStage.Done, progress.Stage);
        Assert.True(progress.TablesDropped);
        var after = await DatabaseCatalog.ReadAsync(setup.Database.ConnectionString);
        Assert.Equal(await DatabaseCatalog.ReadAsync(never.ConnectionString), after);
        Assert.DoesNotContain(after, line => line.Contains("ExchangePay", StringComparison.OrdinalIgnoreCase));
        Assert.False(await setup.HasSchemaAsync());
        Assert.False(await setup.HasHistoryAsync());
    }

    [Fact]
    public async Task The_plugin_installs_again_on_a_database_its_data_was_removed_from()
    {
        await using var setup = await NewAsync();
        await using var fresh = new TestDatabase();
        await fresh.InitializeAsync();
        Assert.Equal(RemovalStage.Done, (await setup.RunAsync()).Stage);

        await using (var db = setup.Database.CreateContext())
            await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.MigrateAsync(db.Database);

        Assert.Equal(
            await DatabaseCatalog.ReadAsync(fresh.ConnectionString),
            await DatabaseCatalog.ReadAsync(setup.Database.ConnectionString));
        await using var again = setup.Database.CreateContext();
        Assert.Equal(0, again.Accounts.Count());
    }

    [Fact]
    public async Task While_it_runs_the_page_can_read_how_far_the_removal_is()
    {
        await using var setup = await NewAsync();
        var atPayouts = new TaskCompletionSource();
        var goOn = new TaskCompletionSource();
        setup.BTCPay.OnStep = async step =>
        {
            if (step != FakeBTCPayRemoval.PayoutsStep)
                return;
            atPayouts.SetResult();
            await goOn.Task;
        };

        Assert.True(setup.Removal.Start());
        await atPayouts.Task;

        var progress = setup.Removal.Progress;
        Assert.Equal(new RemovalProgress(RemovalStage.Running, RemovalStep.Payouts, setup.BTCPay.Stores), progress);
        Assert.True(progress.Reached(RemovalStep.StopWork));
        Assert.True(progress.Reached(RemovalStep.Stores));
        Assert.False(progress.Reached(RemovalStep.Payouts));
        Assert.False(progress.Reached(RemovalStep.Tables));
        Assert.True(await setup.HasSchemaAsync());

        goOn.SetResult();
        await setup.Removal.Run;
        Assert.All(Enum.GetValues<RemovalStep>(), step => Assert.True(setup.Removal.Progress.Reached(step)));
    }

    [Fact]
    public async Task A_removal_that_runs_or_is_done_is_not_started_a_second_time()
    {
        await using var setup = await NewAsync();
        var atStores = new TaskCompletionSource();
        var goOn = new TaskCompletionSource();
        setup.BTCPay.OnStep = async step =>
        {
            if (step != FakeBTCPayRemoval.StoresStep)
                return;
            atStores.SetResult();
            await goOn.Task;
        };

        Assert.True(setup.Removal.Start());
        await atStores.Task;
        // Two people on the page, or one who pressed twice.
        Assert.False(setup.Removal.Start());
        goOn.SetResult();
        await setup.Removal.Run;
        Assert.False(setup.Removal.Start());

        Assert.Equal(RemovalStage.Done, setup.Removal.Progress.Stage);
        Assert.Equal(
            [FakeBTCPayRemoval.StoresStep, FakeBTCPayRemoval.PayoutsStep, FakeBTCPayRemoval.InvoicesStep],
            setup.BTCPay.Taken);
        Assert.Equal(1, setup.Uninstall.Asked);
    }

    [Theory]
    [InlineData(FakeBTCPayRemoval.StoresStep, RemovalStep.Stores)]
    [InlineData(FakeBTCPayRemoval.PayoutsStep, RemovalStep.Payouts)]
    [InlineData(FakeBTCPayRemoval.InvoicesStep, RemovalStep.Invoices)]
    public async Task A_step_that_fails_stops_the_removal_before_the_tables_go_and_it_can_be_started_again(string failing, RemovalStep expected)
    {
        await using var setup = await NewAsync();
        var fail = true;
        setup.BTCPay.OnStep = step => step == failing && fail
            ? throw new InvalidOperationException("The row of the store shop-17 could not be read: secret-looking content.")
            : Task.CompletedTask;

        var failed = await setup.RunAsync();

        Assert.Equal(RemovalStage.Failed, failed.Stage);
        Assert.Equal(expected, failed.Step);
        // The kind of error and not its text, which may carry a row's content. The log has the whole of it.
        Assert.Equal("Unexpected error (InvalidOperationException).", failed.Error);
        Assert.False(failed.TablesDropped);
        Assert.False(failed.UninstallQueued);
        Assert.True(await setup.HasSchemaAsync());
        Assert.True(await setup.HasHistoryAsync());
        Assert.Equal(0, setup.Uninstall.Asked);
        var logged = Assert.Single(setup.Logs.At(LogLevel.Error));
        Assert.Contains(expected.ToString(), logged.Everything);
        Assert.Contains("shop-17", logged.Exception);
        // Nothing of the plugin starts new work again, although the removal stopped: half of it is done.
        Assert.True(setup.State.Begun);
        Assert.Null(setup.State.Enter());

        fail = false;
        var second = await setup.RunAsync();

        Assert.Equal(RemovalStage.Done, second.Stage);
        Assert.Null(second.Error);
        Assert.True(second.TablesDropped);
        Assert.True(second.UninstallQueued);
        Assert.False(await setup.HasSchemaAsync());
        // Every step is taken again from the first: each finds nothing where it already was.
        var once = new[] { FakeBTCPayRemoval.StoresStep, FakeBTCPayRemoval.PayoutsStep, FakeBTCPayRemoval.InvoicesStep };
        Assert.Equal(once.TakeWhile(step => step != failing).Append(failing).Concat(once), setup.BTCPay.Taken);
    }

    [Fact]
    public async Task What_the_database_says_when_it_refuses_a_step_is_told_as_the_database_said_it()
    {
        await using var setup = await NewAsync();
        setup.BTCPay.OnStep = step => step == FakeBTCPayRemoval.InvoicesStep
            ? setup.Database.ExecuteAsync("SELECT 1 FROM \"no such table of the test\"")
            : Task.CompletedTask;

        var failed = await setup.RunAsync();

        Assert.Equal(RemovalStage.Failed, failed.Stage);
        Assert.Equal("The database refused a step (42P01: relation \"no such table of the test\" does not exist).", failed.Error);
    }

    [Fact]
    public async Task When_BTCPay_Server_cannot_be_told_to_uninstall_the_data_is_gone_all_the_same_and_the_page_says_so()
    {
        await using var setup = await NewAsync();
        setup.Uninstall.Refuses = new UnauthorizedAccessException("Access to the path '/datadir/plugins/commands' is denied.");

        var progress = await setup.RunAsync();

        Assert.Equal(RemovalStage.Done, progress.Stage);
        Assert.True(progress.TablesDropped);
        Assert.False(progress.UninstallQueued);
        Assert.Equal("Unexpected error (UnauthorizedAccessException).", progress.UninstallError);
        // Every step is behind but the last, which is left to a person.
        Assert.Equal([RemovalStep.Uninstall], Enum.GetValues<RemovalStep>().Where(step => !progress.Reached(step)));
        Assert.Null(progress.Error);
        Assert.False(await setup.HasSchemaAsync());
        Assert.Contains(setup.Logs.At(LogLevel.Error), line => line.Everything.Contains("/datadir/plugins/commands", StringComparison.Ordinal));
        // Done is done: the tables are not looked for a second time.
        Assert.False(setup.Removal.Start());
    }

    [Fact]
    public async Task The_removal_waits_for_requests_under_way_before_it_touches_anything()
    {
        await using var setup = await NewAsync();
        var turn = setup.State.Enter()!;

        Assert.True(setup.Removal.Start());
        await Task.Delay(400);

        Assert.Equal(new RemovalProgress(RemovalStage.Running, RemovalStep.StopWork), setup.Removal.Progress);
        Assert.Empty(setup.BTCPay.Taken);
        Assert.True(await setup.HasSchemaAsync());
        // No new request gets in while it waits.
        Assert.Null(setup.State.Enter());

        turn.Dispose();
        await setup.Removal.Run;
        Assert.Equal(RemovalStage.Done, setup.Removal.Progress.Stage);
        Assert.Empty(setup.Logs.At(LogLevel.Warning).Where(line => line.Message.Contains("still under way", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_request_that_never_ends_does_not_keep_the_data_on_the_server()
    {
        await using var setup = await NewAsync(TimeSpan.FromMilliseconds(300));
        using var turn = setup.State.Enter();

        var progress = await setup.RunAsync();

        Assert.Equal(RemovalStage.Done, progress.Stage);
        Assert.False(await setup.HasSchemaAsync());
        Assert.Contains(setup.Logs.At(LogLevel.Warning),
            line => line.Message == "1 requests of ExchangePay were still under way when its data was removed");
    }

    [Fact]
    public async Task A_worker_that_does_not_end_or_fails_to_end_does_not_hold_the_removal_up()
    {
        var stopped = new List<string>();
        var workers = new[]
        {
            // One that never ends and does not look at the token, one that fails, and five more that never end.
            new PluginWorker("Deaf", _ => new TaskCompletionSource().Task),
            new PluginWorker("Broken", _ => throw new InvalidOperationException("The worker's own trouble.")),
            new PluginWorker("Fine", _ =>
            {
                lock (stopped)
                    stopped.Add("Fine");
                return Task.CompletedTask;
            })
        }.Concat(Enumerable.Range(1, 5).Select(i => new PluginWorker("Deaf " + i, _ => new TaskCompletionSource().Task))).ToArray();
        await using var setup = await NewAsync(TimeSpan.FromSeconds(1), workers);

        var waited = Stopwatch.StartNew();
        var progress = await setup.RunAsync();

        Assert.Equal(RemovalStage.Done, progress.Stage);
        Assert.False(await setup.HasSchemaAsync());
        Assert.Equal(["Fine"], stopped);
        // Side by side: six workers that take their whole second each are waited for together.
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(5), waited.Elapsed.ToString());
        var warned = setup.Logs.At(LogLevel.Warning).Where(line => line.Message.EndsWith("did not stop cleanly before the removal", StringComparison.Ordinal)).ToList();
        Assert.Equal(
            ["Broken", "Deaf", "Deaf 1", "Deaf 2", "Deaf 3", "Deaf 4", "Deaf 5"],
            warned.Select(line => line.Arguments.Single()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_worker_is_told_to_end_within_the_time_it_gets()
    {
        var cancelled = new TaskCompletionSource();
        var polite = new PluginWorker("Polite", async token =>
        {
            // Ends as soon as the removal says that the time is over.
            var over = new TaskCompletionSource();
            await using var registration = token.Register(() => over.TrySetResult());
            await over.Task;
            cancelled.TrySetResult();
        });
        await using var setup = await NewAsync(TimeSpan.FromMilliseconds(300), polite);

        var progress = await setup.RunAsync();

        Assert.Equal(RemovalStage.Done, progress.Stage);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task What_a_worker_left_waiting_for_the_end_of_its_time_hears_of_it_when_the_removal_moves_on()
    {
        // The removal stops waiting for a worker when the worker answers or when its time is over,
        // whichever comes first. Whatever the worker left behind that waits for the token has to hear
        // of it then: a token that is put away without being cancelled never tells anybody.
        var told = new TaskCompletionSource();
        var quick = new PluginWorker("Quick", token =>
        {
            token.Register(() => told.TrySetResult());
            return Task.CompletedTask;
        });
        await using var setup = await NewAsync(TimeSpan.FromMinutes(5), quick);

        var progress = await setup.RunAsync();

        Assert.Equal(RemovalStage.Done, progress.Stage);
        await told.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static DepositData Deposit(string id) => new()
    {
        Id = "row-" + id, AccountId = "account-1", AccountKey = "binance:1", DepositId = id, Asset = "USDT", NetworkId = "tron", Amount = 25m,
        State = DepositState.Settled, RawStatus = "settled", Address = "T-of-the-store", Timestamp = TestHost.Start, FirstSeen = TestHost.Start,
        LastSeen = TestHost.Start, StoreId = "store-1", Attribution = AttributionKind.Unmatched, Reason = "no invoice waited for it"
    };

    [Fact]
    public async Task The_page_that_asks_first_is_told_what_stands_in_the_plugin_s_tables()
    {
        await using var setup = await NewAsync();
        await using (var host = await TestHost.CreateAsync(setup.Database))
        {
            await host.AddAccountAsync("store-1");
            await host.AddAccountAsync("store-2", "okx");
        }
        await using (var db = setup.Database.CreateContext())
        {
            foreach (var id in new[] { "dep-1", "dep-2", "dep-3" })
                db.Deposits.Add(Deposit(id));
            // One run and one withdrawal in every state there is: only the ones that have not ended count.
            foreach (var state in Enum.GetValues<SettlementRunState>())
            {
                db.SettlementRuns.Add(new SettlementRunData
                {
                    Id = "run-" + state, StoreId = "store-1", AccountId = "account-1", AccountKey = "binance:1", HoldKey = "binance:1",
                    Kind = SettlementRunKind.Convert, Asset = "USDT", TargetAsset = "USDC", PoolId = "pool-" + state, Amount = 1m, State = state,
                    CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start
                });
            }
            foreach (var state in Enum.GetValues<PayoutWithdrawalState>())
            {
                db.PayoutWithdrawals.Add(new PayoutWithdrawalData
                {
                    Id = "withdrawal-" + state, PayoutId = "payout-" + state, StoreId = "store-1", AccountId = "account-1", AccountKey = "binance:1",
                    HoldKey = "binance:1", Asset = "USDT", NetworkId = "tron", Chain = "TRX", Address = "T-payee", PayoutAmount = 25m,
                    RequestAmount = 25m, FeeMode = PayoutFeeMode.OnTop, ClientId = "client-" + state, State = state, StartedBy = "user-1",
                    CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start
                });
            }
            // Two gift cards in every state there is, of two stores: only the ones of which nobody knows
            // yet whether the exchange redeemed them count, whichever store they were entered at.
            foreach (var state in Enum.GetValues<GiftCardRedemptionState>())
            {
                foreach (var store in new[] { "store-1", "store-2" })
                {
                    db.GiftCardRedemptions.Add(new GiftCardRedemptionData
                    {
                        Id = $"card-{state}-{store}", StoreId = store, InvoiceId = "inv-" + state, AccountId = "account-1", AccountKey = "binance:1",
                        CodeHash = $"hash-{state}-{store}", CodeHint = "WXYZ", State = state, CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start
                    });
                }
            }
            await db.SaveChangesAsync();
        }
        setup.BTCPay.Traces = new BTCPayTraces(3, 1, true, 20, 0, 12, 0, 0, 0, 6);
        setup.Uninstall.Queued = true;

        var preview = await setup.Removal.PreviewAsync();

        // Sending, Unknown and Undecided, at two stores each.
        Assert.Equal(new RemovalPreview(setup.BTCPay.Traces, Accounts: 2, Deposits: 3, OpenRuns: 4, OpenWithdrawals: 5, UninstallQueued: true)
        {
            OpenGiftCards = 6
        }, preview);
        Assert.True(preview.InTheWay);
        // Asking changes nothing.
        Assert.False(setup.State.Begun);
        Assert.Equal(new RemovalProgress(RemovalStage.NotStarted), setup.Removal.Progress);
        Assert.Empty(setup.BTCPay.Taken);
    }

    public static TheoryData<string, BTCPayTraces, bool> WhatIsInTheWay() => new()
    {
        { "nothing at all", new BTCPayTraces(0, 0, false, 0, 0, 0, 0, 0, 0, 0), false },
        { "only what is over", new BTCPayTraces(4, 2, true, 90, 0, 60, 0, 0, 0, 12), false },
        { "an open invoice that shows an address", new BTCPayTraces(0, 0, false, 1, 1, 0, 0, 0, 0, 0), true },
        { "a payment that is not final", new BTCPayTraces(0, 0, false, 1, 0, 1, 1, 0, 0, 0), true },
        { "a payout that waits", new BTCPayTraces(0, 0, false, 0, 0, 0, 0, 1, 0, 0), true },
        { "a payout that is being paid", new BTCPayTraces(0, 0, false, 0, 0, 0, 0, 0, 1, 0), true }
    };

    [Theory]
    [MemberData(nameof(WhatIsInTheWay))]
    public void Only_what_is_still_under_way_stands_in_the_way_of_a_removal(string what, BTCPayTraces traces, bool inTheWay)
    {
        Assert.True(inTheWay == new RemovalPreview(traces, 5, 80, 0, 0, false).InTheWay, what);
        // A run or a withdrawal of the plugin's own that has not ended is in the way whatever BTCPay Server holds.
        Assert.True(new RemovalPreview(traces, 5, 80, 1, 0, false).InTheWay);
        Assert.True(new RemovalPreview(traces, 5, 80, 0, 1, false).InTheWay);
        // So is a gift card of which nobody knows yet what became of it; none is none.
        Assert.True((new RemovalPreview(traces, 5, 80, 0, 0, false) { OpenGiftCards = 1 }).InTheWay);
        Assert.Equal(0, new RemovalPreview(traces, 5, 80, 0, 0, false).OpenGiftCards);
        Assert.True(inTheWay == (new RemovalPreview(traces, 5, 80, 0, 0, false) { OpenGiftCards = 0 }).InTheWay, what);
    }

    [Theory]
    [InlineData(GiftCardRedemptionState.Sending, true)]
    [InlineData(GiftCardRedemptionState.Unknown, true)]
    [InlineData(GiftCardRedemptionState.Undecided, true)]
    [InlineData(GiftCardRedemptionState.Redeemed, false)]
    [InlineData(GiftCardRedemptionState.Refused, false)]
    [InlineData(GiftCardRedemptionState.NotRedeemed, false)]
    public async Task A_gift_card_stands_in_the_way_of_a_removal_only_while_nobody_knows_what_became_of_it(GiftCardRedemptionState state, bool open)
    {
        await using var setup = await NewAsync();
        await using (var db = setup.Database.CreateContext())
        {
            db.GiftCardRedemptions.Add(new GiftCardRedemptionData
            {
                Id = "card-1", StoreId = "store-1", InvoiceId = "inv-1", AccountId = "account-1", AccountKey = "binance:1", CodeHash = "hash-1",
                CodeHint = "WXYZ", State = state, CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start
            });
            await db.SaveChangesAsync();
        }

        var preview = await setup.Removal.PreviewAsync();

        // Nothing else is under way, at BTCPay Server or in the plugin's tables.
        Assert.Equal((0, 0, open ? 1 : 0), (preview.OpenRuns, preview.OpenWithdrawals, preview.OpenGiftCards));
        Assert.Equal(open, preview.InTheWay);
    }
}
