using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The settlement ledger: which deposits it counts, counting each once, taking a
/// deposit out again, the shortfall, the sweep that finds what a write missed, and starting the ledger
/// again. After every scenario a pool holds what its entries add up to.
/// </summary>
public sealed class SettlementLedgerTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-ledger";
    private const string User = "user-1";

    private static SettlementLedger Ledger(TestHost host) => host.Get<SettlementLedger>();

    /// <summary>Switches settlement on for the store, which starts its ledger now.</summary>
    private static async Task SwitchOnAsync(TestHost host, string store = Store)
    {
        Assert.Empty(await Ledger(host).SaveSettingsAsync(store, new SettlementSettings { Enabled = true }, User));
        host.Advance(TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// The decisions of persons to start a new ledger, in every store. Switching settlement on starts a
    /// ledger too and writes a decision of the same action, which says so in its details.
    /// </summary>
    private async Task<List<DecisionData>> StartedByAPersonAsync()
    {
        await using var db = database.CreateContext();
        var started = await db.Decisions.AsNoTracking().Where(d => d.Action == SettlementLedger.ResetLedgerAction).ToListAsync();
        return started.Where(d => (string?)JObject.Parse(d.Details)["why"] == "by a person").ToList();
    }

    /// <summary>An open pause of the store that says its books do not add up: what a new ledger ends.</summary>
    private async Task<string> MismatchAsync(TestHost host, string store = Store, string id = "pause-books")
    {
        await using var db = database.CreateContext();
        db.SettlementPauses.Add(new SettlementPauseData
        {
            Id = id, Scope = SettlementPauseData.StoreScope(store), Reason = SettlementPauseReason.LedgerMismatch,
            CreatedAt = host.Now
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>A deposit read on the account and credited to an invoice by a person: a settled payment.</summary>
    private static async Task<DepositData> PaidAsync(TestHost host, TestAccount account, string id, decimal amount,
        string invoiceId = "inv-1", string store = Store)
    {
        host.OpenInvoice(store, invoiceId);
        await ReadAsync(host, account, host.Deposit(id, amount));
        var row = await host.DepositAsync(id);
        var result = await host.DepositDecisions.AssignDepositAsync(store, row.Id, invoiceId);
        Assert.True(result.Ok, result.Error);
        return await host.DepositAsync(id);
    }

    private static async Task ReadAsync(TestHost host, TestAccount account, DepositRecord record)
    {
        account.Exchange.Put(record);
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddHours(-1), host.Now, ["USDT"]));
    }

    private async Task<SettlementPoolData> PoolAsync(TestAccount account, string asset = "USDT", string store = Store)
    {
        await using var db = database.CreateContext();
        return await db.SettlementPools.AsNoTracking()
            .SingleAsync(p => p.StoreId == store && p.AccountKey == account.AccountKey && p.Asset == asset);
    }

    private async Task<List<SettlementEntryData>> EntriesAsync(string poolId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementEntries.AsNoTracking().Where(e => e.PoolId == poolId).OrderBy(e => e.Id).ToListAsync();
    }

    /// <summary>
    /// The ledger's two rules: every pool holds what its entries add up to, and no
    /// figure of a pool is below zero.
    /// </summary>
    private async Task AssertInvariantsAsync()
    {
        await using var db = database.CreateContext();
        var pools = await db.SettlementPools.AsNoTracking().ToListAsync();
        foreach (var pool in pools)
        {
            var sum = await db.SettlementEntries.Where(e => e.PoolId == pool.Id).SumAsync(e => e.Amount);
            Assert.Equal(sum, pool.Available + pool.Reserved - pool.Shortfall);
            Assert.True(pool.Available >= 0 && pool.Reserved >= 0 && pool.Shortfall >= 0);
        }
    }

    /// <summary>Gives the store's ledger a start in the past without the plugin, as a crash between two writes would leave it.</summary>
    private async Task StartLedgerAtAsync(DateTimeOffset start, string store = Store)
    {
        await using var db = database.CreateContext();
        var row = await db.StoreSettings.SingleOrDefaultAsync(s => s.StoreId == store);
        var settings = ExchangePayStoreSettings.Parse(row?.Settings);
        settings.Settlement.Enabled = true;
        settings.Settlement.LedgerStartAt = start;
        if (row is null)
            db.StoreSettings.Add(new StoreSettingsData { StoreId = store, Settings = settings.ToJson() });
        else
            row.Settings = settings.ToJson();
        await db.SaveChangesAsync();
    }

    private async Task<ExchangePayStoreSettings> StoredAsync(string store = Store)
    {
        await using var db = database.CreateContext();
        return ExchangePayStoreSettings.Parse(await db.StoreSettings.AsNoTracking().Where(s => s.StoreId == store)
            .Select(s => s.Settings).SingleAsync());
    }

    // ---- Counting -------------------------------------------------------------------------------

    [Fact]
    public async Task A_settled_payment_is_counted_in_its_pool_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SwitchOnAsync(host);

        var deposit = await PaidAsync(host, account, "dep-1", 25m);

        Assert.Equal(25m, deposit.SettlementCounted);
        var pool = await PoolAsync(account);
        Assert.Equal((25m, 0m, 0m), (pool.Available, pool.Reserved, pool.Shortfall));
        var entry = Assert.Single(await EntriesAsync(pool.Id));
        Assert.Equal((SettlementEntryKind.DepositCredit, 25m, deposit.Id), (entry.Kind, entry.Amount, entry.DepositRowId));

        // Looking again changes nothing, and neither does the sweep.
        Assert.Equal(LedgerSync.Unchanged, await Ledger(host).SyncDepositAsync(deposit.Id));
        await Ledger(host).SweepAsync();
        Assert.Single(await EntriesAsync(pool.Id));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task Nothing_is_counted_while_settlement_was_never_switched_on()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);

        var deposit = await PaidAsync(host, account, "dep-1", 25m);

        Assert.Null(deposit.SettlementCounted);
        Assert.Equal(LedgerSync.Unchanged, await Ledger(host).SyncDepositAsync(deposit.Id));
        await using var db = database.CreateContext();
        Assert.Equal(0, await db.SettlementPools.CountAsync());
        Assert.Equal(0, await db.SettlementEntries.CountAsync());
    }

    [Fact]
    public async Task A_deposit_that_is_not_final_or_has_no_invoice_is_not_counted()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SwitchOnAsync(host);

        await ReadAsync(host, account, host.Deposit("dep-1", 25m));
        await ReadAsync(host, account, host.Deposit("dep-2", 30m, state: DepositState.Processing));

        foreach (var id in new[] { "dep-1", "dep-2" })
        {
            var row = await host.DepositAsync(id);
            Assert.Null(row.SettlementCounted);
            Assert.Equal(LedgerSync.Unchanged, await Ledger(host).SyncDepositAsync(row.Id));
        }
        await using var db = database.CreateContext();
        Assert.Equal(0, await db.SettlementEntries.CountAsync());
    }

    [Fact]
    public async Task Two_processes_that_look_at_the_same_deposit_at_once_count_it_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        await using var other = host.Fork();
        var account = await host.AddAccountAsync(Store);
        // The payment is written while the store has no ledger, so nothing is counted.
        var deposit = await PaidAsync(host, account, "dep-1", 25m);
        Assert.Null(deposit.SettlementCounted);
        // Then the store's ledger turns out to have started before the deposit was first seen.
        await StartLedgerAtAsync(deposit.FirstSeen.AddMinutes(-1));

        for (var round = 0; round < 5; round++)
        {
            var results = await Task.WhenAll(
                Ledger(host).SyncDepositAsync(deposit.Id),
                Ledger(other).SyncDepositAsync(deposit.Id),
                Ledger(host).SyncDepositAsync(deposit.Id));
            Assert.Equal(round == 0 ? 1 : 0, results.Count(r => r == LedgerSync.Counted));
            Assert.All(results, r => Assert.Contains(r, new[] { LedgerSync.Counted, LedgerSync.Unchanged }));
        }

        var pool = await PoolAsync(account);
        Assert.Single(await EntriesAsync(pool.Id));
        Assert.Equal(25m, pool.Available);
        Assert.Equal(25m, (await host.DepositAsync("dep-1")).SettlementCounted);
        await AssertInvariantsAsync();
    }

    // ---- Taking a deposit out again -----------------------------------------------------------

    [Fact]
    public async Task A_deposit_the_exchange_takes_back_is_taken_out_of_its_pool()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SwitchOnAsync(host);
        await PaidAsync(host, account, "dep-1", 25m);
        await PaidAsync(host, account, "dep-2", 10m, "inv-2");

        await ReadAsync(host, account, host.Deposit("dep-1", 25m, state: DepositState.Failed));

        var row = await host.DepositAsync("dep-1");
        Assert.Equal("Unaccounted", row.PaymentStatus);
        Assert.Null(row.SettlementCounted);
        var pool = await PoolAsync(account);
        Assert.Equal((10m, 0m), (pool.Available, pool.Shortfall));
        var entries = await EntriesAsync(pool.Id);
        Assert.Equal(
            [(SettlementEntryKind.DepositCredit, 25m), (SettlementEntryKind.DepositCredit, 10m), (SettlementEntryKind.DepositReversal, -25m)],
            entries.Select(e => (e.Kind, e.Amount)));
        Assert.Equal(row.Id, entries[2].DepositRowId);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task What_the_pool_no_longer_holds_is_owed_and_the_next_credit_pays_it_first()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SwitchOnAsync(host);
        await PaidAsync(host, account, "dep-1", 25m);
        // Most of it was sold already: the pool holds 5.
        var poolId = (await PoolAsync(account)).Id;
        await using (var db = database.CreateContext())
        {
            db.SettlementEntries.Add(new SettlementEntryData
            {
                PoolId = poolId, Kind = SettlementEntryKind.Adjustment, Amount = -20m, CreatedAt = host.Now, Note = "sold"
            });
            await db.SaveChangesAsync();
            await db.SettlementPools.Where(p => p.Id == poolId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Available, 5m));
        }

        await ReadAsync(host, account, host.Deposit("dep-1", 25m, state: DepositState.Failed));

        var pool = await PoolAsync(account);
        Assert.Equal((0m, 20m), (pool.Available, pool.Shortfall));
        Assert.Contains(host.Logs.Lines, l => l.Message.Contains("dep-1") && l.Message.Contains("owed by the next payments"));
        await AssertInvariantsAsync();

        // A credit smaller than the shortfall only pays some of it.
        await PaidAsync(host, account, "dep-2", 12m, "inv-2");
        pool = await PoolAsync(account);
        Assert.Equal((0m, 8m), (pool.Available, pool.Shortfall));
        await AssertInvariantsAsync();

        // The next pays the rest, and what is left of it is available.
        await PaidAsync(host, account, "dep-3", 10m, "inv-3");
        pool = await PoolAsync(account);
        Assert.Equal((2m, 0m), (pool.Available, pool.Shortfall));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_deposit_whose_amount_changes_is_counted_with_the_new_amount()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SwitchOnAsync(host);
        var deposit = await PaidAsync(host, account, "dep-1", 25m);
        await using (var db = database.CreateContext())
            await db.Deposits.Where(d => d.Id == deposit.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Amount, 24.5m));

        Assert.Equal(LedgerSync.Recounted, await Ledger(host).SyncDepositAsync(deposit.Id));

        Assert.Equal(24.5m, (await host.DepositAsync("dep-1")).SettlementCounted);
        var pool = await PoolAsync(account);
        Assert.Equal(24.5m, pool.Available);
        Assert.Equal([25m, -25m, 24.5m], (await EntriesAsync(pool.Id)).Select(e => e.Amount));
        await AssertInvariantsAsync();
    }

    // ---- The start of the ledger ----------------------------------------------------------------

    [Fact]
    public async Task Deposits_first_seen_before_the_ledger_started_are_never_counted()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var before = await PaidAsync(host, account, "dep-1", 25m);
        host.Advance(TimeSpan.FromMinutes(1));
        await SwitchOnAsync(host);

        // The payment of the older deposit changes after the switch, and it still does not count.
        Assert.Equal(LedgerSync.Unchanged, await Ledger(host).SyncDepositAsync(before.Id));
        Assert.Equal(0, await Ledger(host).SweepAsync());
        await PaidAsync(host, account, "dep-2", 10m, "inv-2");

        Assert.Null((await host.DepositAsync("dep-1")).SettlementCounted);
        Assert.Equal(10m, (await host.DepositAsync("dep-2")).SettlementCounted);
        Assert.Equal(10m, (await PoolAsync(account)).Available);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task Switching_off_keeps_counting_and_switching_on_again_starts_a_new_ledger()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SwitchOnAsync(host);
        var firstStart = (await StoredAsync()).Settlement.LedgerStartAt;
        await PaidAsync(host, account, "dep-1", 25m);

        Assert.Empty(await Ledger(host).SaveSettingsAsync(Store, new SettlementSettings { Enabled = false }, User));
        Assert.Equal(firstStart, (await StoredAsync()).Settlement.LedgerStartAt);
        await PaidAsync(host, account, "dep-2", 10m, "inv-2");
        Assert.Equal(35m, (await PoolAsync(account)).Available);

        host.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(await Ledger(host).SaveSettingsAsync(Store, new SettlementSettings { Enabled = true }, "user-2"));

        var stored = (await StoredAsync()).Settlement;
        Assert.Equal(host.Now, stored.LedgerStartAt);
        var pool = await PoolAsync(account);
        Assert.Equal((0m, 0m, 0m), (pool.Available, pool.Reserved, pool.Shortfall));
        var closing = (await EntriesAsync(pool.Id)).Last();
        Assert.Equal((SettlementEntryKind.Adjustment, -35m, SettlementLedger.LedgerStartedAgainNote), (closing.Kind, closing.Amount, closing.Note));
        Assert.Null((await host.DepositAsync("dep-1")).SettlementCounted);
        Assert.Null((await host.DepositAsync("dep-2")).SettlementCounted);
        await using (var db = database.CreateContext())
        {
            // The first switch on was a decision too.
            Assert.Equal(2, await db.Decisions.CountAsync());
            var decision = await db.Decisions.AsNoTracking().OrderByDescending(d => d.At).FirstAsync();
            Assert.Equal((SettlementLedger.ResetLedgerAction, "user-2", Store, decision.Id), (decision.Action, decision.UserId, decision.StoreId, closing.DecisionId));
            var details = JObject.Parse(decision.Details);
            Assert.Equal("settlement switched on", (string?)details["why"]);
            Assert.Equal(35m, (decimal)details["pools"]![0]!["entries"]!);
        }
        // The older deposits stay out, also for the sweep; a new one counts.
        Assert.Equal(0, await Ledger(host).SweepAsync());
        host.Advance(TimeSpan.FromSeconds(1));
        await PaidAsync(host, account, "dep-3", 7m, "inv-3");
        Assert.Equal(7m, (await PoolAsync(account)).Available);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task Saving_settings_that_stay_on_does_not_start_the_ledger_again()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SwitchOnAsync(host);
        var start = (await StoredAsync()).Settlement.LedgerStartAt;
        await PaidAsync(host, account, "dep-1", 25m);
        host.Advance(TimeSpan.FromMinutes(1));

        // A start sent with the settings is not taken either.
        Assert.Empty(await Ledger(host).SaveSettingsAsync(Store,
            new SettlementSettings { Enabled = true, IntervalMinutes = 30, LedgerStartAt = host.Now.AddDays(-30) }, User));

        var stored = (await StoredAsync()).Settlement;
        Assert.Equal((start, 30), (stored.LedgerStartAt, stored.IntervalMinutes));
        Assert.Equal(25m, (await PoolAsync(account)).Available);
        await using var db = database.CreateContext();
        Assert.Equal(1, await db.Decisions.CountAsync());
    }

    [Fact]
    public async Task Starting_again_is_refused_while_the_store_has_a_run_or_a_payout_that_has_not_ended()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SwitchOnAsync(host);
        await PaidAsync(host, account, "dep-1", 25m);
        var hold = AccountService.HoldKey(account.View.Exchange, account.View.AccountUid, account.AccountKey);
        await using (var db = database.CreateContext())
        {
            db.SettlementRuns.Add(new SettlementRunData
            {
                Id = "run-1", StoreId = Store, AccountId = account.Id, AccountKey = account.AccountKey, HoldKey = hold,
                Kind = SettlementRunKind.Convert, Asset = "USDT", PoolId = (await PoolAsync(account)).Id, Amount = 10m,
                ReservedAmount = 10m, State = SettlementRunState.Running, CreatedAt = host.Now, UpdatedAt = host.Now
            });
            await db.SaveChangesAsync();
        }
        var pause = await MismatchAsync(host);

        Assert.Equal(SettlementLedger.RunOpenText, await Ledger(host).ResetLedgerAsync(Store, User, pause, null));
        Assert.Empty(await Ledger(host).SaveSettingsAsync(Store, new SettlementSettings { Enabled = false }, User));
        Assert.Equal([SettlementLedger.RunOpenText], await Ledger(host).SaveSettingsAsync(Store, new SettlementSettings { Enabled = true }, User));
        Assert.False((await StoredAsync()).Settlement.Enabled);
        Assert.Equal(25m, (await PoolAsync(account)).Available);

        await using (var db = database.CreateContext())
            await db.SettlementRuns.ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, SettlementRunState.Done)
                .SetProperty(r => r.FinishedAt, host.Now));
        await using (var db = database.CreateContext())
        {
            db.PayoutWithdrawals.Add(new PayoutWithdrawalData
            {
                Id = "payout-1", PayoutId = "btcpay-payout-1", StoreId = Store, AccountId = account.Id, AccountKey = account.AccountKey,
                HoldKey = hold, Asset = "USDT", NetworkId = "tron", Chain = "TRX", Address = "T-payee", PayoutAmount = 10m,
                RequestAmount = 10m, ConfirmedFee = 1m, FeeMode = PayoutFeeMode.OnTop, ClientId = "client-1",
                State = PayoutWithdrawalState.Accepted, StartedBy = User, CreatedAt = host.Now, UpdatedAt = host.Now
            });
            await db.SaveChangesAsync();
        }
        Assert.Equal(SettlementLedger.RunOpenText, await Ledger(host).ResetLedgerAsync(Store, User, pause, null));
        // A refusal leaves the pause open, so the decision can be taken once the run has ended.
        await using (var db = database.CreateContext())
            Assert.Null((await db.SettlementPauses.AsNoTracking().SingleAsync(p => p.Id == pause)).LiftedAt);

        await using (var db = database.CreateContext())
            await db.PayoutWithdrawals.ExecuteUpdateAsync(s => s
                .SetProperty(w => w.State, PayoutWithdrawalState.Completed)
                .SetProperty(w => w.FinishedAt, host.Now));
        Assert.Null(await Ledger(host).ResetLedgerAsync(Store, User, pause, "  counted twice by hand  "));
        Assert.Equal(0m, (await PoolAsync(account)).Available);
        await using (var db = database.CreateContext())
            Assert.Equal("counted twice by hand", (await db.Decisions.AsNoTracking().OrderByDescending(d => d.At).FirstAsync()).Note);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task Starting_again_lifts_the_pause_for_a_ledger_that_did_not_add_up_and_touches_no_other_store()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var otherAccount = await host.AddAccountAsync("store-other");
        await SwitchOnAsync(host);
        await SwitchOnAsync(host, "store-other");
        await PaidAsync(host, account, "dep-1", 25m);
        await PaidAsync(host, otherAccount, "dep-2", 10m, "inv-other", "store-other");
        await using (var db = database.CreateContext())
        {
            db.SettlementPauses.AddRange(
                new SettlementPauseData
                {
                    Id = "pause-1", Scope = SettlementPauseData.StoreScope(Store), Reason = SettlementPauseReason.LedgerMismatch,
                    CreatedAt = host.Now
                },
                new SettlementPauseData
                {
                    Id = "pause-2", Scope = SettlementPauseData.StoreScope("store-other"), Reason = SettlementPauseReason.LedgerMismatch,
                    CreatedAt = host.Now
                });
            await db.SaveChangesAsync();
        }

        Assert.Null(await Ledger(host).ResetLedgerAsync(Store, User, "pause-1", null));

        await using (var db = database.CreateContext())
        {
            var pauses = await db.SettlementPauses.AsNoTracking().OrderBy(p => p.Id).ToListAsync();
            Assert.Equal((User, (string?)null), (pauses[0].LiftedBy, pauses[1].LiftedBy));
            Assert.NotNull(pauses[0].LiftedAt);
            // The decision names the pause it ended.
            var decision = Assert.Single(await StartedByAPersonAsync());
            Assert.Equal("pause-1", (string?)JObject.Parse(decision.Details)["pauseId"]);
        }
        Assert.Equal(10m, (await PoolAsync(otherAccount, store: "store-other")).Available);
        Assert.Equal(10m, (await host.DepositAsync("dep-2")).SettlementCounted);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_new_ledger_is_started_only_for_the_open_pause_of_the_store_that_says_the_books_do_not_add_up()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var otherAccount = await host.AddAccountAsync("store-other");
        await SwitchOnAsync(host);
        await SwitchOnAsync(host, "store-other");
        await PaidAsync(host, account, "dep-1", 25m);
        await PaidAsync(host, otherAccount, "dep-2", 10m, "inv-other", "store-other");
        var start = (await StoredAsync()).Settlement.LedgerStartAt;
        var others = await MismatchAsync(host, "store-other", "pause-other");
        await using (var db = database.CreateContext())
        {
            db.SettlementPauses.AddRange(
                new SettlementPauseData
                {
                    Id = "pause-person", Scope = SettlementPauseData.StoreScope(Store), Reason = SettlementPauseReason.ByPerson,
                    CreatedAt = host.Now
                },
                new SettlementPauseData
                {
                    Id = "pause-price", Scope = SettlementPauseData.StoreScope(Store), Reason = SettlementPauseReason.PriceFarOff,
                    CreatedAt = host.Now
                },
                new SettlementPauseData
                {
                    Id = "pause-lifted", Scope = SettlementPauseData.StoreScope(Store), Reason = SettlementPauseReason.LedgerMismatch,
                    CreatedAt = host.Now, LiftedAt = host.Now, LiftedBy = User
                });
            await db.SaveChangesAsync();
        }
        host.Advance(TimeSpan.FromMinutes(1));

        // No pause, a pause that is not known, another store's pause, a pause of another kind and a pause
        // that has ended already: each starts nothing.
        foreach (var pause in new[] { "", "pause-none", others, "pause-person", "pause-price", "pause-lifted" })
        {
            Assert.False(await Ledger(host).EndsWithNewLedgerAsync(Store, pause));
            Assert.Equal(SettlementLedger.NoMismatchPauseText, await Ledger(host).ResetLedgerAsync(Store, User, pause, null));
        }
        Assert.Equal(start, (await StoredAsync()).Settlement.LedgerStartAt);
        Assert.Equal(25m, (await PoolAsync(account)).Available);
        Assert.Equal(10m, (await PoolAsync(otherAccount, store: "store-other")).Available);
        Assert.Empty(await StartedByAPersonAsync());
        await using (var db = database.CreateContext())
            Assert.Null((await db.SettlementPauses.AsNoTracking().SingleAsync(p => p.Id == others)).LiftedAt);

        // The store's own open pause starts one, once: the same form sent again finds the pause ended.
        var own = await MismatchAsync(host);
        Assert.True(await Ledger(host).EndsWithNewLedgerAsync(Store, own));
        Assert.Null(await Ledger(host).ResetLedgerAsync(Store, User, own, null));
        var started = (await StoredAsync()).Settlement.LedgerStartAt;
        Assert.NotEqual(start, started);
        host.Advance(TimeSpan.FromMinutes(1));
        await PaidAsync(host, account, "dep-3", 7m, "inv-3");

        Assert.False(await Ledger(host).EndsWithNewLedgerAsync(Store, own));
        Assert.Equal(SettlementLedger.NoMismatchPauseText, await Ledger(host).ResetLedgerAsync(Store, User, own, null));

        Assert.Equal(started, (await StoredAsync()).Settlement.LedgerStartAt);
        Assert.Equal(7m, (await PoolAsync(account)).Available);
        Assert.Single(await StartedByAPersonAsync());
        await AssertInvariantsAsync();
    }

    // ---- The sweep ----------------------------------------------------------------------------------

    [Fact]
    public async Task The_sweep_counts_what_a_write_missed_and_takes_out_what_no_longer_counts()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var missed = await PaidAsync(host, account, "dep-1", 25m);
        await StartLedgerAtAsync(missed.FirstSeen);

        Assert.Equal(1, await Ledger(host).SweepAsync());
        Assert.Equal(25m, (await host.DepositAsync("dep-1")).SettlementCounted);
        Assert.Equal(0, await Ledger(host).SweepAsync());

        // The payment no longer counts, and the write that should have followed did not happen.
        await using (var db = database.CreateContext())
            await db.Deposits.Where(d => d.Id == missed.Id).ExecuteUpdateAsync(s => s
                .SetProperty(d => d.State, DepositState.Failed)
                .SetProperty(d => d.PaymentStatus, "Unaccounted"));
        Assert.Equal(1, await Ledger(host).SweepAsync());
        Assert.Null((await host.DepositAsync("dep-1")).SettlementCounted);
        Assert.Equal(0m, (await PoolAsync(account)).Available);
        Assert.Equal(0, await Ledger(host).SweepAsync());
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_failed_write_to_the_ledger_leaves_the_payment_as_it_is_for_the_sweep()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await SwitchOnAsync(host);
        // The ledger's tables can't be written for a moment.
        await database.ExecuteAsync(
            $"CREATE OR REPLACE FUNCTION \"{ExchangePayConstants.DatabaseSchema}\".test_refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'not now'; END $$");
        await database.ExecuteAsync(
            $"CREATE TRIGGER test_refuse BEFORE INSERT ON \"{ExchangePayConstants.DatabaseSchema}\".\"SettlementEntries\" FOR EACH ROW EXECUTE FUNCTION \"{ExchangePayConstants.DatabaseSchema}\".test_refuse()");
        try
        {
            var deposit = await PaidAsync(host, account, "dep-1", 25m);
            Assert.Equal("Settled", deposit.PaymentStatus);
            Assert.Null(deposit.SettlementCounted);
            Assert.Contains(host.Logs.Lines, l => l.Message.Contains("ledger's sweep does it"));
        }
        finally
        {
            await database.ExecuteAsync($"DROP TRIGGER test_refuse ON \"{ExchangePayConstants.DatabaseSchema}\".\"SettlementEntries\"");
            await database.ExecuteAsync($"DROP FUNCTION \"{ExchangePayConstants.DatabaseSchema}\".test_refuse()");
        }

        Assert.Equal(1, await Ledger(host).SweepAsync());
        Assert.Equal(25m, (await host.DepositAsync("dep-1")).SettlementCounted);
        await AssertInvariantsAsync();
    }

    // ---- Saving the settings --------------------------------------------------------------------

    [Fact]
    public async Task Settings_that_are_not_valid_are_not_saved()
    {
        await using var host = await TestHost.CreateAsync(database);

        Assert.Equal(["The interval must be between 5 and 1440 minutes."],
            await Ledger(host).SaveSettingsAsync(Store, new SettlementSettings { Enabled = true, IntervalMinutes = 1 }, User));
        Assert.Equal(["NOPE is not an asset this server knows."],
            await Ledger(host).SaveSettingsAsync(Store, new SettlementSettings { Enabled = true, Convert = true, TargetAsset = "nope" }, User));

        await using var db = database.CreateContext();
        Assert.Equal(0, await db.Decisions.CountAsync());
        Assert.False((await host.Settings.GetAsync(Store)).Settlement.Enabled);
    }

    [Fact]
    public async Task The_account_to_send_to_must_be_a_main_account_of_the_store()
    {
        await using var host = await TestHost.CreateAsync(database);
        var receiving = await host.AddAccountAsync(Store, uid: "receiving");
        var main = await host.AddAccountAsync(Store, "okx", uid: "main", role: AccountRole.Main);
        var elsewhere = await host.AddAccountAsync("store-other", "kraken", uid: "elsewhere", role: AccountRole.Main);
        SettlementSettings To(string id) => new() { Enabled = true, Forward = true, MainAccountId = id };

        Assert.Equal([SettlementLedger.NotAMainAccountText], await Ledger(host).SaveSettingsAsync(Store, To(receiving.Id), User));
        Assert.Equal([SettlementLedger.MainAccountNotFoundText], await Ledger(host).SaveSettingsAsync(Store, To(elsewhere.Id), User));
        Assert.Equal([SettlementLedger.MainAccountNotFoundText], await Ledger(host).SaveSettingsAsync(Store, To("no-such-account"), User));
        Assert.False((await host.Settings.GetAsync(Store)).Settlement.Enabled);

        Assert.Empty(await Ledger(host).SaveSettingsAsync(Store, To(main.Id), User));
        var stored = (await StoredAsync()).Settlement;
        Assert.Equal((true, true, main.Id), (stored.Enabled, stored.Forward, stored.MainAccountId));
        // What the page shows comes from the settings it was saved to, in this process and in another.
        Assert.Equal(main.Id, (await host.Settings.GetAsync(Store)).Settlement.MainAccountId);
        await using var other = host.Fork();
        Assert.Equal(main.Id, (await other.Settings.GetAsync(Store)).Settlement.MainAccountId);
    }

    // ---- Accounts that are removed or change role -------------------------------------------------

    [Fact]
    public async Task Deleting_the_last_account_of_a_store_with_that_key_closes_its_pools_there_only()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, uid: "shared");
        var elsewhere = await host.AddAccountAsync("store-other", uid: "shared");
        Assert.Equal(account.AccountKey, elsewhere.AccountKey);
        await SwitchOnAsync(host);
        await SwitchOnAsync(host, "store-other");
        // One exchange account: whichever of the two keys reads it, it shows the same deposits.
        elsewhere.Exchange.Put(host.Deposit("dep-1", 25m));
        await PaidAsync(host, account, "dep-1", 25m);
        host.Advance(TimeSpan.FromMinutes(1));
        account.Exchange.Put(host.Deposit("dep-2", 10m));
        await PaidAsync(host, elsewhere, "dep-2", 10m, "inv-other", "store-other");
        var pool = await PoolAsync(account);
        Assert.Equal(35m, pool.Available + (await PoolAsync(elsewhere, store: "store-other")).Available);

        Assert.True((await host.Accounts.DeleteAsync(Store, account.Id)).Ok);

        pool = await PoolAsync(account);
        Assert.Equal((0m, 0m, 0m), (pool.Available, pool.Reserved, pool.Shortfall));
        var closing = (await EntriesAsync(pool.Id)).Last();
        Assert.Equal((SettlementEntryKind.Adjustment, -25m, SettlementLedger.AccountRemovedNote), (closing.Kind, closing.Amount, closing.Note));
        // The other store still reads the same exchange account, and keeps its pool.
        Assert.Equal(10m, (await PoolAsync(elsewhere, store: "store-other")).Available);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_main_account_that_a_stores_settings_name_cannot_be_deleted_or_become_a_receiving_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var main = await host.AddAccountAsync(Store, "okx", uid: "main", role: AccountRole.Main);
        Assert.Empty(await Ledger(host).SaveSettingsAsync(Store,
            new SettlementSettings { Enabled = true, Forward = true, MainAccountId = main.Id }, User));

        Assert.Equal([AccountService.NamedInSettingsText], (await host.Accounts.DeleteAsync(Store, main.Id)).Errors);
        Assert.Equal([AccountService.NamedInSettingsText],
            (await host.Accounts.UpdateAsync(Store, main.Id, new AccountUpdate { Role = AccountRole.Receive })).Errors);
        Assert.Equal(AccountRole.Main, (await host.AccountRowAsync(main.Id)).Role);
        // What else the form saves is not refused.
        Assert.True((await host.Accounts.UpdateAsync(Store, main.Id, new AccountUpdate { Label = "Savings" })).Ok);

        // Switched off, the settings still name it.
        Assert.Empty(await Ledger(host).SaveSettingsAsync(Store, new SettlementSettings { MainAccountId = main.Id }, User));
        Assert.Equal([AccountService.NamedInSettingsText], (await host.Accounts.DeleteAsync(Store, main.Id)).Errors);

        Assert.Empty(await Ledger(host).SaveSettingsAsync(Store, new SettlementSettings(), User));
        Assert.True((await host.Accounts.UpdateAsync(Store, main.Id, new AccountUpdate { Role = AccountRole.Receive })).Ok);
        Assert.True((await host.Accounts.DeleteAsync(Store, main.Id)).Ok);
    }
}
