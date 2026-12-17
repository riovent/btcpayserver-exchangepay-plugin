using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What an exchange or one account has of its own for selling and for transfers, where money moves: the
/// planner, a run that is about to start, the request that is about to be sent and the booking of a sale
/// all go by the value that holds for the run's account. An account's own value comes before its
/// exchange's, and that before the store's. Every scenario runs against pretend exchanges, and the
/// ledger's two rules hold after each.
/// </summary>
public sealed class OwnSettlementSettingsTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-own-money";
    private const string User = "user-1";
    private const string S = ExchangePayConstants.DatabaseSchema;

    /// <summary>The public prices the guard reads: a queue of bids, then the last one, and the other exchanges' bids.</summary>
    private sealed class Prices : ISettlementPrices
    {
        private readonly Queue<decimal?> _bids = new();
        private decimal? _last = 1m;

        public List<decimal> Others { get; } = [];
        public int BidCalls;

        /// <summary>Awaited at each read of the bid, with the number of the read: a test changes something between two checks.</summary>
        public Func<int, Task>? OnBid { get; set; }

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

        public async Task<decimal?> BidAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref BidCalls);
            if (OnBid is { } hook)
                await hook(call);
            lock (_bids)
                return _bids.TryDequeue(out var next) ? _last = next : _last;
        }

        public Task<IReadOnlyList<decimal>> OtherBidsAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<decimal>>(Others.ToArray());
    }

    private sealed record World(TestHost Host, Prices Prices)
    {
        public SettlementWorker Worker => Host.Get<SettlementWorker>();
        public SettlementPlanner Planner => Host.Get<SettlementPlanner>();
        public SettlementRuns Runs => Host.Get<SettlementRuns>();
        public MoneyRequests Requests => Host.Get<MoneyRequests>();
    }

    /// <summary>A store with no accounts and no settings yet. The test's clock reads what the database's reads.</summary>
    private async Task<World> WorldAsync()
    {
        var prices = new Prices();
        var host = await TestHost.CreateAsync(database, configure: services => services.AddSingleton<ISettlementPrices>(prices));
        await SyncAsync(host);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        return new World(host, prices);
    }

    /// <summary>A receiving account that may sell: it takes USDT on tron and its desk sells at 1.</summary>
    private async Task<TestAccount> SellerAsync(World world, string exchange = "binance", string uid = "100")
    {
        var account = await world.Host.AddAccountAsync(Store, exchange, uid, fake =>
        {
            fake.Offer("USDT", "tron", "TRX");
            fake.SupportsTrading = true;
            fake.Permissions = new() { CanRead = true, CanTrade = true, IpRestricted = true };
        });
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayTrade\" = true WHERE \"Id\" = '{account.Id}'");
        account.Exchange.Money.Database = database;
        account.Exchange.Money.Price = 1m;
        return account;
    }

    /// <summary>A receiving account that may withdraw USDT over tron for a fee of 1 and over ethereum for 3, and may not sell.</summary>
    private async Task<TestAccount> SenderAsync(World world, string exchange = "okx", string uid = "200", Action<FakeExchange>? source = null)
    {
        var account = await world.Host.AddAccountAsync(Store, exchange, uid, fake =>
        {
            fake.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2);
            fake.Offer("USDT", "ethereum", "ETH", withdrawFee: 3m, withdrawMin: 10m, withdrawPrecision: 2);
            fake.SupportsWithdrawal = true;
            fake.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = true, IpRestricted = true };
            source?.Invoke(fake);
        });
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayWithdraw\" = true WHERE \"Id\" = '{account.Id}'");
        account.Exchange.Money.Database = database;
        return account;
    }

    /// <summary>The store's main account, which takes USDT over tron and ethereum.</summary>
    private static Task<TestAccount> MainAsync(World world, string exchange = "binance") =>
        world.Host.AddAccountAsync(Store, exchange, "900", role: Data.AccountRole.Main, configure: fake =>
        {
            fake.Offer("USDT", "tron", "TRX", minDeposit: 1m);
            fake.Offer("USDT", "ethereum", "ETH", minDeposit: 1m);
            fake.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = false, IpRestricted = true };
        });

    /// <summary>The store's own settlement settings: it sells for USDC unless <paramref name="change"/> says otherwise.</summary>
    private async Task SettleAsync(World world, Action<SettlementSettings>? change = null)
    {
        await SyncAsync(world.Host);
        var settings = new SettlementSettings { Enabled = true, Convert = true, TargetAsset = "USDC" };
        change?.Invoke(settings);
        Assert.Empty(await world.Host.Get<SettlementLedger>().SaveSettingsAsync(Store, settings, User));
        world.Host.Advance(TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// A store that sends USDT to its main account without asking anybody: a receiving account at OKX and
    /// a main account at Binance. A fee may be half of what is sent, so that small pools go too.
    /// </summary>
    private async Task<(World World, TestAccount Account, TestAccount Main)> ForwardingAsync(Action<SettlementSettings>? change = null,
        Action<FakeExchange>? source = null)
    {
        var world = await WorldAsync();
        var account = await SenderAsync(world, source: source);
        var main = await MainAsync(world);
        await SettleAsync(world, s =>
        {
            s.Convert = false;
            s.Forward = true;
            s.MainAccountId = main.Id;
            s.TargetAsset = "USDT";
            s.ForwardMaxFeePercent = 50m;
            s.ForwardAddressConfirmation = AddressConfirmation.Automatic;
            change?.Invoke(s);
        });
        return (world, account, main);
    }

    /// <summary>A value of its own for an exchange (by its id) or for one account (by the account's id).</summary>
    private static async Task OwnAsync(World world, SettingLayer layer, string id, string key, string value) =>
        Assert.Empty(await world.Host.Settings.ChangeOverridesAsync(Store, own => own.Set(layer, id, key, value)));

    private static Task ExchangeHasAsync(World world, string exchange, string key, string? value) =>
        value is null ? Task.CompletedTask : OwnAsync(world, SettingLayer.Exchange, exchange, key, value);

    private static Task AccountHasAsync(World world, TestAccount account, string key, string? value) =>
        value is null ? Task.CompletedTask : OwnAsync(world, SettingLayer.Account, account.Id, key, value);

    private async Task SyncAsync(TestHost host) =>
        host.Time.Now = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    private Task<DateTimeOffset> DbNowAsync() =>
        database.ScalarAsync<DateTime>("SELECT now()").ContinueWith(t => new DateTimeOffset(DateTime.SpecifyKind(t.Result, DateTimeKind.Utc)));

    /// <summary>A deposit read on the account and credited to an invoice by a person: the ledger counts it.</summary>
    private static async Task PaidAsync(World world, TestAccount account, string id, decimal amount)
    {
        var host = world.Host;
        var invoiceId = "inv-" + id;
        host.OpenInvoice(Store, invoiceId);
        account.Exchange.Put(host.Deposit(id, amount));
        await host.Reader.ReadAsync(new HistoryRead(account.AccountKey, host.Now.AddHours(-1), host.Now, ["USDT"]));
        var row = await host.DepositAsync(id);
        var result = await host.DepositDecisions.AssignDepositAsync(Store, row.Id, invoiceId);
        Assert.True(result.Ok, result.Error);
        account.Exchange.Money.SetBalance("USDT", account.Exchange.Money.Balance("USDT") + amount);
    }

    private async Task PassAsync(World world, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            await SyncAsync(world.Host);
            // The arrivals are read at most every two minutes; a test does not wait for them.
            world.Host.Get<SettlementArrivals>().ReadAgain();
            await world.Worker.PassAsync();
        }
    }

    private async Task<SettlementPoolData> PoolAsync(TestAccount account, string asset = "USDT")
    {
        await using var db = database.CreateContext();
        return await db.SettlementPools.AsNoTracking().SingleAsync(p => p.StoreId == Store && p.AccountKey == account.AccountKey && p.Asset == asset);
    }

    private async Task<List<SettlementRunData>> RunsAsync(TestAccount? account = null)
    {
        await using var db = database.CreateContext();
        var key = account?.AccountKey;
        return await db.SettlementRuns.AsNoTracking().Where(r => key == null || r.AccountKey == key).OrderBy(r => r.CreatedAt).ToListAsync();
    }

    private async Task<List<SettlementStepData>> StepsAsync(string runId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementSteps.AsNoTracking().Where(s => s.RunId == runId).OrderBy(s => s.Seq).ToListAsync();
    }

    private async Task<List<SettlementPauseData>> PausesAsync()
    {
        await using var db = database.CreateContext();
        return await db.SettlementPauses.AsNoTracking().Where(p => p.LiftedAt == null).ToListAsync();
    }

    private static List<FakeMoneyRequest> Withdrawals(TestAccount account) =>
        account.Exchange.Money.Requests.Where(r => r.Kind == "withdraw").ToList();

    /// <summary>The ledger's two rules, and no finished run that still holds a reservation.</summary>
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

    private static decimal Number(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private static decimal[] Numbers(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Number).ToArray();

    private static SettingLayer LayerOf(string name) => Enum.Parse<SettingLayer>(name);

    // ---- Selling: the switch --------------------------------------------------------------------

    [Theory]
    // The store's own switch, with nothing set anywhere else.
    [InlineData(true, null, null, null)]
    [InlineData(false, null, null, "Store")]
    // One value of its own.
    [InlineData(true, "false", null, "Exchange")]
    [InlineData(true, null, "false", "Account")]
    [InlineData(false, "true", null, null)]
    [InlineData(false, null, "true", null)]
    [InlineData(false, "false", null, "Exchange")]
    [InlineData(false, null, "false", "Account")]
    // Both: the account's own value comes before its exchange's.
    [InlineData(true, "false", "true", null)]
    [InlineData(false, "false", "true", null)]
    [InlineData(true, "true", "false", "Account")]
    [InlineData(false, "true", "false", "Account")]
    [InlineData(true, "true", "true", null)]
    [InlineData(true, "false", "false", "Account")]
    [InlineData(false, "false", "false", "Account")]
    public async Task Whether_an_account_sells_is_said_by_its_own_switch_then_its_exchange_s_then_the_store_s(bool store, string? exchange,
        string? account, string? offBy)
    {
        var world = await WorldAsync();
        var seller = await SellerAsync(world);
        await SettleAsync(world, s => s.Convert = store);
        await ExchangeHasAsync(world, "binance", SettingCatalog.Convert, exchange);
        await AccountHasAsync(world, seller, SettingCatalog.Convert, account);
        await PaidAsync(world, seller, "dep-1", 25m);

        await PassAsync(world);

        var pool = await PoolAsync(seller);
        if (offBy is null)
        {
            var run = Assert.Single(await RunsAsync());
            Assert.Equal((SettlementRunKind.Convert, SettlementRunState.Done, "USDC", 25m), (run.Kind, run.State, run.TargetAsset, run.Amount));
            Assert.Equal(0m, pool.Available);
            Assert.Equal(25m, (await PoolAsync(seller, "USDC")).Available);
        }
        else
        {
            Assert.Empty(await RunsAsync());
            // The note says whose switch it is, so that a person looks in the right place.
            Assert.Equal((25m, 0m, $"{SettlementPlanner.KeptText} {SettlementPlanner.ConversionOffText(LayerOf(offBy))}"),
                (pool.Available, pool.Reserved, pool.PlanNote));
            Assert.Null(pool.PlanAfter);
            Assert.Empty(seller.Exchange.Money.Requests);
        }
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task An_exchange_s_own_switch_holds_for_its_accounts_and_for_no_other_exchange_s()
    {
        var world = await WorldAsync();
        world.Prices.Always(1m);
        var first = await SellerAsync(world, "binance", "401");
        var second = await SellerAsync(world, "binance", "402");
        var elsewhere = await SellerAsync(world, "okx", "403");
        await SettleAsync(world, s => s.Convert = false);
        await OwnAsync(world, SettingLayer.Exchange, "binance", SettingCatalog.Convert, "true");
        await OwnAsync(world, SettingLayer.Account, second.Id, SettingCatalog.Convert, "false");
        await PaidAsync(world, first, "dep-1", 25m);
        await PaidAsync(world, second, "dep-2", 25m);
        await PaidAsync(world, elsewhere, "dep-3", 25m);

        await PassAsync(world);

        // Only the Binance account without a value of its own sells.
        var run = Assert.Single(await RunsAsync());
        Assert.Equal((first.AccountKey, SettlementRunState.Done, 25m), (run.AccountKey, run.State, run.Amount));
        Assert.Equal($"{SettlementPlanner.KeptText} {SettlementPlanner.ConversionOffText(SettingLayer.Account)}", (await PoolAsync(second)).PlanNote);
        Assert.Equal($"{SettlementPlanner.KeptText} {SettlementPlanner.ConversionOffText(SettingLayer.Store)}", (await PoolAsync(elsewhere)).PlanNote);
        Assert.Empty(second.Exchange.Money.Requests);
        Assert.Empty(elsewhere.Exchange.Money.Requests);
        await AssertInvariantsAsync();

        // Taking the account's own value away leaves it with its exchange's: it sells at the next plan.
        Assert.Empty(await world.Host.Settings.ChangeOverridesAsync(Store, own => own.Clear(SettingLayer.Account, second.Id)));
        await world.Host.Get<SettlementLedger>().PlanStoreNowAsync(Store);
        await PassAsync(world);
        var runs = await RunsAsync();
        Assert.Equal(2, runs.Count);
        Assert.Equal((second.AccountKey, SettlementRunState.Done), (runs[1].AccountKey, runs[1].State));
        Assert.Empty(elsewhere.Exchange.Money.Requests);
        await AssertInvariantsAsync();
    }

    // ---- Selling: the asset sold for ------------------------------------------------------------

    [Fact]
    public async Task What_an_account_sells_for_is_its_own_choice_then_its_exchange_s_then_the_store_s()
    {
        var world = await WorldAsync();
        world.Prices.Always(1m);
        var store = await SellerAsync(world, "binance", "501");
        var exchange = await SellerAsync(world, "okx", "502");
        var own = await SellerAsync(world, "okx", "503");
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"SettlementTarget\" = 'FDUSD' WHERE \"Id\" = '{own.Id}'");
        await SettleAsync(world);
        await OwnAsync(world, SettingLayer.Exchange, "okx", SettingCatalog.TargetAsset, "DAI");
        await PaidAsync(world, store, "dep-1", 25m);
        await PaidAsync(world, exchange, "dep-2", 25m);
        await PaidAsync(world, own, "dep-3", 25m);

        await PassAsync(world);

        Assert.Equal(("USDC", SettlementRunState.Done), ((await RunsAsync(store)).Single().TargetAsset, (await RunsAsync(store)).Single().State));
        Assert.Equal(("DAI", SettlementRunState.Done), ((await RunsAsync(exchange)).Single().TargetAsset, (await RunsAsync(exchange)).Single().State));
        Assert.Equal(("FDUSD", SettlementRunState.Done), ((await RunsAsync(own)).Single().TargetAsset, (await RunsAsync(own)).Single().State));
        Assert.Equal(25m, (await PoolAsync(store, "USDC")).Available);
        Assert.Equal(25m, (await PoolAsync(exchange, "DAI")).Available);
        Assert.Equal(25m, (await PoolAsync(own, "FDUSD")).Available);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task An_exchange_whose_own_asset_to_sell_for_is_the_one_received_keeps_what_its_accounts_received()
    {
        var world = await WorldAsync();
        world.Prices.Always(1m);
        var keeps = await SellerAsync(world, "okx", "511");
        var sells = await SellerAsync(world, "binance", "512");
        await SettleAsync(world);
        await OwnAsync(world, SettingLayer.Exchange, "okx", SettingCatalog.TargetAsset, "USDT");
        await PaidAsync(world, keeps, "dep-1", 25m);
        await PaidAsync(world, sells, "dep-2", 25m);

        await PassAsync(world);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal(sells.AccountKey, run.AccountKey);
        var pool = await PoolAsync(keeps);
        Assert.Equal((25m, SettlementPlanner.KeptText), (pool.Available, pool.PlanNote));
        Assert.Empty(keeps.Exchange.Money.Requests);
        await AssertInvariantsAsync();
    }

    // ---- Selling: a run that was planned before a value changed ---------------------------------

    [Theory]
    [InlineData(SettingLayer.Account, SettingCatalog.Convert, "false", "Conversion is switched off for this account, in its own settings.")]
    [InlineData(SettingLayer.Exchange, SettingCatalog.Convert, "false", "Conversion is switched off for this exchange, in its own settings.")]
    [InlineData(SettingLayer.Exchange, SettingCatalog.TargetAsset, "DAI", "The asset this account sells for has changed.")]
    public async Task A_planned_sale_is_cancelled_when_a_value_of_its_account_or_exchange_no_longer_allows_it(SettingLayer layer, string key,
        string value, string reason)
    {
        var world = await WorldAsync();
        var seller = await SellerAsync(world);
        await SettleAsync(world, s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(world, seller, "dep-1", 25m);
        var pool = await PoolAsync(seller);
        var runId = (await world.Planner.PlanAsync(pool.Id)).RunId!;
        Assert.Equal(SettlementRunState.Ready, (await RunsAsync()).Single().State);

        await OwnAsync(world, layer, layer == SettingLayer.Account ? seller.Id : "binance", key, value);
        Assert.True(await world.Requests.TakeRunAsync(runId));
        await SyncAsync(world.Host);
        await world.Runs.ProcessAsync(runId);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunState.Cancelled, reason), (run.State, run.Reason));
        Assert.Empty(await StepsAsync(runId));
        Assert.Empty(seller.Exchange.Money.Requests);
        pool = await PoolAsync(seller);
        Assert.Equal((25m, 0m), (pool.Available, pool.Reserved));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_sale_is_not_sent_when_its_account_s_own_switch_went_off_between_the_last_price_and_the_request()
    {
        var world = await WorldAsync();
        var seller = await SellerAsync(world);
        await SettleAsync(world);
        await PaidAsync(world, seller, "dep-1", 25m);
        // The first read of the price plans the sale; the second is the last check before the request. The
        // value is saved while that check runs, after the run was found allowed to start.
        world.Prices.OnBid = async call =>
        {
            if (call == 2)
                await OwnAsync(world, SettingLayer.Account, seller.Id, SettingCatalog.Convert, "false");
        };

        await PassAsync(world);

        Assert.Equal(2, world.Prices.BidCalls);
        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal((SettlementStepState.Cancelled, SettlementPlanner.ConversionOffText(SettingLayer.Account)), (step.State, step.Error));
        Assert.Equal(SettlementRunState.Cancelled, run.State);
        Assert.Empty(seller.Exchange.Money.Requests);
        var pool = await PoolAsync(seller);
        Assert.Equal((25m, 0m), (pool.Available, pool.Reserved));
        await AssertInvariantsAsync();
    }

    // ---- Selling: the smallest and the largest sale ---------------------------------------------

    [Theory]
    [InlineData("100", null, null, "Settings")]
    [InlineData("0", "100", null, "this exchange's own settings")]
    [InlineData("0", null, "100", "this account's own settings")]
    [InlineData("100", "0", null, null)]
    [InlineData("100", null, "0", null)]
    [InlineData("0", "100", "10", null)]
    [InlineData("0", "10", "100", "this account's own settings")]
    [InlineData("100", "10", "200", "this account's own settings")]
    public async Task The_smallest_sale_is_the_account_s_own_then_its_exchange_s_then_the_store_s_and_the_note_names_where_it_is_set(string store,
        string? exchange, string? account, string? keptBy)
    {
        var world = await WorldAsync();
        var seller = await SellerAsync(world);
        await SettleAsync(world, s => s.MinSaleValue = Number(store));
        await ExchangeHasAsync(world, "binance", SettingCatalog.MinSaleValue, exchange);
        await AccountHasAsync(world, seller, SettingCatalog.MinSaleValue, account);
        await PaidAsync(world, seller, "dep-1", 25m);

        await PassAsync(world);

        var pool = await PoolAsync(seller);
        if (keptBy is null)
        {
            var run = Assert.Single(await RunsAsync());
            Assert.Equal((SettlementRunState.Done, 25m), (run.State, run.Amount));
        }
        else
        {
            Assert.Empty(await RunsAsync());
            var smallest = account ?? exchange ?? store;
            Assert.Equal((25m, string.Format(SettlementPlanner.BelowOwnMinimumText, $"{smallest} USDC", keptBy)), (pool.Available, pool.PlanNote));
            Assert.Null(pool.PlanAfter);
        }
        await AssertInvariantsAsync();
    }

    [Theory]
    [InlineData("10", null, null, "10,10,5")]
    [InlineData("1000", null, "10", "10,10,5")]
    [InlineData("1000", "20", null, "20,5")]
    [InlineData("10", null, "20", "20,5")]
    [InlineData("10", "20", null, "20,5")]
    [InlineData("10", "20", "5", "5,5,5,5,5")]
    [InlineData("10", "5", "20", "20,5")]
    public async Task The_largest_sale_is_the_account_s_own_then_its_exchange_s_then_the_store_s(string store, string? exchange, string? account,
        string sold)
    {
        var world = await WorldAsync();
        world.Prices.Always(1m);
        var seller = await SellerAsync(world);
        await SettleAsync(world, s => s.MaxSaleValue = Number(store));
        await ExchangeHasAsync(world, "binance", SettingCatalog.MaxSaleValue, exchange);
        await AccountHasAsync(world, seller, SettingCatalog.MaxSaleValue, account);
        await PaidAsync(world, seller, "dep-1", 25m);

        // A pool that still holds something after a sale is due again at once: one sale a pass.
        await PassAsync(world, 6);

        var runs = await RunsAsync();
        Assert.All(runs, r => Assert.Equal(SettlementRunState.Done, r.State));
        Assert.Equal(Numbers(sold), runs.Select(r => r.Amount).ToArray());
        Assert.Equal(0m, (await PoolAsync(seller)).Available);
        Assert.Equal(25m, (await PoolAsync(seller, "USDC")).Available);
        await AssertInvariantsAsync();
    }

    // ---- Selling: an account's own total in 24 hours --------------------------------------------

    [Fact]
    public async Task An_account_s_own_total_in_24_hours_stops_its_sales_and_leaves_the_other_accounts_alone()
    {
        var world = await WorldAsync();
        world.Prices.Always(1m);
        var limited = await SellerAsync(world, "binance", "601");
        var free = await SellerAsync(world, "binance", "602");
        await SettleAsync(world, s => s.MaxSaleValue = 10m);
        await OwnAsync(world, SettingLayer.Account, limited.Id, SettingCatalog.OwnSaleValuePerDay, "15");
        await PaidAsync(world, limited, "dep-1", 25m);
        await PaidAsync(world, free, "dep-2", 25m);

        await PassAsync(world, 4);

        var limitedRuns = (await RunsAsync(limited)).Select(r => r.Amount).ToArray();
        var freeRuns = (await RunsAsync(free)).Select(r => r.Amount).ToArray();
        Assert.Equal(new[] { 10m, 5m }, limitedRuns);
        Assert.Equal(new[] { 10m, 10m, 5m }, freeRuns);
        var pool = await PoolAsync(limited);
        Assert.Equal((10m, "The largest total of this account's own sales in 24 hours, set in this account's own settings, is reached."),
            (pool.Available, pool.PlanNote));
        // The limit passes with time: the pool is looked at again in a quarter of an hour.
        Assert.InRange(pool.PlanAfter!.Value - await DbNowAsync(), TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
        Assert.Equal(0m, (await PoolAsync(free)).Available);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task An_exchange_s_own_total_in_24_hours_limits_each_of_its_accounts_by_itself_unless_an_account_has_its_own()
    {
        var world = await WorldAsync();
        world.Prices.Always(1m);
        var first = await SellerAsync(world, "okx", "611");
        var second = await SellerAsync(world, "okx", "612");
        var wider = await SellerAsync(world, "okx", "613");
        var elsewhere = await SellerAsync(world, "binance", "614");
        await SettleAsync(world, s => s.MaxSaleValue = 10m);
        await OwnAsync(world, SettingLayer.Exchange, "okx", SettingCatalog.OwnSaleValuePerDay, "15");
        await OwnAsync(world, SettingLayer.Account, wider.Id, SettingCatalog.OwnSaleValuePerDay, "30");
        await PaidAsync(world, first, "dep-1", 25m);
        await PaidAsync(world, second, "dep-2", 25m);
        await PaidAsync(world, wider, "dep-3", 25m);
        await PaidAsync(world, elsewhere, "dep-4", 25m);

        await PassAsync(world, 4);

        const string note = "The largest total of this account's own sales in 24 hours, set in this exchange's own settings, is reached.";
        foreach (var account in new[] { first, second })
        {
            var sold = (await RunsAsync(account)).Select(r => r.Amount).ToArray();
            Assert.Equal(new[] { 10m, 5m }, sold);
            var pool = await PoolAsync(account);
            Assert.Equal((10m, note), (pool.Available, pool.PlanNote));
        }
        // What one account of the exchange sold does not count against another's 15.
        foreach (var account in new[] { wider, elsewhere })
        {
            var sold = (await RunsAsync(account)).Select(r => r.Amount).ToArray();
            Assert.Equal(new[] { 10m, 10m, 5m }, sold);
            Assert.Equal(0m, (await PoolAsync(account)).Available);
        }
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task The_store_s_total_in_24_hours_holds_as_well_and_the_note_names_the_limit_that_was_reached()
    {
        var world = await WorldAsync();
        world.Prices.Always(1m);
        var seller = await SellerAsync(world);
        await SettleAsync(world, s =>
        {
            s.MaxSaleValue = 10m;
            s.MaxSaleValuePerDay = 12m;
        });
        await OwnAsync(world, SettingLayer.Account, seller.Id, SettingCatalog.OwnSaleValuePerDay, "15");
        await PaidAsync(world, seller, "dep-1", 25m);

        await PassAsync(world, 4);

        var sold = (await RunsAsync()).Select(r => r.Amount).ToArray();
        Assert.Equal(new[] { 10m, 2m }, sold);
        var pool = await PoolAsync(seller);
        // The account could still sell 3 of its own 15; it is the store's 12 that is used up.
        Assert.Equal((13m, SettlementPlanner.DailyLimitText), (pool.Available, pool.PlanNote));
        await AssertInvariantsAsync();
    }

    [Theory]
    // No largest sale of its own: one sale is never more than the account's own total in 24 hours.
    [InlineData(null, "8", "8")]
    // A largest sale above the own total is cut to it.
    [InlineData("20", "15", "15")]
    // One below it is used as it is.
    [InlineData("6", "15", "6,6,3")]
    public async Task One_sale_is_never_more_than_the_account_s_own_total_in_24_hours(string? largest, string perDay, string sold)
    {
        var world = await WorldAsync();
        world.Prices.Always(1m);
        var seller = await SellerAsync(world);
        await SettleAsync(world);
        await AccountHasAsync(world, seller, SettingCatalog.MaxSaleValue, largest);
        await AccountHasAsync(world, seller, SettingCatalog.OwnSaleValuePerDay, perDay);
        await PaidAsync(world, seller, "dep-1", 25m);

        await PassAsync(world, 5);

        var amounts = (await RunsAsync()).Select(r => r.Amount).ToArray();
        Assert.Equal(Numbers(sold), amounts);
        var pool = await PoolAsync(seller);
        Assert.Equal((25m - Number(perDay), "The largest total of this account's own sales in 24 hours, set in this account's own settings, is reached."),
            (pool.Available, pool.PlanNote));
        await AssertInvariantsAsync();
    }

    // ---- Selling: the price gap, at each of its three checks -------------------------------------

    [Fact]
    public async Task The_price_gap_to_the_other_exchanges_is_judged_by_the_account_s_own_value()
    {
        var world = await WorldAsync();
        world.Prices.Always(1m);
        world.Prices.Others.AddRange([1.05m, 1.06m]);
        var strict = await SellerAsync(world, "binance", "701");
        var wide = await SellerAsync(world, "binance", "702");
        await SettleAsync(world);
        await OwnAsync(world, SettingLayer.Account, wide.Id, SettingCatalog.MaxPriceGapPercent, "10");
        await PaidAsync(world, strict, "dep-1", 25m);
        await PaidAsync(world, wide, "dep-2", 25m);

        await PassAsync(world);

        // The bid is almost five percent below the middle of the three: too far for the store's two percent.
        var run = Assert.Single(await RunsAsync());
        Assert.Equal((wide.AccountKey, SettlementRunState.Done), (run.AccountKey, run.State));
        var pool = await PoolAsync(strict);
        Assert.Equal((25m, SettlementPlanner.PriceFarText), (pool.Available, pool.PlanNote));
        await AssertInvariantsAsync();
    }

    [Theory]
    // The store allows a fall of 15 percent, the account one of 1: a fall of 2 cancels the sale.
    [InlineData("15", "Account", "1", "0.98", "1")]
    // The store allows 2, the account 15: a fall of 10 is sold.
    [InlineData("2", "Account", "15", "0.9", null)]
    // The same from the exchange's own value.
    [InlineData("15", "Exchange", "1", "0.98", "1")]
    [InlineData("2", "Exchange", "15", "0.9", null)]
    public async Task A_price_that_fell_after_planning_is_judged_by_the_value_that_holds_for_the_account(string store, string layer, string own,
        string secondBid, string? cancelledAtGap)
    {
        var world = await WorldAsync();
        var seller = await SellerAsync(world);
        await SettleAsync(world, s => s.MaxPriceGapPercent = Number(store));
        await OwnAsync(world, LayerOf(layer), layer == "Account" ? seller.Id : "binance", SettingCatalog.MaxPriceGapPercent, own);
        await PaidAsync(world, seller, "dep-1", 25m);
        world.Prices.Then(1m, Number(secondBid));
        // The desk sells at the price that was read last, so that the booking finds nothing to object to.
        seller.Exchange.Money.Price = Number(secondBid);

        await PassAsync(world);

        var run = Assert.Single(await RunsAsync());
        var pool = await PoolAsync(seller);
        if (cancelledAtGap is null)
        {
            Assert.Equal(SettlementRunState.Done, run.State);
            Assert.Equal(0m, pool.Available);
            Assert.Empty(await PausesAsync());
        }
        else
        {
            Assert.Equal((SettlementRunState.Cancelled, string.Format(SettlementRuns.PriceFellText, 1m, Number(secondBid), Number(cancelledAtGap))),
                (run.State, run.Reason));
            Assert.Empty(seller.Exchange.Money.Requests);
            Assert.Equal((25m, 0m), (pool.Available, pool.Reserved));
        }
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_sale_at_a_much_worse_price_than_was_read_pauses_only_the_account_whose_own_gap_it_is_outside_of()
    {
        var world = await WorldAsync();
        world.Prices.Always(1m);
        var strict = await SellerAsync(world, "binance", "711");
        var wide = await SellerAsync(world, "binance", "712");
        // Both desks give ten percent less than the price that was read.
        strict.Exchange.Money.Price = 0.9m;
        wide.Exchange.Money.Price = 0.9m;
        await SettleAsync(world);
        await OwnAsync(world, SettingLayer.Account, wide.Id, SettingCatalog.MaxPriceGapPercent, "15");
        await PaidAsync(world, strict, "dep-1", 20m);
        await PaidAsync(world, wide, "dep-2", 20m);

        await PassAsync(world);

        Assert.All(await RunsAsync(), r => Assert.Equal(SettlementRunState.Done, r.State));
        Assert.Equal(18m, (await PoolAsync(strict, "USDC")).Available);
        Assert.Equal(18m, (await PoolAsync(wide, "USDC")).Available);
        var pause = Assert.Single(await PausesAsync());
        Assert.Equal((SettlementPauseData.AccountScope(strict.AccountKey), SettlementPauseReason.PriceFarOff), (pause.Scope, pause.Reason));
        await AssertInvariantsAsync();
    }

    // ---- Transfers: the switch ------------------------------------------------------------------

    [Theory]
    [InlineData(true, null, null, null)]
    // The store never asked for transfers: the pool stays, and no reason is needed.
    [InlineData(false, null, null, "")]
    [InlineData(true, "false", null, "Exchange")]
    [InlineData(true, null, "false", "Account")]
    [InlineData(false, "true", null, null)]
    [InlineData(false, null, "true", null)]
    [InlineData(true, "false", "true", null)]
    [InlineData(false, "true", "false", "Account")]
    [InlineData(false, "false", null, "Exchange")]
    [InlineData(true, "true", "false", "Account")]
    [InlineData(false, "false", "true", null)]
    public async Task Whether_an_account_sends_to_the_main_account_is_said_by_its_own_switch_then_its_exchange_s_then_the_store_s(bool store,
        string? exchange, string? account, string? offBy)
    {
        var (world, sender, _) = await ForwardingAsync(s => s.Forward = store);
        await ExchangeHasAsync(world, "okx", SettingCatalog.Forward, exchange);
        await AccountHasAsync(world, sender, SettingCatalog.Forward, account);
        await PaidAsync(world, sender, "dep-1", 100m);

        await PassAsync(world);

        var pool = await PoolAsync(sender);
        if (offBy is null)
        {
            var run = Assert.Single(await RunsAsync());
            Assert.Equal((SettlementRunKind.Forward, 99m, 100m), (run.Kind, run.Amount, run.ReservedAmount));
            Assert.Single(Withdrawals(sender));
        }
        else
        {
            Assert.Empty(await RunsAsync());
            Assert.Empty(Withdrawals(sender));
            var note = offBy.Length == 0
                ? SettlementPlanner.KeptText
                : $"{SettlementPlanner.KeptText} {SettlementForwarding.ForwardingOffText(LayerOf(offBy))}";
            Assert.Equal((100m, 0m, note), (pool.Available, pool.Reserved, pool.PlanNote));
        }
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_planned_transfer_is_cancelled_when_its_account_s_own_switch_went_off_before_it_started()
    {
        var (world, sender, _) = await ForwardingAsync(s => s.Trigger = SettlementTrigger.Manual);
        await PaidAsync(world, sender, "dep-1", 100m);
        var pool = await PoolAsync(sender);
        var runId = (await world.Planner.PlanAsync(pool.Id)).RunId!;
        Assert.Equal(SettlementRunState.Ready, (await RunsAsync()).Single().State);

        await OwnAsync(world, SettingLayer.Account, sender.Id, SettingCatalog.Forward, "false");
        Assert.True(await world.Requests.TakeRunAsync(runId));
        await SyncAsync(world.Host);
        await world.Runs.ProcessAsync(runId);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunState.Cancelled, SettlementForwarding.ForwardingOffText(SettingLayer.Account)), (run.State, run.Reason));
        Assert.Empty(Withdrawals(sender));
        pool = await PoolAsync(sender);
        Assert.Equal((100m, 0m), (pool.Available, pool.Reserved));
        await AssertInvariantsAsync();
    }

    // ---- Transfers: the smallest transfer and the largest fee share ------------------------------

    [Theory]
    [InlineData("500", null, null, "Settings")]
    [InlineData("0", "500", null, "this exchange's own settings")]
    [InlineData("0", null, "500", "this account's own settings")]
    [InlineData("500", null, "0", null)]
    [InlineData("500", "50", null, null)]
    [InlineData("0", "500", "50", null)]
    [InlineData("0", "50", "500", "this account's own settings")]
    public async Task The_smallest_transfer_is_the_account_s_own_then_its_exchange_s_then_the_store_s_and_the_note_names_where_it_is_set(
        string store, string? exchange, string? account, string? keptBy)
    {
        var (world, sender, _) = await ForwardingAsync(s => s.ForwardMinAmount = Number(store));
        await ExchangeHasAsync(world, "okx", SettingCatalog.ForwardMinAmount, exchange);
        await AccountHasAsync(world, sender, SettingCatalog.ForwardMinAmount, account);
        await PaidAsync(world, sender, "dep-1", 100m);

        await PassAsync(world);

        var pool = await PoolAsync(sender);
        if (keptBy is null)
        {
            var run = Assert.Single(await RunsAsync());
            Assert.Equal((SettlementRunKind.Forward, 99m), (run.Kind, run.Amount));
            Assert.Single(Withdrawals(sender));
        }
        else
        {
            Assert.Empty(await RunsAsync());
            Assert.Empty(Withdrawals(sender));
            Assert.Equal((100m, $"After the network fee, 99 USDT could be sent, less than the \"Smallest transfer\" set in {keptBy} (500 USDT)."),
                (pool.Available, pool.PlanNote));
        }
        await AssertInvariantsAsync();
    }

    [Theory]
    [InlineData("1", null, null, "Settings")]
    [InlineData("50", "1", null, "this exchange's own settings")]
    [InlineData("50", null, "1", "this account's own settings")]
    [InlineData("1", null, "50", null)]
    [InlineData("1", "50", null, null)]
    [InlineData("50", "1", "50", null)]
    [InlineData("50", "50", "1", "this account's own settings")]
    public async Task The_largest_fee_share_is_the_account_s_own_then_its_exchange_s_then_the_store_s_and_the_note_names_where_it_is_set(
        string store, string? exchange, string? account, string? keptBy)
    {
        // One network both accounts have, with a fee of 1: of a pool of 5, 4 would be sent.
        var (world, sender, _) = await ForwardingAsync(s => s.ForwardMaxFeePercent = Number(store),
            source: fake => fake.ClearNetworks().Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 1m, withdrawPrecision: 2));
        await ExchangeHasAsync(world, "okx", SettingCatalog.ForwardMaxFeePercent, exchange);
        await AccountHasAsync(world, sender, SettingCatalog.ForwardMaxFeePercent, account);
        await PaidAsync(world, sender, "dep-1", 5m);

        await PassAsync(world);

        var pool = await PoolAsync(sender);
        if (keptBy is null)
        {
            var run = Assert.Single(await RunsAsync());
            Assert.Equal((SettlementRunKind.Forward, 4m), (run.Kind, run.Amount));
            Assert.Single(Withdrawals(sender));
        }
        else
        {
            Assert.Empty(await RunsAsync());
            Assert.Empty(Withdrawals(sender));
            Assert.Equal((5m, "The network fee of 1 USDT on tron is more than 1% of the 4 USDT that would be sent. " +
                              $"The share is the \"Largest fee share\" in {keptBy}."), (pool.Available, pool.PlanNote));
        }
        await AssertInvariantsAsync();
    }

    // ---- Transfers: approval and assets that were not sold ---------------------------------------

    [Theory]
    [InlineData(ForwardApproval.Automatic, null, null, false)]
    [InlineData(ForwardApproval.Automatic, null, "Manual", true)]
    [InlineData(ForwardApproval.Automatic, "Manual", null, true)]
    [InlineData(ForwardApproval.Manual, null, null, true)]
    [InlineData(ForwardApproval.Manual, "Automatic", null, false)]
    [InlineData(ForwardApproval.Manual, null, "Automatic", false)]
    [InlineData(ForwardApproval.Manual, "Automatic", "Manual", true)]
    [InlineData(ForwardApproval.Automatic, "Manual", "Automatic", false)]
    public async Task Whether_a_transfer_waits_for_a_person_is_said_by_the_account_s_own_value_then_its_exchange_s_then_the_store_s(
        ForwardApproval store, string? exchange, string? account, bool waits)
    {
        var (world, sender, _) = await ForwardingAsync(s => s.ForwardApproval = store);
        await ExchangeHasAsync(world, "okx", SettingCatalog.ForwardApproval, exchange);
        await AccountHasAsync(world, sender, SettingCatalog.ForwardApproval, account);
        await PaidAsync(world, sender, "dep-1", 100m);

        await PassAsync(world);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunKind.Forward, 99m), (run.Kind, run.Amount));
        if (waits)
        {
            Assert.Equal(SettlementRunState.AwaitingApproval, run.State);
            Assert.Empty(Withdrawals(sender));
        }
        else
        {
            Assert.NotEqual(SettlementRunState.AwaitingApproval, run.State);
            Assert.Single(Withdrawals(sender));
        }
        await AssertInvariantsAsync();
    }

    [Theory]
    [InlineData(false, null, null, false)]
    [InlineData(false, null, "true", true)]
    [InlineData(false, "true", null, true)]
    [InlineData(true, null, null, true)]
    [InlineData(true, null, "false", false)]
    [InlineData(true, "false", "true", true)]
    [InlineData(false, "true", "false", false)]
    public async Task Whether_an_asset_that_cannot_be_sold_is_sent_as_it_is_is_said_by_the_account_s_own_value_then_its_exchange_s_then_the_store_s(
        bool store, string? exchange, string? account, bool sent)
    {
        // The store sells for USDC and sends to its main account; this account may withdraw and may not sell.
        var (world, sender, _) = await ForwardingAsync(s =>
        {
            s.Convert = true;
            s.TargetAsset = "USDC";
            s.ForwardUnconverted = store;
        });
        await ExchangeHasAsync(world, "okx", SettingCatalog.ForwardUnconverted, exchange);
        await AccountHasAsync(world, sender, SettingCatalog.ForwardUnconverted, account);
        await PaidAsync(world, sender, "dep-1", 100m);

        await PassAsync(world);

        var pool = await PoolAsync(sender);
        if (sent)
        {
            var run = Assert.Single(await RunsAsync());
            Assert.Equal((SettlementRunKind.Forward, "USDT", 99m), (run.Kind, run.Asset, run.Amount));
            Assert.Single(Withdrawals(sender));
        }
        else
        {
            Assert.Empty(await RunsAsync());
            Assert.Empty(Withdrawals(sender));
            Assert.Equal((100m, $"{SettlementPlanner.KeptText} The exchange account may not sell."), (pool.Available, pool.PlanNote));
        }
        await AssertInvariantsAsync();
    }

    // ---- Values that work together ---------------------------------------------------------------

    [Fact]
    public async Task An_account_that_sells_by_its_exchange_s_switch_for_its_exchange_s_asset_within_its_own_limits_is_sent_on_by_its_own_switch()
    {
        // The store neither sells nor sends. OKX sells for DAI; this account sells at most 10 at a time and
        // 15 in 24 hours, and sends what it sold to the main account.
        var world = await WorldAsync();
        world.Prices.Always(1m);
        var account = await world.Host.AddAccountAsync(Store, "okx", "801", fake =>
        {
            fake.Offer("USDT", "tron", "TRX");
            fake.Offer("DAI", "ethereum", "ETH", withdrawFee: 1m, withdrawMin: 1m, withdrawPrecision: 2);
            fake.SupportsTrading = true;
            fake.SupportsWithdrawal = true;
            fake.Permissions = new() { CanRead = true, CanTrade = true, CanWithdraw = true, IpRestricted = true };
        });
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayTrade\" = true, \"MayWithdraw\" = true WHERE \"Id\" = '{account.Id}'");
        account.Exchange.Money.Database = database;
        account.Exchange.Money.Price = 1m;
        var main = await world.Host.AddAccountAsync(Store, "binance", "900", role: Data.AccountRole.Main, configure: fake =>
        {
            fake.Offer("DAI", "ethereum", "ETH", minDeposit: 1m);
            fake.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = false, IpRestricted = true };
        });
        await SettleAsync(world, s =>
        {
            s.Convert = false;
            s.Forward = false;
            s.MainAccountId = main.Id;
            s.ForwardMaxFeePercent = 50m;
            s.ForwardAddressConfirmation = AddressConfirmation.Automatic;
        });
        await OwnAsync(world, SettingLayer.Exchange, "okx", SettingCatalog.Convert, "true");
        await OwnAsync(world, SettingLayer.Exchange, "okx", SettingCatalog.TargetAsset, "DAI");
        await OwnAsync(world, SettingLayer.Account, account.Id, SettingCatalog.MaxSaleValue, "10");
        await OwnAsync(world, SettingLayer.Account, account.Id, SettingCatalog.OwnSaleValuePerDay, "15");
        await OwnAsync(world, SettingLayer.Account, account.Id, SettingCatalog.Forward, "true");
        await PaidAsync(world, account, "dep-1", 25m);

        await PassAsync(world, 4);

        var runs = await RunsAsync();
        var sales = runs.Where(r => r.Kind == SettlementRunKind.Convert).ToList();
        Assert.Equal(new[] { 10m, 5m }, sales.Select(r => r.Amount).ToArray());
        Assert.All(sales, r => Assert.Equal(("DAI", SettlementRunState.Done), (r.TargetAsset, r.State)));
        // What was sold is DAI, the asset this account sells for: it goes to the main account.
        var transfers = runs.Where(r => r.Kind == SettlementRunKind.Forward).ToList();
        Assert.NotEmpty(transfers);
        Assert.All(transfers, r => Assert.Equal("DAI", r.Asset));
        Assert.NotEmpty(Withdrawals(account));
        // The rest of the USDT waits for the account's own 24 hours.
        var pool = await PoolAsync(account);
        Assert.Equal((10m, "The largest total of this account's own sales in 24 hours, set in this account's own settings, is reached."),
            (pool.Available, pool.PlanNote));
        await AssertInvariantsAsync();
    }

    // ---- The settlement page ---------------------------------------------------------------------

    private static async Task<(SettlementPageViewModel Model, RenderedView Page)> PageAsync(World world)
    {
        var controller = Pages.Arm(new UIExchangePaySettlementController(world.Host.Get<SettlementOverview>(), world.Host.Get<SettlementDecisions>(),
            world.Host.Get<SettlementLedger>(), new PlainLocalizer()), Store);
        var result = await controller.Settlement();
        return (Pages.Model<SettlementPageViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Settlement), result));
    }

    [Fact]
    public async Task The_settlement_page_says_when_an_exchange_or_an_account_has_selling_or_transfer_settings_of_its_own()
    {
        var world = await WorldAsync();
        var seller = await SellerAsync(world, "binance", "821");
        // The store's main account is its only account at OKX.
        await MainAsync(world, "okx");
        await SettleAsync(world);

        // Nothing of its own anywhere: the page speaks of the store's settings and of nothing else.
        var (model, page) = await PageAsync(world);
        Assert.Equal(0, model.OwnSettlementSettings);
        Assert.True(page.Has("#SettlementOn"));
        Assert.False(page.Has("#OwnSettlementLine"));

        // A value that moves no money, and values for exchanges where the store has no receiving account,
        // change nothing of what the page says about selling.
        await OwnAsync(world, SettingLayer.Account, seller.Id, SettingCatalog.ReleaseGraceMinutes, "30");
        await OwnAsync(world, SettingLayer.Exchange, "kraken", SettingCatalog.Convert, "false");
        await OwnAsync(world, SettingLayer.Exchange, "okx", SettingCatalog.Convert, "false");
        (model, page) = await PageAsync(world);
        Assert.Equal(0, model.OwnSettlementSettings);
        Assert.False(page.Has("#OwnSettlementLine"));

        // The exchange of a receiving account counts, and so does the account itself.
        await OwnAsync(world, SettingLayer.Exchange, "binance", SettingCatalog.MaxSaleValue, "50");
        (model, page) = await PageAsync(world);
        Assert.Equal(1, model.OwnSettlementSettings);
        Assert.True(page.Has("#OwnSettlementLine"));
        await OwnAsync(world, SettingLayer.Account, seller.Id, SettingCatalog.Forward, "false");
        (model, page) = await PageAsync(world);
        Assert.Equal(2, model.OwnSettlementSettings);
        Assert.Empty(page.DeadEnds);

        // The link leads to the list of exchanges and accounts, narrowed to the ones that have values.
        var link = ListAddresses.Of(page.Attribute("#OwnSettlementLink", "href"));
        Assert.EndsWith("/settings/own", link.Path);
        Assert.Equal(OwnSettingStates.WithValues, link.Text("state"));
        var list = Pages.Arm(new UIExchangePayOwnSettingsController(world.Host.Settings, world.Host.Accounts, world.Host.Get<SettlementLedger>(),
            world.Host.Assets, new PlainLocalizer()), Store);
        var rows = Pages.Model<OwnSettingsViewModel>(await list.OwnSettings(state: link.Text("state"))).Rows;
        Assert.Equal(new[] { "binance", "kraken", "okx", seller.Id }.Order(StringComparer.Ordinal), rows.Select(r => r.Id).Order(StringComparer.Ordinal));
        Assert.All(rows, row => Assert.NotEmpty(row.Values));

        // Once the values are taken away again, the line is gone.
        Assert.Empty(await world.Host.Settings.ChangeOverridesAsync(Store, own =>
        {
            own.Clear(SettingLayer.Exchange, "binance");
            own.Clear(SettingLayer.Account, seller.Id);
        }));
        (model, page) = await PageAsync(world);
        Assert.Equal(0, model.OwnSettlementSettings);
        Assert.False(page.Has("#OwnSettlementLine"));
    }

    // ---- The pages for values of their own --------------------------------------------------------

    private static UIExchangePayOwnSettingsController OwnPages(World world) =>
        Pages.Arm(new UIExchangePayOwnSettingsController(world.Host.Settings, world.Host.Accounts, world.Host.Get<SettlementLedger>(),
            world.Host.Assets, new PlainLocalizer()), Store);

    private static OwnSettingsInput Field(string key, string value) => new() { Values = [new OwnSettingValueInput { Key = key, Value = value }] };

    [Fact]
    public async Task A_value_saved_or_removed_on_its_page_has_the_pools_that_were_kept_looked_at_again_at_once()
    {
        var world = await WorldAsync();
        world.Prices.Always(1m);
        var first = await SellerAsync(world, "binance", "501");
        var second = await SellerAsync(world, "binance", "502");
        var third = await SellerAsync(world, "okx", "503");
        await SettleAsync(world, s => s.Convert = false);
        await PaidAsync(world, first, "dep-1", 25m);
        await PaidAsync(world, second, "dep-2", 25m);
        await PaidAsync(world, third, "dep-3", 25m);
        await PassAsync(world);

        // Nothing sells, and the pools wait for something to change: no time is set for another look.
        Assert.Empty(await RunsAsync());
        foreach (var account in new[] { first, second, third })
            Assert.Null((await PoolAsync(account)).PlanAfter);

        // An account's own switch, saved on its page.
        Pages.Redirect(await OwnPages(world).AccountSettings(first.Id, Field(SettingCatalog.Convert, "true")),
            nameof(UIExchangePayOwnSettingsController.AccountSettings));
        Assert.NotNull((await PoolAsync(first)).PlanAfter);
        await PassAsync(world);
        var run = Assert.Single(await RunsAsync());
        Assert.Equal((first.AccountKey, SettlementRunState.Done, 25m), (run.AccountKey, run.State, run.Amount));
        Assert.Empty(second.Exchange.Money.Requests);
        Assert.Empty(third.Exchange.Money.Requests);
        await AssertInvariantsAsync();

        // An exchange's own switch, saved on its page: the other account there sells, the one elsewhere does not.
        Pages.Redirect(await OwnPages(world).ExchangeSettings("binance", Field(SettingCatalog.Convert, "true")),
            nameof(UIExchangePayOwnSettingsController.ExchangeSettings));
        await PassAsync(world);
        var runs = await RunsAsync();
        Assert.Equal(2, runs.Count);
        Assert.Equal((second.AccountKey, SettlementRunState.Done), (runs[1].AccountKey, runs[1].State));
        Assert.Empty(third.Exchange.Money.Requests);
        await AssertInvariantsAsync();

        // A value that kept an account from selling, removed with everything else the account had of its own.
        await SettleAsync(world);
        await AccountHasAsync(world, third, SettingCatalog.Convert, "false");
        await PassAsync(world);
        Assert.Equal(2, (await RunsAsync()).Count);
        Assert.Equal($"{SettlementPlanner.KeptText} {SettlementPlanner.ConversionOffText(SettingLayer.Account)}", (await PoolAsync(third)).PlanNote);
        Assert.Null((await PoolAsync(third)).PlanAfter);
        Pages.Redirect(await OwnPages(world).ClearAccountSettings(third.Id), nameof(UIExchangePayOwnSettingsController.AccountSettings));
        Assert.NotNull((await PoolAsync(third)).PlanAfter);
        await PassAsync(world);
        runs = await RunsAsync();
        Assert.Equal(3, runs.Count);
        Assert.Equal((third.AccountKey, SettlementRunState.Done), (runs[2].AccountKey, runs[2].State));
        await AssertInvariantsAsync();

        // The same for an exchange: OKX keeps what its accounts receive until its page gives the value up.
        await ExchangeHasAsync(world, "okx", SettingCatalog.Convert, "false");
        await PaidAsync(world, third, "dep-4", 10m);
        await PassAsync(world);
        Assert.Equal(3, (await RunsAsync()).Count);
        Assert.Null((await PoolAsync(third)).PlanAfter);
        Pages.Redirect(await OwnPages(world).ClearExchangeSettings("okx"), nameof(UIExchangePayOwnSettingsController.ExchangeSettings));
        await PassAsync(world);
        runs = await RunsAsync();
        Assert.Equal(4, runs.Count);
        Assert.Equal((third.AccountKey, SettlementRunState.Done, 10m), (runs[3].AccountKey, runs[3].State, runs[3].Amount));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_page_that_refuses_what_was_typed_changes_nothing_for_the_pools()
    {
        var world = await WorldAsync();
        var seller = await SellerAsync(world);
        await SettleAsync(world, s => s.Convert = false);
        await PaidAsync(world, seller, "dep-1", 25m);
        await PassAsync(world);
        Assert.Null((await PoolAsync(seller)).PlanAfter);

        var controller = OwnPages(world);
        var result = await controller.AccountSettings(seller.Id, new OwnSettingsInput
        {
            Values =
            [
                new OwnSettingValueInput { Key = SettingCatalog.Convert, Value = "true" },
                new OwnSettingValueInput { Key = SettingCatalog.MaxSaleValue, Value = "0" }
            ]
        });

        Assert.Equal("/Views/ExchangePay/EditOwnSettings.cshtml", Pages.ViewName(result));
        Assert.True((await world.Host.Fork().Settings.GetAsync(Store)).Overrides.IsEmpty);
        Assert.Null((await PoolAsync(seller)).PlanAfter);
        await PassAsync(world);
        Assert.Empty(await RunsAsync());
        Assert.Empty(seller.Exchange.Money.Requests);
        await AssertInvariantsAsync();
    }

    // ---- What the exchange is asked about --------------------------------------------------------

    [Fact]
    public async Task An_exchange_asked_for_the_decimals_of_named_assets_is_asked_about_the_asset_its_account_sells_for()
    {
        var world = await WorldAsync();
        var account = await world.Host.AddAccountAsync(Store, "gate", "811", fake => fake.Offer("USDT", "tron", "TRX"));
        await SettleAsync(world);
        // The key check names nothing; the read of the assets and networks that follows it does.
        string[] Named() => Assert.IsAssignableFrom<IReadOnlyCollection<string>>(
            world.Host.Exchanges.Created.Where(o => o.Credentials.ApiKey == account.ApiKey).Select(o => o.Assets).Last()).Order(StringComparer.Ordinal).ToArray();

        Assert.Null(await world.Host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        Assert.Equal(new[] { "USDC" }, Named());

        // The exchange's own asset to sell for.
        await OwnAsync(world, SettingLayer.Exchange, "gate", SettingCatalog.TargetAsset, "DAI");
        Assert.Null(await world.Host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        Assert.Equal(new[] { "DAI" }, Named());

        // The account's own choice comes before it.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"SettlementTarget\" = 'FDUSD' WHERE \"Id\" = '{account.Id}'");
        Assert.Null(await world.Host.Accounts.RefreshCatalogueAsync(Store, account.Id));
        Assert.Equal(new[] { "FDUSD" }, Named());
    }
}
