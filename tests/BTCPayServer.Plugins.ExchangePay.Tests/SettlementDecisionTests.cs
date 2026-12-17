using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// A person's decisions about settlement and the hourly check:
/// each decision is one row and the change it stands for, refused when what it expects is not so;
/// pauses stop and lifted pauses start planning again; the hourly check pauses a store whose books do not
/// add up and an account whose balance is lower than the ledger claims. The ledger's two rules hold after
/// every scenario.
/// </summary>
public sealed partial class SettlementDecisionTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-decide";
    private const string User = "user-1";
    private const string S = ExchangePayConstants.DatabaseSchema;

    private sealed class Prices : ISettlementPrices
    {
        public decimal? Bid { get; set; } = 1m;

        public Task<decimal?> BidAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
            Task.FromResult(Bid);

        public Task<IReadOnlyList<decimal>> OtherBidsAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<decimal>>([]);
    }

    private sealed record Setup(TestHost Host, TestAccount Account, Prices Prices)
    {
        public FakeMoneyDesk Money => Account.Exchange.Money;
        public SettlementWorker Worker => Host.Get<SettlementWorker>();
        public SettlementDecisions Decisions => Host.Get<SettlementDecisions>();
        public SettlementChecks Checks => Host.Get<SettlementChecks>();
    }

    private async Task<Setup> SetupAsync(Action<SettlementSettings>? change = null, bool tradingWallet = false)
    {
        var prices = new Prices();
        var host = await TestHost.CreateAsync(database, configure: services => services.AddSingleton<ISettlementPrices>(prices));
        await SyncAsync(host);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        var account = await host.AddAccountAsync(Store, configure: fake =>
        {
            fake.Offer("USDT", "tron", "TRX");
            fake.SupportsTrading = true;
            fake.HasSeparateTradingWallet = tradingWallet;
            fake.Permissions = new() { CanRead = true, CanTrade = true, IpRestricted = true };
        });
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayTrade\" = true");
        account.Exchange.Money.Database = database;
        account.Exchange.Money.Price = 1m;
        var settings = new SettlementSettings { Enabled = true, Convert = true, TargetAsset = "USDC" };
        change?.Invoke(settings);
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, settings, User));
        host.Advance(TimeSpan.FromSeconds(1));
        return new Setup(host, account, prices);
    }

    private async Task SyncAsync(TestHost host) =>
        host.Time.Now = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    private static async Task PaidAsync(Setup setup, string id, decimal amount, string invoiceId = "inv-1")
    {
        var host = setup.Host;
        host.OpenInvoice(Store, invoiceId);
        setup.Account.Exchange.Put(host.Deposit(id, amount));
        await host.Reader.ReadAsync(new HistoryRead(setup.Account.AccountKey, host.Now.AddHours(-1), host.Now, ["USDT"]));
        var row = await host.DepositAsync(id);
        var result = await host.DepositDecisions.AssignDepositAsync(Store, row.Id, invoiceId);
        Assert.True(result.Ok, result.Error);
        setup.Money.SetBalance("USDT", setup.Money.Balance("USDT") + amount);
    }

    private async Task PassAsync(Setup setup)
    {
        await SyncAsync(setup.Host);
        await setup.Worker.PassAsync();
    }

    private async Task<SettlementPoolData> PoolAsync(Setup setup, string asset = "USDT")
    {
        await using var db = database.CreateContext();
        return await db.SettlementPools.AsNoTracking().SingleAsync(p => p.StoreId == Store && p.AccountKey == setup.Account.AccountKey && p.Asset == asset);
    }

    private async Task<List<SettlementRunData>> RunsAsync()
    {
        await using var db = database.CreateContext();
        return await db.SettlementRuns.AsNoTracking().OrderBy(r => r.CreatedAt).ToListAsync();
    }

    private async Task<List<SettlementStepData>> StepsAsync(string runId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementSteps.AsNoTracking().Where(s => s.RunId == runId).OrderBy(s => s.Seq).ToListAsync();
    }

    private async Task<SettlementStepData> StepAsync(string stepId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementSteps.AsNoTracking().SingleAsync(s => s.Id == stepId);
    }

    private async Task<List<SettlementEntryData>> EntriesAsync(string poolId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementEntries.AsNoTracking().Where(e => e.PoolId == poolId).OrderBy(e => e.Id).ToListAsync();
    }

    private async Task<List<SettlementPauseData>> PausesAsync()
    {
        await using var db = database.CreateContext();
        return await db.SettlementPauses.AsNoTracking().Where(p => p.LiftedAt == null).ToListAsync();
    }

    /// <summary>The decisions of this step, without the ledger started when the store switched settlement on.</summary>
    private async Task<List<DecisionData>> DecisionsAsync()
    {
        await using var db = database.CreateContext();
        return await db.Decisions.AsNoTracking().Where(d => d.Action != "ResetLedger").OrderBy(d => d.At).ThenBy(d => d.Id).ToListAsync();
    }

    private async Task<string?> HolderAsync(string holdKey)
    {
        await using var db = database.CreateContext();
        return await db.ExchangeAccountLimits.AsNoTracking().Where(l => l.HoldKey == holdKey).Select(l => l.HeldBy).FirstOrDefaultAsync();
    }

    private async Task<DateTimeOffset> DbNowAsync() =>
        new(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    /// <summary>Lets time pass for a step: every time it holds moves back.</summary>
    private Task AgeStepAsync(string stepId, TimeSpan by) =>
        database.ExecuteAsync(
            $"UPDATE \"{S}\".\"SettlementSteps\" SET \"RequestedAt\" = \"RequestedAt\" - interval '{by.TotalSeconds} seconds', " +
            $"\"BalanceBeforeAt\" = \"BalanceBeforeAt\" - interval '{by.TotalSeconds} seconds', " +
            $"\"AbsentSeenAt\" = \"AbsentSeenAt\" - interval '{by.TotalSeconds} seconds' WHERE \"Id\" = '{stepId}'; " +
            // What was credited to the account by now was credited that much longer ago as well.
            $"UPDATE \"{S}\".\"Deposits\" SET \"CreditedSeenAt\" = \"CreditedSeenAt\" - interval '{by.TotalSeconds} seconds'");

    /// <summary>The hourly check, as if the last one was long ago.</summary>
    private async Task<bool> HourlyAsync(Setup setup)
    {
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PluginState\" WHERE \"Key\" = '{SettlementChecks.HourlyKey}'");
        return await setup.Checks.RunHourlyAsync();
    }

    private async Task AssertInvariantsAsync()
    {
        await using var db = database.CreateContext();
        foreach (var pool in await db.SettlementPools.AsNoTracking().ToListAsync())
        {
            var sum = await db.SettlementEntries.Where(e => e.PoolId == pool.Id).SumAsync(e => e.Amount);
            Assert.Equal(sum, pool.Available + pool.Reserved - pool.Shortfall);
            Assert.True(pool.Available >= 0 && pool.Reserved >= 0 && pool.Shortfall >= 0);
        }
        Assert.Empty(await db.SettlementRuns.Where(r => r.FinishedAt != null && r.ReservedAmount != 0m).ToListAsync());
    }

    /// <summary>A sale sent and left <c>Unknown</c>, as old as a person may settle it.</summary>
    private async Task<SettlementStepData> UnknownSaleAsync(Setup setup, MoneyScript script, decimal amount = 25m)
    {
        await PaidAsync(setup, "dep-1", amount);
        setup.Money.Next(script);
        setup.Money.LookupError = new HttpRequestException("The exchange is down.");
        await PassAsync(setup);
        var step = Assert.Single(await StepsAsync(Assert.Single(await RunsAsync()).Id));
        Assert.Equal(SettlementStepState.Unknown, step.State);
        await AgeStepAsync(step.Id, MoneyRequests.UnknownNeedsPersonAfter + TimeSpan.FromSeconds(1));
        setup.Money.LookupError = null;
        return await StepAsync(step.Id);
    }

    // ---- The store ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_paused_store_plans_nothing_until_a_person_resumes_it()
    {
        var setup = await SetupAsync();
        var paused = await setup.Decisions.PauseAsync(Store, User, "stocktaking");
        Assert.True(paused.Written, paused.Refusal);
        Assert.Equal(SettlementDecisions.AlreadyPausedText, (await setup.Decisions.PauseAsync(Store, User)).Refusal);
        var pause = Assert.Single(await PausesAsync());
        Assert.Equal((SettlementPauseData.StoreScope(Store), SettlementPauseReason.ByPerson, User), (pause.Scope, pause.Reason, pause.CreatedBy));

        await PaidAsync(setup, "dep-1", 25m);
        await PassAsync(setup);
        Assert.Empty(await RunsAsync());
        Assert.Equal((SettlementPlanner.PausedText, (DateTimeOffset?)null), ((await PoolAsync(setup)).PlanNote, (await PoolAsync(setup)).PlanAfter));

        var resumed = await setup.Decisions.ResumeAsync(Store, User);
        Assert.True(resumed.Written, resumed.Refusal);
        Assert.Equal(SettlementDecisions.NotPausedText, (await setup.Decisions.ResumeAsync(Store, User)).Refusal);
        Assert.Empty(await PausesAsync());
        Assert.NotNull((await PoolAsync(setup)).PlanAfter);
        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Done, Assert.Single(await RunsAsync()).State);

        var decisions = await DecisionsAsync();
        Assert.Equal([SettlementDecisions.PauseAction, SettlementDecisions.ResumeAction], decisions.Select(d => d.Action));
        Assert.All(decisions, d => Assert.Equal((Store, User), (d.StoreId, d.UserId)));
        Assert.Equal("stocktaking", decisions[0].Note);
        Assert.Contains(pause.Id, decisions[1].Details);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task Settle_now_makes_a_store_that_settles_by_hand_due_and_is_refused_with_nothing_to_settle()
    {
        var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        Assert.Equal(SettlementDecisions.NothingToSettleText, (await setup.Decisions.SettleNowAsync(Store, User)).Refusal);
        await PaidAsync(setup, "dep-1", 25m);
        await PassAsync(setup);
        Assert.Empty(await RunsAsync());

        var settled = await setup.Decisions.SettleNowAsync(Store, User);
        Assert.True(settled.Written, settled.Refusal);
        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Done, Assert.Single(await RunsAsync()).State);
        Assert.Equal(25m, (await PoolAsync(setup, "USDC")).Available);
        Assert.Equal(SettlementDecisions.SettleNowAction, Assert.Single(await DecisionsAsync()).Action);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task Settle_now_is_refused_while_settlement_is_switched_off()
    {
        var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        Assert.Empty(await setup.Host.Get<SettlementLedger>().SaveSettingsAsync(Store,
            new SettlementSettings { Enabled = false, Convert = true, TargetAsset = "USDC", Trigger = SettlementTrigger.Manual }, User));
        Assert.Equal(SettlementDecisions.SwitchedOffText, (await setup.Decisions.SettleNowAsync(Store, User)).Refusal);
        Assert.Empty(await DecisionsAsync());
    }

    // ---- Pools ---------------------------------------------------------------------------------------

    [Fact]
    public async Task A_pool_stopped_after_three_failed_runs_is_planned_again_when_a_person_retries_it()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        var pool = await PoolAsync(setup);
        Assert.Equal(SettlementDecisions.NotStoppedText, (await setup.Decisions.RetryPoolAsync(Store, User, pool.Id, pool.UpdatedAt)).Refusal);
        for (var i = 1; i <= SettlementRuns.FailedRunsToStop; i++)
        {
            setup.Money.Next(MoneyScript.Refused);
            await PassAsync(setup);
            await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"PlanAfter\" = now() - interval '1 second' WHERE \"PlanAfter\" IS NOT NULL");
        }
        pool = await PoolAsync(setup);
        Assert.Equal((3, (DateTimeOffset?)null), (pool.FailedRuns, pool.PlanAfter));

        Assert.Equal(SettlementDecisions.PoolChangedText,
            (await setup.Decisions.RetryPoolAsync(Store, User, pool.Id, pool.UpdatedAt.AddSeconds(-1))).Refusal);
        Assert.Equal(SettlementDecisions.NotThisStoreText,
            (await setup.Decisions.RetryPoolAsync("another-store", User, pool.Id, pool.UpdatedAt)).Refusal);
        var retried = await setup.Decisions.RetryPoolAsync(Store, User, pool.Id, pool.UpdatedAt);
        Assert.True(retried.Written, retried.Refusal);
        pool = await PoolAsync(setup);
        Assert.Equal(0, pool.FailedRuns);
        Assert.NotNull(pool.PlanAfter);

        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Done, (await RunsAsync())[^1].State);
        var decision = Assert.Single(await DecisionsAsync());
        Assert.Equal((SettlementDecisions.RetryPoolAction, pool.Id), (decision.Action, decision.PoolId));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task Taking_out_of_a_pool_and_writing_off_a_shortfall_are_entries_that_name_the_decision()
    {
        var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        var pool = await PoolAsync(setup);

        Assert.Equal(SettlementDecisions.AmountText, (await setup.Decisions.TakeOutOfPoolAsync(Store, User, pool.Id, 0m, pool.UpdatedAt)).Refusal);
        Assert.Equal("The pool has 25 USDT available, less than 30.",
            (await setup.Decisions.TakeOutOfPoolAsync(Store, User, pool.Id, 30m, pool.UpdatedAt)).Refusal);
        var taken = await setup.Decisions.TakeOutOfPoolAsync(Store, User, pool.Id, 5m, pool.UpdatedAt, "moved to savings");
        Assert.True(taken.Written, taken.Refusal);
        Assert.Equal(SettlementDecisions.PoolChangedText,
            (await setup.Decisions.TakeOutOfPoolAsync(Store, User, pool.Id, 5m, pool.UpdatedAt)).Refusal);
        pool = await PoolAsync(setup);
        Assert.Equal(20m, pool.Available);
        var entry = (await EntriesAsync(pool.Id))[^1];
        Assert.Equal((SettlementEntryKind.Adjustment, -5m, taken.DecisionId, "taken out of the pool"), (entry.Kind, entry.Amount, entry.DecisionId, entry.Note));
        await AssertInvariantsAsync();

        Assert.Equal(SettlementDecisions.NoShortfallText, (await setup.Decisions.ShortfallWriteOffAsync(Store, User, pool.Id, pool.UpdatedAt)).Refusal);
        // A deposit taken back after it was spent leaves the pool short.
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"SettlementPools\" SET \"Available\" = 0, \"Shortfall\" = 3, \"UpdatedAt\" = now() WHERE \"Id\" = '{pool.Id}'; " +
            $"INSERT INTO \"{S}\".\"SettlementEntries\" (\"PoolId\", \"Kind\", \"Amount\", \"CreatedAt\", \"Note\") VALUES ('{pool.Id}', 'Adjustment', -23, now(), 'test')");
        await AssertInvariantsAsync();
        pool = await PoolAsync(setup);
        var written = await setup.Decisions.ShortfallWriteOffAsync(Store, User, pool.Id, pool.UpdatedAt);
        Assert.True(written.Written, written.Refusal);
        pool = await PoolAsync(setup);
        Assert.Equal((0m, 0m), (pool.Available, pool.Shortfall));
        entry = (await EntriesAsync(pool.Id))[^1];
        Assert.Equal((SettlementEntryKind.Adjustment, 3m, written.DecisionId), (entry.Kind, entry.Amount, entry.DecisionId));
        Assert.Equal([SettlementDecisions.TakeOutOfPoolAction, SettlementDecisions.ShortfallWriteOffAction], (await DecisionsAsync()).Select(d => d.Action));
        await AssertInvariantsAsync();
    }

    // ---- Pauses the plugin sets ----------------------------------------------------------------------

    [Fact]
    public async Task A_price_pause_is_lifted_only_by_a_person_who_says_they_looked_and_the_pools_are_due_again()
    {
        var setup = await SetupAsync();
        setup.Money.Price = 0.9m;
        await PaidAsync(setup, "dep-1", 20m);
        await PassAsync(setup);
        var pause = Assert.Single(await PausesAsync());
        Assert.Equal(SettlementPauseReason.PriceFarOff, pause.Reason);
        setup.Money.Price = 1m;
        await PaidAsync(setup, "dep-2", 20m, "inv-2");
        await PassAsync(setup);
        Assert.Single(await RunsAsync());

        Assert.Equal(SettlementDecisions.LookFirstText, (await setup.Decisions.LiftPauseAsync(Store, User, pause.Id)).Refusal);
        Assert.Equal(SettlementDecisions.NotThisStoreText, (await setup.Decisions.LiftPauseAsync("another-store", User, pause.Id, looked: true)).Refusal);
        var lifted = await setup.Decisions.LiftPauseAsync(Store, User, pause.Id, looked: true);
        Assert.True(lifted.Written, lifted.Refusal);
        Assert.Equal(SettlementDecisions.PauseNotOpenText, (await setup.Decisions.LiftPauseAsync(Store, User, pause.Id, looked: true)).Refusal);
        Assert.Empty(await PausesAsync());
        Assert.NotNull((await PoolAsync(setup)).PlanAfter);

        await PassAsync(setup);
        Assert.Equal(2, (await RunsAsync()).Count);
        Assert.Equal(SettlementRunState.Done, (await RunsAsync())[^1].State);
        var decision = Assert.Single(await DecisionsAsync());
        Assert.Equal(SettlementDecisions.LiftPauseAction, decision.Action);
        Assert.Equal(setup.Account.Id, decision.AccountId);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_pause_a_person_set_or_one_over_the_books_is_not_lifted_as_a_plugin_pause()
    {
        var setup = await SetupAsync();
        await setup.Decisions.PauseAsync(Store, User);
        var byPerson = Assert.Single(await PausesAsync());
        Assert.Equal(SettlementDecisions.UseResumeText, (await setup.Decisions.LiftPauseAsync(Store, User, byPerson.Id, looked: true)).Refusal);
        Assert.Equal(SettlementDecisions.PauseNotOpenText, (await setup.Decisions.LiftPauseAsync(Store, User, "no-such-pause")).Refusal);
    }

    // ---- The hourly check ------------------------------------------------------------------------------

    [Fact]
    public async Task Books_that_do_not_add_up_pause_the_store_until_a_new_ledger_is_started()
    {
        var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        Assert.True(await HourlyAsync(setup));
        Assert.Empty(await PausesAsync());

        var pool = await PoolAsync(setup);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"Available\" = 24 WHERE \"Id\" = '{pool.Id}'");
        Assert.True(await HourlyAsync(setup));
        var pause = Assert.Single(await PausesAsync());
        Assert.Equal((SettlementPauseData.StoreScope(Store), SettlementPauseReason.LedgerMismatch), (pause.Scope, pause.Reason));
        Assert.Contains(pool.Id, pause.Detail);
        Assert.Contains(setup.Host.Logs.Of<SettlementChecks>(), l => l.Level == Microsoft.Extensions.Logging.LogLevel.Error && l.Everything.Contains(pool.Id));
        Assert.Equal(SettlementDecisions.LedgerMismatchText, (await setup.Decisions.LiftPauseAsync(Store, User, pause.Id, looked: true)).Refusal);

        // Within fifty minutes of a pass, another does nothing.
        Assert.False(await setup.Checks.RunHourlyAsync());
    }

    [Fact]
    public async Task A_balance_lower_than_the_ledger_pauses_the_account_until_the_books_are_told_and_the_check_passes()
    {
        var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        Assert.True(await HourlyAsync(setup));
        Assert.Empty(await PausesAsync());

        // The merchant moved 5 USDT away at the exchange.
        setup.Money.SetBalance("USDT", 20m);
        Assert.True(await HourlyAsync(setup));
        var pause = Assert.Single(await PausesAsync());
        Assert.Equal((SettlementPauseData.AccountScope(setup.Account.AccountKey), SettlementPauseReason.BalanceLowerThanLedger), (pause.Scope, pause.Reason));
        Assert.Contains("USDT", pause.Detail);

        var refused = await setup.Decisions.LiftPauseAsync(Store, User, pause.Id);
        Assert.StartsWith("The balance check does not pass:", refused.Refusal);
        Assert.Equal((20m, 25m), (refused.Check!.Assets.Single(a => a.Asset == "USDT").Balance, refused.Check.Assets.Single(a => a.Asset == "USDT").Claimed));

        var pool = await PoolAsync(setup);
        Assert.True((await setup.Decisions.TakeOutOfPoolAsync(Store, User, pool.Id, 5m, pool.UpdatedAt)).Written);
        var lifted = await setup.Decisions.LiftPauseAsync(Store, User, pause.Id);
        Assert.True(lifted.Written, lifted.Refusal);
        Assert.True(lifted.Check!.Passed);
        Assert.Empty(await PausesAsync());
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task The_hourly_check_after_a_sale_pauses_nothing_and_frees_a_hold_whose_run_has_ended()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        await PassAsync(setup);
        var run = Assert.Single(await RunsAsync());
        Assert.Equal(SettlementRunState.Done, run.State);

        await database.ExecuteAsync($"UPDATE \"{S}\".\"ExchangeAccountLimits\" SET \"HeldBy\" = 'run:{run.Id}' WHERE \"HoldKey\" = '{run.HoldKey}'");
        Assert.Equal($"run:{run.Id}", await HolderAsync(run.HoldKey));
        Assert.True(await HourlyAsync(setup));

        Assert.Null(await HolderAsync(run.HoldKey));
        Assert.Empty(await PausesAsync());
        Assert.Contains(setup.Host.Logs.Of<SettlementChecks>(), l => l.Everything.Contains(run.HoldKey));
    }

    [Fact]
    public async Task The_hourly_check_is_made_by_one_process_however_many_ask()
    {
        var setup = await SetupAsync();
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"PluginState\" WHERE \"Key\" = '{SettlementChecks.HourlyKey}'");
        var other = setup.Host.Fork();
        var made = await Task.WhenAll(setup.Checks.RunHourlyAsync(), other.Get<SettlementChecks>().RunHourlyAsync());
        Assert.Single(made, true);
    }

    [Fact]
    public async Task A_decision_is_taken_with_a_note_of_any_length_and_keeps_no_more_of_it_than_a_note_may_have()
    {
        var setup = await SetupAsync();

        // A form posted by hand: the decision about money is not refused for its remark.
        var paused = await setup.Decisions.PauseAsync(Store, User, "  " + new string('n', DecisionText.NoteLength + 4000) + "  ");
        Assert.True(paused.Written, paused.Refusal);
        Assert.Equal(new string('n', DecisionText.NoteLength), Assert.Single(await DecisionsAsync()).Note);
        Assert.Single(await PausesAsync());
    }

    // ---- Steps -----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_lost_sale_is_settled_by_its_id_and_booked_and_the_run_goes_on()
    {
        var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.Lost);
        var id = Assert.Single(setup.Money.Requests).Id;

        Assert.Equal(DecisionText.NoIdText, (await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, " ")).Refusal);
        // The id is sent to the exchange and kept on the request: one that is long or not plain is refused.
        foreach (var odd in new[] { new string('7', DecisionText.IdLength + 1), "order 77", "order\t77", "order-77\u00e9", "order-77\u007f" })
            Assert.Equal(DecisionText.IdText, (await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, odd)).Refusal);
        Assert.Equal(MoneyRequests.StepChangedText,
            (await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt.AddSeconds(-1), id)).Refusal);
        Assert.Equal(SettlementDecisions.NotThisStoreText, (await setup.Decisions.StepHappenedAsync("another-store", User, step.Id, step.UpdatedAt, id)).Refusal);
        setup.Money.LookupError = new HttpRequestException("The exchange is down.");
        Assert.Equal("The exchange could not be asked: The exchange could not be reached.",
            (await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, id)).Refusal);
        setup.Money.LookupError = null;

        var happened = await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, id, note: "seen in the order history");
        Assert.True(happened.Written, happened.Refusal);
        var stored = await StepAsync(step.Id);
        Assert.Equal((SettlementStepState.Done, id, 25m, happened.DecisionId), (stored.State, stored.ExternalId, stored.Sold, stored.DecisionId));
        Assert.Equal(25m, (await PoolAsync(setup, "USDC")).Available);
        var saleIn = Assert.Single(await EntriesAsync((await PoolAsync(setup, "USDC")).Id));
        Assert.Equal((SettlementEntryKind.SaleIn, happened.DecisionId), (saleIn.Kind, saleIn.DecisionId));

        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Done, Assert.Single(await RunsAsync()).State);
        var decision = Assert.Single(await DecisionsAsync());
        Assert.Equal((SettlementDecisions.StepHappenedAction, step.Id, step.RunId), (decision.Action, decision.StepId, decision.RunId));
        Assert.Contains("\"by\": \"id\"", decision.Details);
        Assert.Single(setup.Money.Calls);
        Assert.Empty(setup.Money.Violations);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_step_is_not_settled_by_a_person_before_five_minutes_or_with_an_id_another_request_has()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        await PassAsync(setup);
        var first = Assert.Single(await StepsAsync(Assert.Single(await RunsAsync()).Id));
        Assert.Equal(SettlementStepState.Done, first.State);

        await PaidAsync(setup, "dep-2", 10m, "inv-2");
        setup.Money.Next(MoneyScript.Lost with { NeverListed = true });
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"PlanAfter\" = now()");
        await PassAsync(setup);
        var second = (await StepsAsync((await RunsAsync())[^1].Id)).Single();
        Assert.Equal(SettlementStepState.Unknown, second.State);
        Assert.Equal(SettlementDecisions.NotOpenForStepText,
            (await setup.Decisions.StepHappenedAsync(Store, User, second.Id, second.UpdatedAt, "sell-x")).Refusal);
        await AgeStepAsync(second.Id, MoneyRequests.UnknownNeedsPersonAfter + TimeSpan.FromSeconds(1));
        second = await StepAsync(second.Id);

        // The first sale's id: the exchange lists it, but it belongs to the first run, and sold more than this sale's 10.
        var refusal = (await setup.Decisions.StepHappenedAsync(Store, User, second.Id, second.UpdatedAt, first.ExternalId!)).Refusal;
        Assert.Equal("The exchange reports 25 USDT sold by this order, more than the 10 of this request.", refusal);
        setup.Money.Change(first.ClientId, r => r.Sold = 10m);
        refusal = (await setup.Decisions.StepHappenedAsync(Store, User, second.Id, second.UpdatedAt, first.ExternalId!)).Refusal;
        Assert.Equal($"This id already belongs to run {first.RunId}.", refusal);

        // The first sale was made with another API key of the same exchange account: an exchange that
        // reports no account id gives each key an account key of its own, and both share the hold key.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementRuns\" SET \"AccountKey\" = \"AccountKey\" || '-second-key' WHERE \"Id\" = '{first.RunId}'");
        refusal = (await setup.Decisions.StepHappenedAsync(Store, User, second.Id, second.UpdatedAt, first.ExternalId!)).Refusal;
        Assert.Equal($"This id already belongs to run {first.RunId}.", refusal);
        // And when that key is another store's, its run is not named.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementRuns\" SET \"StoreId\" = 'store-of-another' WHERE \"Id\" = '{first.RunId}'");
        refusal = (await setup.Decisions.StepHappenedAsync(Store, User, second.Id, second.UpdatedAt, first.ExternalId!)).Refusal;
        Assert.Equal("This id already belongs to a request another store made with this exchange account.", refusal);
        Assert.Empty(await DecisionsAsync());
        Assert.Equal(SettlementStepState.Unknown, (await StepAsync(second.Id)).State);
    }

    [Fact]
    public async Task A_sale_the_exchange_cannot_look_up_by_id_is_settled_on_a_person_s_figures()
    {
        var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.Lost with { NeverListed = true });

        var asked = await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, "order-77");
        Assert.True(asked.NeedsWord);
        Assert.Equal(SettlementDecisions.NeedsWordText, asked.Refusal);
        Assert.Equal("Give what was sold, above zero and at most 25, what it brought and its fee, none below zero.",
            (await setup.Decisions.StepHappenedByWordAsync(Store, User, step.Id, step.UpdatedAt, "order-77", new GivenFigures(Sold: 26m, Received: 26m))).Refusal);
        // A blank field for what it brought, and a slipped decimal point, are not figures: they would be
        // booked into the target pool as they stand.
        Assert.Equal(SettlementDecisions.NothingReceivedText,
            (await setup.Decisions.StepHappenedByWordAsync(Store, User, step.Id, step.UpdatedAt, "order-77", new GivenFigures(Sold: 25m))).Refusal);
        var price = Digits.Plain(step.PriceBeforeSend!.Value);
        Assert.Equal($"2500 USDC is more than twice what 25 USDT were worth at the price of {price} read for this sale. Check the figures: what a person gives here is booked into the USDC pool.",
            (await setup.Decisions.StepHappenedByWordAsync(Store, User, step.Id, step.UpdatedAt, "order-77", new GivenFigures(Sold: 25m, Received: 2500m))).Refusal);
        // The asset of a fee is kept on the request: a code of letters and digits, no longer than a code is.
        foreach (var odd in new[] { "us dc", "usdc!", "usd\u00e7", "usd\u0131", new string('C', DecisionText.AssetLength + 1) })
            Assert.Equal(DecisionText.FeeAssetText, (await setup.Decisions.StepHappenedByWordAsync(Store, User, step.Id, step.UpdatedAt, "order-77",
                new GivenFigures(Sold: 25m, Received: 24.9m, Fee: 0.1m, FeeAsset: odd))).Refusal);
        Assert.Equal(DecisionText.IdText, (await setup.Decisions.StepHappenedByWordAsync(Store, User, step.Id, step.UpdatedAt, "order 77",
            new GivenFigures(Sold: 25m, Received: 24.9m))).Refusal);
        Assert.Empty(await DecisionsAsync());
        Assert.Equal(SettlementStepState.Unknown, (await StepAsync(step.Id)).State);

        var given = await setup.Decisions.StepHappenedByWordAsync(Store, User, step.Id, step.UpdatedAt, "order-77",
            new GivenFigures(Sold: 25m, Received: 24.9m, Fee: 0.1m, FeeAsset: "usdc"));
        Assert.True(given.Written, given.Refusal);
        var stored = await StepAsync(step.Id);
        Assert.Equal((SettlementStepState.Done, "order-77", 25m, 24.9m, "USDC"), (stored.State, stored.ExternalId, stored.Sold, stored.Received, stored.FeeAsset));
        var usdc = await PoolAsync(setup, "USDC");
        Assert.Equal(24.8m, usdc.Available);
        var entries = await EntriesAsync(usdc.Id);
        Assert.All(entries, e => Assert.Equal(given.DecisionId, e.DecisionId));
        Assert.All(entries, e => Assert.StartsWith($"figures given by {User}", e.Note));
        Assert.Contains("\"by\": \"word\"", Assert.Single(await DecisionsAsync()).Details);

        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Done, Assert.Single(await RunsAsync()).State);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task An_exchange_that_does_not_answer_the_lookup_by_id_is_asked_again_and_no_figures_are_taken()
    {
        var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.Lost with { NeverListed = true });
        var figures = new GivenFigures(Sold: 25m, Received: 24.9m, Fee: 0.1m, FeeAsset: "usdc");

        // A server error is no answer. It says nothing about what the exchange can look up.
        setup.Money.LookupError = new ExchangeApiException(ExchangeKind.Okx, System.Net.HttpStatusCode.BadGateway, null, "Bad gateway", outcomeUnknown: true);
        var asked = await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, "order-77");
        Assert.False(asked.NeedsWord);
        Assert.StartsWith("The exchange could not be asked: ", asked.Refusal);
        var given = await setup.Decisions.StepHappenedByWordAsync(Store, User, step.Id, step.UpdatedAt, "order-77", figures);
        Assert.False(given.Written);
        Assert.StartsWith("The exchange could not be asked: ", given.Refusal);
        Assert.Empty(await DecisionsAsync());
        Assert.Equal(SettlementStepState.Unknown, (await StepAsync(step.Id)).State);

        // The adapter read an answer and cannot tell by this id: that is what the person's figures are for.
        setup.Money.LookupError = new ExchangeApiException(ExchangeKind.Okx, null, null, "The list cannot tell whether the order exists.", outcomeUnknown: true);
        asked = await setup.Decisions.StepHappenedAsync(Store, User, step.Id, step.UpdatedAt, "order-77");
        Assert.True(asked.NeedsWord);
        given = await setup.Decisions.StepHappenedByWordAsync(Store, User, step.Id, step.UpdatedAt, "order-77", figures);
        Assert.True(given.Written, given.Refusal);
        Assert.Equal(SettlementStepState.Done, (await StepAsync(step.Id)).State);
    }

    [Fact]
    public async Task A_run_that_waits_for_a_person_goes_on_when_a_lookup_finds_its_sale_after_all()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        setup.Money.Next(MoneyScript.Lost);
        setup.Money.LookupError = new HttpRequestException("The exchange is down.");
        await PassAsync(setup);
        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal(SettlementStepState.Unknown, step.State);
        await AgeStepAsync(step.Id, MoneyRequests.UnknownNeedsPersonAfter + TimeSpan.FromSeconds(1));
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"NextLookupAt\" = now() - interval '1 second' WHERE \"Id\" = '{step.Id}'");
        await PassAsync(setup);
        Assert.Equal(SettlementRunState.NeedsPerson, Assert.Single(await RunsAsync()).State);
        Assert.Equal(SettlementStepState.Unknown, (await StepAsync(step.Id)).State);

        // The exchange answers again, and the lookup finds the sale done. No person has to decide: the run
        // goes on by itself and ends, with the proceeds booked and the hold of the account given up.
        setup.Money.LookupError = null;
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"NextLookupAt\" = now() - interval '1 second' WHERE \"Id\" = '{step.Id}'");
        await PassAsync(setup);
        Assert.Equal(SettlementStepState.Done, (await StepAsync(step.Id)).State);
        Assert.Equal(25m, (await PoolAsync(setup, "USDC")).Available);
        await PassAsync(setup);
        run = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunState.Done, "Sold 25 USDT for 25 USDC."), (run.State, run.Reason));
        Assert.Null(await HolderAsync(run.HoldKey));
        Assert.Empty(await DecisionsAsync());
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_sale_that_never_reached_the_exchange_is_settled_as_not_sent_and_its_reservation_returned()
    {
        var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.NotHappened);

        var decided = await setup.Decisions.StepDidNotHappenAsync(Store, User, step.Id, step.UpdatedAt);
        Assert.True(decided.Written, decided.Refusal);
        var stored = await StepAsync(step.Id);
        Assert.Equal((SettlementStepState.NotSent, SettlementDecisions.NotSentByPersonText), (stored.State, stored.Error));
        // Still looked up, in case it turns up after all.
        Assert.NotNull(stored.NextLookupAt);

        await PassAsync(setup);
        var run = Assert.Single(await RunsAsync());
        Assert.NotNull(run.FinishedAt);
        var pool = await PoolAsync(setup);
        Assert.Equal((25m, 0m), (pool.Available, pool.Reserved));
        Assert.Equal(SettlementDecisions.StepDidNotHappenAction, Assert.Single(await DecisionsAsync()).Action);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_sale_whose_balance_went_down_is_settled_as_not_sent_only_with_the_box_ticked()
    {
        var setup = await SetupAsync();
        var step = await UnknownSaleAsync(setup, MoneyScript.Lost with { NeverListed = true });

        var refused = await setup.Decisions.StepDidNotHappenAsync(Store, User, step.Id, step.UpdatedAt);
        Assert.True(refused.NeedsBalanceBox);
        Assert.Equal((25m, 0m), (refused.BalanceBefore, refused.BalanceNow));
        Assert.Equal("The balance is lower than before the request (0 now, 25 before); it may have happened. Look at the history of the exchange.", refused.Refusal);
        Assert.Equal(SettlementStepState.Unknown, (await StepAsync(step.Id)).State);

        var decided = await setup.Decisions.StepDidNotHappenAsync(Store, User, step.Id, step.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        Assert.Equal(SettlementStepState.NotSent, (await StepAsync(step.Id)).State);
        Assert.Contains("\"balanceLowerSeen\": true", Assert.Single(await DecisionsAsync()).Details);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task An_open_sale_is_closed_after_half_an_hour_with_what_it_sold()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        setup.Money.Next(new MoneyScript { SaleState = SpotOrderState.Pending, Sold = 10m });
        await PassAsync(setup);
        var step = Assert.Single(await StepsAsync(Assert.Single(await RunsAsync()).Id));
        Assert.Equal((SettlementStepState.Accepted, 10m), (step.State, step.Sold));
        Assert.Equal(SettlementDecisions.NotOpenForStepText, (await setup.Decisions.CloseOpenSaleAsync(Store, User, step.Id, step.UpdatedAt)).Refusal);

        await AgeStepAsync(step.Id, SettlementDecisions.SaleOpenFor + TimeSpan.FromSeconds(1));
        var closed = await setup.Decisions.CloseOpenSaleAsync(Store, User, step.Id, step.UpdatedAt);
        Assert.True(closed.Written, closed.Refusal);
        var stored = await StepAsync(step.Id);
        Assert.Equal((SettlementStepState.Done, 10m, SettlementDecisions.ClosedByPersonText), (stored.State, stored.Sold, stored.Error));
        Assert.Contains("\"by\": \"lastLookup\"", Assert.Single(await DecisionsAsync()).Details);

        await PassAsync(setup);
        Assert.NotNull(Assert.Single(await RunsAsync()).FinishedAt);
        Assert.Equal(15m, (await PoolAsync(setup)).Available);
        Assert.Equal(10m, (await PoolAsync(setup, "USDC")).Available);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_sale_the_exchange_stopped_listing_an_hour_ago_is_settled_as_failed_with_what_it_had_sold()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        setup.Money.Next(new MoneyScript { SaleState = SpotOrderState.Pending, Sold = 10m });
        await PassAsync(setup);
        var step = Assert.Single(await StepsAsync(Assert.Single(await RunsAsync()).Id));
        Assert.Equal(SettlementDecisions.NotOpenForStepText, (await setup.Decisions.StepFailedAtExchangeAsync(Store, User, step.Id, step.UpdatedAt)).Refusal);

        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"AbsentSeenAt\" = now() - interval '61 minutes' WHERE \"Id\" = '{step.Id}'");
        var refused = await setup.Decisions.StepFailedAtExchangeAsync(Store, User, step.Id, step.UpdatedAt);
        Assert.True(refused.NeedsBalanceBox);
        Assert.Equal((25m, 15m), (refused.BalanceBefore, refused.BalanceNow));

        var failed = await setup.Decisions.StepFailedAtExchangeAsync(Store, User, step.Id, step.UpdatedAt, balanceLowerSeen: true);
        Assert.True(failed.Written, failed.Refusal);
        var stored = await StepAsync(step.Id);
        Assert.Equal((SettlementStepState.Failed, 10m, SettlementDecisions.FailedByPersonText), (stored.State, stored.Sold, stored.Error));
        Assert.Equal(10m, (await PoolAsync(setup, "USDC")).Available);

        await PassAsync(setup);
        Assert.NotNull(Assert.Single(await RunsAsync()).FinishedAt);
        Assert.Equal(15m, (await PoolAsync(setup)).Available);
        Assert.Equal(SettlementDecisions.StepFailedAtExchangeAction, Assert.Single(await DecisionsAsync()).Action);
        await AssertInvariantsAsync();
    }

    // ---- A transfer back that needs a person -----------------------------------------------------------

    private async Task<SettlementRunData> TransferBackStuckAsync(Setup setup)
    {
        await PaidAsync(setup, "dep-1", 30m);
        setup.Money.Next(new MoneyScript()).Next(new MoneyScript());
        for (var i = 0; i <= SettlementRuns.TransferBackWaits.Length; i++)
            setup.Money.Next(MoneyScript.Refused);
        await PassAsync(setup);
        for (var i = 0; i < SettlementRuns.TransferBackWaits.Length; i++)
        {
            await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"NextLookupAt\" = now() - interval '1 second' WHERE \"State\" = 'Planned'");
            await PassAsync(setup);
        }
        var run = Assert.Single(await RunsAsync());
        Assert.Equal(SettlementRunState.NeedsPerson, run.State);
        return run;
    }

    [Fact]
    public async Task A_transfer_back_a_person_retries_is_sent_again_and_the_run_ends()
    {
        var setup = await SetupAsync(tradingWallet: true);
        var run = await TransferBackStuckAsync(setup);

        Assert.Equal(SettlementDecisions.RunChangedText,
            (await setup.Decisions.RetryTransferBackAsync(Store, User, run.Id, run.UpdatedAt.AddSeconds(-1))).Refusal);
        var retried = await setup.Decisions.RetryTransferBackAsync(Store, User, run.Id, run.UpdatedAt);
        Assert.True(retried.Written, retried.Refusal);
        var running = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunState.Running, ""), (running.State, running.Reason));
        var planned = (await StepsAsync(run.Id))[^1];
        Assert.Equal((SettlementStepKind.TransferToFunding, SettlementStepState.Planned, "USDC", 30m), (planned.Kind, planned.State, planned.Asset, planned.Amount));

        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Done, Assert.Single(await RunsAsync()).State);
        Assert.Equal((30m, 0m), (setup.Money.Balance("USDC"), setup.Money.Balance("USDC", WalletKind.Trading)));
        Assert.Equal(MoneyRequests.RunEndedDecisionText, (await setup.Decisions.MovedByHandAsync(Store, User, run.Id, (await RunsAsync())[0].UpdatedAt)).Refusal);
        Assert.Empty(setup.Money.Violations);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_transfer_back_a_person_made_by_hand_ends_the_run_without_another_request()
    {
        var setup = await SetupAsync(tradingWallet: true);
        var run = await TransferBackStuckAsync(setup);
        var calls = setup.Money.Calls.Count;

        var moved = await setup.Decisions.MovedByHandAsync(Store, User, run.Id, run.UpdatedAt, "moved in the app");
        Assert.True(moved.Written, moved.Refusal);
        await PassAsync(setup);

        var done = Assert.Single(await RunsAsync());
        Assert.Equal(SettlementRunState.Done, done.State);
        Assert.Equal(calls, setup.Money.Calls.Count);
        var decision = Assert.Single(await DecisionsAsync());
        Assert.Equal((SettlementDecisions.MovedByHandAction, (await StepsAsync(run.Id))[^1].Id), (decision.Action, decision.StepId));
        Assert.Equal(MoneyRequests.RunEndedDecisionText, (await setup.Decisions.MovedByHandAsync(Store, User, run.Id, done.UpdatedAt)).Refusal);
        await AssertInvariantsAsync();
    }
}
