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
/// Conversion: the worker plans a due pool, the planner reserves
/// what it sells, the run takes its steps one at a time, the sale is booked into both pools, and the run
/// ends with the return of what it still holds. The pretend exchange sells at its desk's price, the price
/// guard reads a pretend ticker, and the ledger's two rules hold after every scenario.
/// </summary>
public sealed class SettlementConversionTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-convert";
    private const string User = "user-1";
    private const string S = ExchangePayConstants.DatabaseSchema;

    /// <summary>The public prices the guard reads: a queue of bids for the selling exchange, then the last one, and the others' bids.</summary>
    private sealed class Prices : ISettlementPrices
    {
        private readonly Queue<decimal?> _bids = new();
        private decimal? _last = 1m;

        public List<decimal> Others { get; } = [];
        public int BidCalls;

        public Prices Then(params decimal?[] bids)
        {
            lock (_bids)
                foreach (var bid in bids)
                    _bids.Enqueue(bid);
            return this;
        }

        public Prices Always(decimal? bid)
        {
            lock (_bids)
            {
                _bids.Clear();
                _last = bid;
            }
            return this;
        }

        public Task<decimal?> BidAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref BidCalls);
            lock (_bids)
                return Task.FromResult(_bids.TryDequeue(out var next) ? _last = next : _last);
        }

        public Task<IReadOnlyList<decimal>> OtherBidsAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<decimal>>(Others.ToArray());
    }

    private sealed record Setup(TestHost Host, TestAccount Account, Prices Prices)
    {
        public FakeMoneyDesk Money => Account.Exchange.Money;
        public SettlementWorker Worker => Host.Get<SettlementWorker>();
        public SettlementPlanner Planner => Host.Get<SettlementPlanner>();
        public SettlementRuns Runs => Host.Get<SettlementRuns>();
        public MoneyRequests Requests => Host.Get<MoneyRequests>();
    }

    /// <summary>
    /// A store that converts USDT into USDC on an account that may sell, with nothing in its pools yet.
    /// The test's clock reads what the database's reads.
    /// </summary>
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

    private static async Task SaveAsync(Setup setup, Action<SettlementSettings> change)
    {
        var settings = (await setup.Host.Settings.GetAsync(Store)).Settlement;
        change(settings);
        Assert.Empty(await setup.Host.Get<SettlementLedger>().SaveSettingsAsync(Store, settings, User));
    }

    private async Task SyncAsync(TestHost host) =>
        host.Time.Now = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    /// <summary>A deposit read on the account and credited to an invoice by a person: the ledger counts it.</summary>
    private static async Task<DepositData> PaidAsync(Setup setup, string id, decimal amount, string invoiceId = "inv-1")
    {
        var host = setup.Host;
        host.OpenInvoice(Store, invoiceId);
        setup.Account.Exchange.Put(host.Deposit(id, amount));
        await host.Reader.ReadAsync(new HistoryRead(setup.Account.AccountKey, host.Now.AddHours(-1), host.Now, ["USDT"]));
        var row = await host.DepositAsync(id);
        var result = await host.DepositDecisions.AssignDepositAsync(Store, row.Id, invoiceId);
        Assert.True(result.Ok, result.Error);
        setup.Money.SetBalance("USDT", setup.Money.Balance("USDT") + amount);
        return await host.DepositAsync(id);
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

    private async Task<string?> HolderAsync(string holdKey)
    {
        await using var db = database.CreateContext();
        return await db.ExchangeAccountLimits.AsNoTracking().Where(l => l.HoldKey == holdKey).Select(l => l.HeldBy).FirstOrDefaultAsync();
    }

    private Task<DateTimeOffset> DbNowAsync() =>
        database.ScalarAsync<DateTime>("SELECT now()").ContinueWith(t => new DateTimeOffset(DateTime.SpecifyKind(t.Result, DateTimeKind.Utc)));

    /// <summary>The ledger's two rules: every pool holds what its entries add up to, and no figure is below zero.</summary>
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

    // ---- The whole way --------------------------------------------------------------------------

    [Fact]
    public async Task A_counted_deposit_is_sold_into_the_target_asset_by_one_pass_of_the_worker()
    {
        var setup = await SetupAsync();

        await PaidAsync(setup, "dep-1", 25m);

        // The store settles on credit: the pool is due at once.
        var due = await PoolAsync(setup);
        Assert.Equal(25m, due.Available);
        Assert.NotNull(due.PlanAfter);
        Assert.True(due.PlanAfter <= await DbNowAsync());

        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunKind.Convert, SettlementRunState.Done, "USDT", "USDC", 25m), (run.Kind, run.State, run.Asset, run.TargetAsset, run.Amount));
        Assert.Equal((1m, 25m), (run.PlannedPrice, run.PlannedValue));
        Assert.Equal("Sold 25 USDT for 25 USDC.", run.Reason);
        Assert.NotNull(run.FinishedAt);
        Assert.Null(run.LeaseOwner);
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal((SettlementStepKind.Sell, SettlementStepState.Done, "USDTUSDC", 25m, 1m), (step.Kind, step.State, step.Market, step.Sold, step.PriceBeforeSend));

        var usdt = await PoolAsync(setup);
        Assert.Equal((0m, 0m, 0m, 0), (usdt.Available, usdt.Reserved, usdt.Shortfall, usdt.FailedRuns));
        Assert.Null(usdt.PlanAfter);
        Assert.StartsWith("The last sale ended: Sold 25 USDT", usdt.PlanNote);
        var usdc = await PoolAsync(setup, "USDC");
        Assert.Equal(25m, usdc.Available);
        Assert.Equal([(SettlementEntryKind.SaleOut, -25m)], (await EntriesAsync(usdt.Id)).Where(e => e.StepId != null).Select(e => (e.Kind, e.Amount)));
        Assert.Equal([(SettlementEntryKind.SaleIn, 25m)], (await EntriesAsync(usdc.Id)).Select(e => (e.Kind, e.Amount)));
        Assert.Null(await HolderAsync(run.HoldKey));
        Assert.Equal((0m, 25m), (setup.Money.Balance("USDT"), setup.Money.Balance("USDC")));
        Assert.Empty(setup.Money.Violations);
        await AssertInvariantsAsync();

        // What the sale produced is due at once, and kept: it is the asset the account sells for.
        await PassAsync(setup);
        usdc = await PoolAsync(setup, "USDC");
        Assert.Equal((null, SettlementPlanner.KeptText), (usdc.PlanAfter, usdc.PlanNote));
        Assert.Single(await RunsAsync());
    }

    [Fact]
    public async Task On_an_account_with_a_trading_wallet_the_sale_is_carried_there_and_its_proceeds_back()
    {
        var setup = await SetupAsync(tradingWallet: true);
        await PaidAsync(setup, "dep-1", 40m);

        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal(SettlementRunState.Done, run.State);
        Assert.Equal(
            [
                (SettlementStepKind.TransferToTrading, "USDT", 40m, SettlementStepState.Done),
                (SettlementStepKind.Sell, "USDT", 40m, SettlementStepState.Done),
                (SettlementStepKind.TransferToFunding, "USDC", 40m, SettlementStepState.Done)
            ],
            (await StepsAsync(run.Id)).Select(s => (s.Kind, s.Asset, s.Amount, s.State)));
        Assert.Equal((0m, 40m), (setup.Money.Balance("USDT"), setup.Money.Balance("USDC")));
        Assert.Equal((0m, 0m), (setup.Money.Balance("USDT", WalletKind.Trading), setup.Money.Balance("USDC", WalletKind.Trading)));
        Assert.Equal(40m, (await PoolAsync(setup, "USDC")).Available);
        Assert.Empty(setup.Money.Violations);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_fee_in_the_target_asset_comes_off_the_proceeds_and_one_in_the_sold_asset_off_the_pool()
    {
        var setup = await SetupAsync(s => s.MaxSaleValue = 10m);
        setup.Money.SaleFee = 0.5m;
        setup.Money.SaleFeeAsset = "USDC";
        await PaidAsync(setup, "dep-1", 10m);
        await PassAsync(setup);

        Assert.Equal(9.5m, (await PoolAsync(setup, "USDC")).Available);
        Assert.Equal("Sold 10 USDT for 10 USDC, fee 0.5 USDC.", (await RunsAsync()).Single().Reason);
        await AssertInvariantsAsync();

        // A fee in the sold asset: the run holds only what it sells, so the fee comes out of what the pool
        // has available, and only as far as it has it; it is never owed.
        setup.Money.SaleFeeAsset = "USDT";
        setup.Money.SaleFee = 0.2m;
        await PaidAsync(setup, "dep-2", 10.1m, "inv-2");
        await PassAsync(setup);

        var runs = await RunsAsync();
        Assert.Equal([10m, 10m], runs.Select(r => r.Amount));
        Assert.All(runs, r => Assert.Equal(SettlementRunState.Done, r.State));
        var usdt = await PoolAsync(setup);
        Assert.Equal((0m, 0m, 0m), (usdt.Available, usdt.Reserved, usdt.Shortfall));
        var fee = Assert.Single(await EntriesAsync(usdt.Id), e => e.Kind == SettlementEntryKind.Fee);
        Assert.Equal((-0.1m, "fee 0.2 USDT, 0.1 of it booked"), (fee.Amount, fee.Note));
        await AssertInvariantsAsync();
    }

    // ---- Planning -------------------------------------------------------------------------------

    [Fact]
    public async Task A_bid_far_below_the_other_exchanges_plans_nothing_and_the_pool_waits_a_quarter_of_an_hour()
    {
        var setup = await SetupAsync();
        setup.Prices.Always(1m);
        setup.Prices.Others.AddRange([1.05m, 1.06m]);
        await PaidAsync(setup, "dep-1", 25m);

        var pool = await PoolAsync(setup);
        var outcome = await setup.Planner.PlanAsync(pool.Id);

        Assert.Equal(new PlanOutcome(null, SettlementPlanner.PriceFarText), outcome);
        Assert.Empty(await RunsAsync());
        pool = await PoolAsync(setup);
        Assert.Equal((25m, 0m, SettlementPlanner.PriceFarText), (pool.Available, pool.Reserved, pool.PlanNote));
        var wait = pool.PlanAfter!.Value - await DbNowAsync();
        Assert.InRange(wait, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));

        // Within the gap, the sale is planned.
        setup.Prices.Others.Clear();
        setup.Prices.Others.AddRange([1.01m, 1.02m]);
        Assert.NotNull((await setup.Planner.PlanAsync(pool.Id)).RunId);
    }

    [Fact]
    public async Task No_price_and_no_market_plan_nothing_and_say_why()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        var pool = await PoolAsync(setup);

        setup.Prices.Always(null);
        Assert.Equal("No price for USDT/USDC on this exchange.", (await setup.Planner.PlanAsync(pool.Id)).Note);
        Assert.NotNull((await PoolAsync(setup)).PlanAfter);

        setup.Prices.Always(1m);
        setup.Account.Exchange.Market = (_, _) => null;
        Assert.Equal("No market for USDT/USDC on this account.", (await setup.Planner.PlanAsync(pool.Id)).Note);
        // More money does not make a market: the pool waits for a change on a store that settles on credit.
        Assert.Null((await PoolAsync(setup)).PlanAfter);

        setup.Account.Exchange.Market = null;
        setup.Account.Exchange.MarketError = new HttpRequestException("The line is down.");
        Assert.StartsWith("The market could not be read: ", (await setup.Planner.PlanAsync(pool.Id)).Note);
        Assert.NotNull((await PoolAsync(setup)).PlanAfter);
        Assert.Empty(await RunsAsync());
        Assert.Equal((25m, 0m), ((await PoolAsync(setup)).Available, (await PoolAsync(setup)).Reserved));
    }

    [Fact]
    public async Task A_pool_below_the_smallest_sale_waits_for_more_money()
    {
        var setup = await SetupAsync(s => s.MinSaleValue = 100m);
        await PaidAsync(setup, "dep-1", 25m);

        await PassAsync(setup);

        Assert.Empty(await RunsAsync());
        var pool = await PoolAsync(setup);
        // The note says whose minimum it is: this one is the store's own and can be lowered in Settings.
        Assert.Equal((null, "The pool holds less than the \"Smallest sale\" set in Settings (100 USDC). It is sold once more has come in."),
            (pool.PlanAfter, pool.PlanNote));

        // The exchange's own smallest amount is named in the sold asset when it is the larger.
        var exchange = PayoutPlanner.ExchangeName(setup.Account.View.Exchange);
        setup.Account.Exchange.Market = (b, q) => new SpotMarket { Symbol = b + q, Base = b, Quote = q, MinAmount = 200m };
        Assert.Equal($"The pool holds less than the smallest sale {exchange} takes on this market (200 USDT). It is sold once more has come in.",
            (await setup.Planner.PlanAsync(pool.Id)).Note);

        // With no "Smallest sale" of the store's own, the exchange's smallest value is the limit, and the note says so.
        await SaveAsync(setup, s => s.MinSaleValue = 0m);
        setup.Account.Exchange.Market = (b, q) => new SpotMarket { Symbol = b + q, Base = b, Quote = q, MinValue = 50m };
        Assert.Equal($"The pool holds less than the smallest sale {exchange} takes on this market (50 USDC). It is sold once more has come in.",
            (await setup.Planner.PlanAsync(pool.Id)).Note);

        // The larger of the two is named: a "Smallest sale" below the exchange's changes nothing.
        await SaveAsync(setup, s => s.MinSaleValue = 30m);
        Assert.Equal($"The pool holds less than the smallest sale {exchange} takes on this market (50 USDC). It is sold once more has come in.",
            (await setup.Planner.PlanAsync(pool.Id)).Note);
        await SaveAsync(setup, s => s.MinSaleValue = 100m);

        // A further payment makes it due again, and then large enough.
        setup.Account.Exchange.Market = null;
        await PaidAsync(setup, "dep-2", 80m, "inv-2");
        await PassAsync(setup);
        var run = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunState.Done, 105m), (run.State, run.Amount));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task The_largest_sale_and_the_daily_limit_cut_what_is_sold()
    {
        var setup = await SetupAsync(s =>
        {
            s.MaxSaleValue = 10m;
            s.MaxSaleValuePerDay = 15m;
        });
        await PaidAsync(setup, "dep-1", 25m);

        // The first run sells the largest sale; the pool still has some, so it is due again at once.
        await PassAsync(setup);
        var first = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunState.Done, 10m), (first.State, first.Amount));
        var pool = await PoolAsync(setup);
        Assert.Equal(15m, pool.Available);
        Assert.True(pool.PlanAfter <= await DbNowAsync());

        // The second sells what is left of the day; the third finds the day used up.
        await PassAsync(setup);
        await PassAsync(setup);
        var runs = await RunsAsync();
        Assert.Equal([10m, 5m], runs.Select(r => r.Amount));
        pool = await PoolAsync(setup);
        Assert.Equal((10m, SettlementPlanner.DailyLimitText), (pool.Available, pool.PlanNote));
        Assert.InRange(pool.PlanAfter!.Value - await DbNowAsync(), TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task Planning_stops_for_settings_pauses_the_store_and_the_asset_the_account_already_sells_for()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        var pool = await PoolAsync(setup);

        await database.ExecuteAsync(
            $"INSERT INTO \"{S}\".\"SettlementPauses\" (\"Id\", \"Scope\", \"Reason\", \"Detail\", \"CreatedAt\") " +
            $"VALUES ('pause-1', '{SettlementPauseData.AccountScope(setup.Account.AccountKey)}', 'ByPerson', '', now())");
        Assert.Equal(SettlementPlanner.PausedText, (await setup.Planner.PlanAsync(pool.Id)).Note);
        Assert.Null((await PoolAsync(setup)).PlanAfter);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPauses\" SET \"LiftedAt\" = now()");

        setup.Host.Stores.Remove(Store);
        Assert.Equal(SettlementPlanner.StoreGoneText, (await setup.Planner.PlanAsync(pool.Id)).Note);
        setup.Host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });

        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"SettlementTarget\" = 'USDT'");
        Assert.Equal(SettlementPlanner.KeptText, (await setup.Planner.PlanAsync(pool.Id)).Note);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"SettlementTarget\" = NULL, \"MayTrade\" = false");
        Assert.Equal($"{SettlementPlanner.KeptText} The exchange account may not sell.", (await setup.Planner.PlanAsync(pool.Id)).Note);
        Assert.Empty(await RunsAsync());
        Assert.Equal((25m, 0m), ((await PoolAsync(setup)).Available, (await PoolAsync(setup)).Reserved));
    }

    [Fact]
    public async Task A_store_that_settles_by_hand_is_not_planned_by_the_worker()
    {
        var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);

        Assert.Null((await PoolAsync(setup)).PlanAfter);
        await PassAsync(setup);
        await PassAsync(setup);

        Assert.Empty(await RunsAsync());
        Assert.Equal(25m, (await PoolAsync(setup)).Available);
    }

    [Fact]
    public async Task A_store_that_settles_on_an_interval_is_planned_once_the_interval_has_passed()
    {
        var setup = await SetupAsync(s =>
        {
            s.Trigger = SettlementTrigger.Interval;
            s.IntervalMinutes = 30;
        });
        await PaidAsync(setup, "dep-1", 25m);
        // The counted deposit gives the pool its time.
        var pool = await PoolAsync(setup);
        Assert.InRange(pool.PlanAfter!.Value - await DbNowAsync(), TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(30));

        await PassAsync(setup);

        Assert.Equal(pool.PlanAfter, (await PoolAsync(setup)).PlanAfter);
        Assert.Empty(await RunsAsync());

        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"PlanAfter\" = now() - interval '1 second'");
        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Done, Assert.Single(await RunsAsync()).State);
        pool = await PoolAsync(setup);
        Assert.Equal((0m, null), (pool.Available, pool.PlanAfter));

        // The next payment is settled an interval later as well, not only the first one.
        await PaidAsync(setup, "dep-2", 10m, "inv-2");
        pool = await PoolAsync(setup);
        Assert.InRange(pool.PlanAfter!.Value - await DbNowAsync(), TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(30));
        // A payment that comes while the pool waits does not move its time.
        await PaidAsync(setup, "dep-3", 5m, "inv-3");
        Assert.Equal(pool.PlanAfter, (await PoolAsync(setup)).PlanAfter);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"PlanAfter\" = now() - interval '1 second' WHERE \"Id\" = '{pool.Id}'");
        await PassAsync(setup);
        var runs = await RunsAsync();
        Assert.Equal(2, runs.Count);
        Assert.Equal((SettlementRunState.Done, 15m), (runs[1].State, runs[1].Amount));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_counted_payment_makes_a_pool_due_that_has_no_time_left_after_a_failed_run_but_never_shortens_its_wait()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        var pool = await PoolAsync(setup);

        // One run failed, and the planning after its wait made no run for a reason that needs more money:
        // the pool has no time set. The next payment is that money.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"FailedRuns\" = 1, \"PlanAfter\" = NULL, \"PlanNote\" = 'waits' WHERE \"Id\" = '{pool.Id}'");
        await PaidAsync(setup, "dep-2", 10m, "inv-2");
        Assert.True((await PoolAsync(setup)).PlanAfter <= await DbNowAsync());

        // While the pool waits after a failed run, a payment does not shorten the wait.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"FailedRuns\" = 1, \"PlanAfter\" = now() + interval '15 minutes' WHERE \"Id\" = '{pool.Id}'");
        var waits = (await PoolAsync(setup)).PlanAfter;
        await PaidAsync(setup, "dep-3", 10m, "inv-3");
        Assert.Equal(waits, (await PoolAsync(setup)).PlanAfter);

        // After three failed runs in a row the pool is stopped until a person looks: no payment starts it.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"FailedRuns\" = 3, \"PlanAfter\" = NULL WHERE \"Id\" = '{pool.Id}'");
        await PaidAsync(setup, "dep-4", 10m, "inv-4");
        Assert.Null((await PoolAsync(setup)).PlanAfter);
    }

    [Fact]
    public async Task Saving_an_exchange_account_makes_the_store_s_pools_due_at_once_unless_the_store_settles_by_hand()
    {
        var setup = await SetupAsync();
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayTrade\" = false");
        await PaidAsync(setup, "dep-1", 25m);
        await PassAsync(setup);
        var pool = await PoolAsync(setup);
        Assert.Null(pool.PlanAfter);
        Assert.StartsWith(SettlementPlanner.KeptText, pool.PlanNote);
        Assert.Empty(await RunsAsync());

        // The account is allowed to sell and saved: its pool is looked at again without waiting for a payment.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayTrade\" = true");
        Assert.True((await setup.Host.Accounts.UpdateAsync(Store, setup.Account.Id, new AccountUpdate { Label = "Sells now" })).Ok);
        Assert.True((await PoolAsync(setup)).PlanAfter <= await DbNowAsync());
        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Done, Assert.Single(await RunsAsync()).State);

        // A store that settles by hand is not planned by a saved account.
        Assert.Empty(await setup.Host.Get<SettlementLedger>().SaveSettingsAsync(Store,
            new SettlementSettings { Enabled = true, Convert = true, TargetAsset = "USDC", Trigger = SettlementTrigger.Manual }, User));
        await PaidAsync(setup, "dep-2", 10m, "inv-2");
        Assert.Null((await PoolAsync(setup)).PlanAfter);
        Assert.True((await setup.Host.Accounts.UpdateAsync(Store, setup.Account.Id, new AccountUpdate { Label = "Saved again" })).Ok);
        Assert.Null((await PoolAsync(setup)).PlanAfter);
    }

    [Fact]
    public async Task Saving_settings_that_settle_by_themselves_makes_the_store_s_pools_due_at_once()
    {
        var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        Assert.Null((await PoolAsync(setup)).PlanAfter);

        Assert.Empty(await setup.Host.Get<SettlementLedger>().SaveSettingsAsync(Store,
            new SettlementSettings { Enabled = true, Convert = true, TargetAsset = "USDC", Trigger = SettlementTrigger.OnCredit }, User));

        Assert.True((await PoolAsync(setup)).PlanAfter <= await DbNowAsync());
        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Done, Assert.Single(await RunsAsync()).State);
    }

    [Fact]
    public async Task A_price_that_cannot_be_read_just_before_the_sale_cancels_the_run()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        setup.Prices.Then(1m, null);

        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunState.Cancelled, SettlementRuns.NoPriceBeforeSaleText), (run.State, run.Reason));
        Assert.Empty(setup.Money.Calls);
        Assert.Equal((25m, 0m), ((await PoolAsync(setup)).Available, (await PoolAsync(setup)).Reserved));
        await AssertInvariantsAsync();
    }

    // ---- The price guard ------------------------------------------------------------------------

    [Fact]
    public async Task A_price_that_fell_before_the_sale_is_sent_cancels_the_run_and_returns_the_reservation()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);
        // Planned at 1; just before the sale the bid reads 0.9, more than two percent lower.
        setup.Prices.Then(1m, 0.9m);

        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunState.Cancelled, string.Format(SettlementRuns.PriceFellText, 1m, 0.9m, 2m)), (run.State, run.Reason));
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal(SettlementStepState.Cancelled, step.State);
        Assert.Empty(setup.Money.Calls);
        var pool = await PoolAsync(setup);
        Assert.Equal((25m, 0m, 0), (pool.Available, pool.Reserved, pool.FailedRuns));
        Assert.InRange(pool.PlanAfter!.Value - await DbNowAsync(), TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
        Assert.Null(await HolderAsync(run.HoldKey));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_sale_that_got_a_much_worse_price_than_was_read_pauses_the_account()
    {
        var setup = await SetupAsync();
        setup.Money.Price = 0.9m;
        await PaidAsync(setup, "dep-1", 20m);

        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal(SettlementRunState.Done, run.State);
        Assert.Equal(18m, (await PoolAsync(setup, "USDC")).Available);
        var pause = Assert.Single(await PausesAsync());
        Assert.Equal((SettlementPauseData.AccountScope(setup.Account.AccountKey), SettlementPauseReason.PriceFarOff), (pause.Scope, pause.Reason));
        Assert.Contains(run.Id, pause.Detail);
        await AssertInvariantsAsync();

        // The account sells nothing more until a person lifts the pause.
        await PaidAsync(setup, "dep-2", 20m, "inv-2");
        await PassAsync(setup);
        Assert.Single(await RunsAsync());
        Assert.Equal(SettlementPlanner.PausedText, (await PoolAsync(setup)).PlanNote);
    }

    // ---- Runs that fail ------------------------------------------------------------------------

    [Fact]
    public async Task A_refused_sale_fails_the_run_and_after_three_in_a_row_the_pool_waits_for_a_person()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 25m);

        for (var i = 1; i <= SettlementRuns.FailedRunsToStop; i++)
        {
            setup.Money.Next(MoneyScript.Refused);
            await PassAsync(setup);
            var pool = await PoolAsync(setup);
            Assert.Equal((25m, 0m, i), (pool.Available, pool.Reserved, pool.FailedRuns));
            if (i < SettlementRuns.FailedRunsToStop)
            {
                Assert.NotNull(pool.PlanAfter);
                await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"PlanAfter\" = now() - interval '1 second'");
            }
            else
            {
                Assert.Null(pool.PlanAfter);
                Assert.StartsWith("3 sales in a row failed.", pool.PlanNote);
            }
        }
        var runs = await RunsAsync();
        Assert.Equal(3, runs.Count);
        Assert.All(runs, r => Assert.Equal(SettlementRunState.Failed, r.State));
        await PassAsync(setup);
        Assert.Equal(3, (await RunsAsync()).Count);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_transfer_back_that_keeps_failing_is_tried_after_each_wait_and_then_needs_a_person()
    {
        var setup = await SetupAsync(tradingWallet: true);
        await PaidAsync(setup, "dep-1", 30m);
        // The transfer to trading and the sale go through; every transfer back is refused.
        setup.Money.Next(new MoneyScript()).Next(new MoneyScript());
        for (var i = 0; i <= SettlementRuns.TransferBackWaits.Length; i++)
            setup.Money.Next(MoneyScript.Refused);

        await PassAsync(setup);
        for (var i = 0; i < SettlementRuns.TransferBackWaits.Length; i++)
        {
            var waiting = (await StepsAsync((await RunsAsync()).Single().Id))[^1];
            Assert.Equal((SettlementStepKind.TransferToFunding, SettlementStepState.Planned), (waiting.Kind, waiting.State));
            Assert.Equal(waiting.CreatedAt + SettlementRuns.TransferBackWaits[i], waiting.NextLookupAt);
            // Not before its time.
            await PassAsync(setup);
            Assert.Equal(SettlementStepState.Planned, (await StepsAsync(waiting.RunId))[^1].State);
            await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"NextLookupAt\" = now() - interval '1 second' WHERE \"Id\" = '{waiting.Id}'");
            await PassAsync(setup);
        }

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunState.NeedsPerson, string.Format(SettlementRuns.TransferBackFailedText, 4)), (run.State, run.Reason));
        Assert.Null(run.FinishedAt);
        var backs = (await StepsAsync(run.Id)).Where(s => s.Kind == SettlementStepKind.TransferToFunding).ToList();
        Assert.Equal(4, backs.Count);
        Assert.All(backs, s => Assert.Equal(SettlementStepState.Refused, s.State));
        // The sale is booked: the proceeds count, though they are still in the trading wallet.
        Assert.Equal(30m, (await PoolAsync(setup, "USDC")).Available);
        Assert.Equal(30m, setup.Money.Balance("USDC", WalletKind.Trading));
        await AssertInvariantsAsync();

        // Another pass leaves it as it is.
        await PassAsync(setup);
        Assert.Equal(4, (await StepsAsync(run.Id)).Count(s => s.Kind == SettlementStepKind.TransferToFunding));
    }

    // ---- Ready runs, leases and processes -------------------------------------------------------

    [Fact]
    public async Task A_ready_run_is_cancelled_when_settlement_was_switched_off_before_it_started()
    {
        var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        var pool = await PoolAsync(setup);
        var runId = (await setup.Planner.PlanAsync(pool.Id)).RunId!;
        pool = await PoolAsync(setup);
        Assert.Equal((0m, 25m), (pool.Available, pool.Reserved));
        Assert.Equal(SettlementRunState.Ready, (await RunsAsync()).Single().State);

        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"StoreSettings\" SET \"Settings\" = jsonb_set(\"Settings\", '{{Settlement,Enabled}}', 'false')");
        Assert.True(await setup.Requests.TakeRunAsync(runId));
        await SyncAsync(setup.Host);
        await setup.Runs.ProcessAsync(runId);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunState.Cancelled, SettlementPlanner.SwitchedOffText), (run.State, run.Reason));
        Assert.Empty(await StepsAsync(runId));
        pool = await PoolAsync(setup);
        Assert.Equal((25m, 0m), (pool.Available, pool.Reserved));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_run_another_process_holds_is_left_alone_until_its_lease_runs_out()
    {
        var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        var runId = (await setup.Planner.PlanAsync((await PoolAsync(setup)).Id)).RunId!;
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"SettlementRuns\" SET \"LeaseOwner\" = 'p-other', \"LeaseUntil\" = now() + interval '1 minute' WHERE \"Id\" = '{runId}'");

        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Ready, (await RunsAsync()).Single().State);

        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementRuns\" SET \"LeaseUntil\" = now() - interval '1 second' WHERE \"Id\" = '{runId}'");
        await PassAsync(setup);
        Assert.Equal(SettlementRunState.Done, (await RunsAsync()).Single().State);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_run_whose_hold_is_taken_waits_and_says_why()
    {
        var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        var runId = (await setup.Planner.PlanAsync((await PoolAsync(setup)).Id)).RunId!;
        var hold = (await RunsAsync()).Single().HoldKey;
        await database.ExecuteAsync(
            $"INSERT INTO \"{S}\".\"ExchangeAccountLimits\" (\"HoldKey\", \"HeldBy\", \"HeldSince\", \"Backoff\") VALUES ('{hold}', 'run:someone-else', now(), interval '0') " +
            $"ON CONFLICT (\"HoldKey\") DO UPDATE SET \"HeldBy\" = 'run:someone-else', \"HeldSince\" = now()");

        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunState.Ready, SettlementRuns.WaitsForHoldText), (run.State, run.Reason));
        Assert.Empty(setup.Money.Calls);
    }

    [Fact]
    public async Task Two_processes_plan_the_same_pool_once()
    {
        var setup = await SetupAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(setup, "dep-1", 25m);
        var poolId = (await PoolAsync(setup)).Id;
        var other = setup.Host.Fork();

        var outcomes = await Task.WhenAll(setup.Planner.PlanAsync(poolId), other.Get<SettlementPlanner>().PlanAsync(poolId));

        Assert.Single(outcomes, o => o.RunId is not null);
        var run = Assert.Single(await RunsAsync());
        var pool = await PoolAsync(setup);
        Assert.Equal((0m, 25m, 25m), (pool.Available, pool.Reserved, run.ReservedAmount));
        await AssertInvariantsAsync();
    }
}
