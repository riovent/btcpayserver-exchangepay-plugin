using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The two roles on every exchange the plugin knows: any exchange can hold the store's main account, any
/// exchange can hold accounts that receive payments, and a payment received at one is carried to a main
/// account at another or at its own.
/// <para>
/// What these scenarios prove and what they do not. The exchanges are pretend ones: no request leaves this
/// process. Each pretend account can do what the real client of its exchange says it can (withdraw, sell,
/// keep a separate trading wallet), and the plugin treats it by the real descriptor of its exchange (how
/// the withdrawal fee is charged, which accounts it can tell apart). So they prove the plugin's own logic
/// for every exchange: the role rules, the choice of the network, what is asked of the sending account,
/// what is booked, and how the arrival is recognised. They do not prove that an exchange takes the request
/// the real client writes, that its codes for a network are the ones the client maps, or what its accounts
/// need switched on by hand (address books, withdrawal whitelists, addresses made on its website). Only an
/// account at that exchange can show that.
/// </para>
/// </summary>
public sealed class ExchangeRolesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-roles";
    private const string User = "user-1";
    private const string S = ExchangePayConstants.DatabaseSchema;

    private static readonly string[] Networks = ["tron", "bsc", "ethereum"];

    private static string[] ExchangeIds => ExchangeRegistry.All.Select(e => e.Id).ToArray();

    private static TheoryData<string> Rows(IEnumerable<string> ids)
    {
        var data = new TheoryData<string>();
        foreach (var id in ids)
            data.Add(id);
        return data;
    }

    public static TheoryData<string> EveryExchange() => Rows(ExchangeIds);

    /// <summary>The exchanges whose client has a withdrawal. The two that have none have scenarios of their own.</summary>
    private static string[] WithdrawingExchanges => ExchangeIds.Where(CanWithdraw).ToArray();

    public static TheoryData<string> ExchangesThatCanWithdraw() => Rows(WithdrawingExchanges);

    public static TheoryData<string> ExchangesThatCannotWithdraw() => Rows(ExchangeIds.Except(WithdrawingExchanges));

    /// <summary>The exchanges whose client sells from a wallet other than the one deposits arrive in and withdrawals leave from.</summary>
    private static string[] TradingWalletExchanges =>
        ExchangeIds.Where(id => RealClient(id) is { HasSeparateTradingWallet: true, SupportsWithdrawal: true, SupportsTrading: true }).ToArray();

    public static TheoryData<string> ExchangesWithATradingWallet() => Rows(TradingWalletExchanges);

    /// <summary>
    /// The real client of an exchange in its first region, built to read what it says it can do. It is
    /// never asked to do anything, so it sends nothing; the key it is given is no key of anybody.
    /// </summary>
    private static IExchangeClient RealClient(string exchange)
    {
        var descriptor = ExchangeRegistry.Find(exchange)!;
        return descriptor.CreateClient(new HttpClient(), new ExchangeConnectionOptions
        {
            Exchange = descriptor.Kind,
            Credentials = new ExchangeCredentials("not-a-key", "bm90LWEtc2VjcmV0", "not-a-passphrase")
        }, TimeProvider.System);
    }

    private static bool CanWithdraw(string exchange) => RealClient(exchange).SupportsWithdrawal;

    private static WithdrawFeeMode FeeMode(string exchange) => ExchangeRegistry.Find(exchange)!.WithdrawFeeMode;

    private static string Name(string exchange) => ExchangeRegistry.Find(exchange)!.DisplayName;

    // ---- The scene ------------------------------------------------------------------------------

    private sealed record Setup(TestHost Host, TestAccount Account, TestAccount Main, string Lowest)
    {
        public FakeMoneyDesk Money => Account.Exchange.Money;
        public SettlementWorker Worker => Host.Get<SettlementWorker>();
    }

    /// <summary>What <see cref="Setup"/> stands on when a scenario wants something else than the usual.</summary>
    private sealed record Scene
    {
        public string Asset { get; init; } = "USDT";
        public int Cheapest { get; init; }
        public Action<SettlementSettings>? Settings { get; init; }
        public Action<FakeExchange>? Source { get; init; }
        public Action<FakeExchange>? MainAccount { get; init; }
        public Action<IServiceCollection>? Services { get; init; }
        public bool Sells { get; init; }
    }

    /// <summary>
    /// A store with a receiving account at one exchange and its main account at another or the same. Both
    /// take the asset over three networks, each under a code of its own, and one of the three has the
    /// lowest withdrawal fee. The receiving account can do what the real client of its exchange can. The
    /// store sends what it settled to the main account and uses that account's addresses as they are read.
    /// </summary>
    private async Task<Setup> SetupAsync(string exchange, string mainExchange, Scene? scene = null)
    {
        scene ??= new Scene();
        var real = RealClient(exchange);
        var host = await TestHost.CreateAsync(database, configure: scene.Services);
        await SyncAsync(host);
        host.Stores.Put(new StoreData { Id = Store });
        var account = await host.AddAccountAsync(Store, exchange, configure: fake =>
        {
            for (var i = 0; i < Networks.Length; i++)
                fake.Offer(scene.Asset, Networks[i], SourceChain(Networks[i]), withdrawFee: i == scene.Cheapest ? 0.25m : 1m + i, withdrawMin: 1m, withdrawPrecision: 2);
            // Payers pay in USDT over Tron in every scenario, whatever is sent on afterwards.
            if (scene.Asset != "USDT")
                fake.Offer("USDT", "tron", SourceChain("tron"));
            fake.SupportsWithdrawal = real.SupportsWithdrawal;
            fake.SupportsTrading = real.SupportsTrading;
            fake.HasSeparateTradingWallet = real.HasSeparateTradingWallet;
            fake.Permissions = new() { CanRead = true, CanTrade = scene.Sells, CanWithdraw = true, IpRestricted = true };
            scene.Source?.Invoke(fake);
        });
        var main = await host.AddAccountAsync(Store, mainExchange, role: AccountRole.Main, configure: fake =>
        {
            foreach (var network in Networks)
                fake.Offer(scene.Asset, network, MainChain(network), minDeposit: 0.01m);
            fake.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = false, IpRestricted = true };
            scene.MainAccount?.Invoke(fake);
        });
        account.Exchange.Money.Database = database;
        var settings = new SettlementSettings
        {
            Enabled = true, Forward = true, MainAccountId = main.Id, TargetAsset = scene.Asset, ForwardMaxFeePercent = 50m,
            ForwardAddressConfirmation = AddressConfirmation.Automatic
        };
        scene.Settings?.Invoke(settings);
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, settings, User));
        host.Advance(TimeSpan.FromSeconds(1));
        return new Setup(host, account, main, Networks[scene.Cheapest]);
    }

    /// <summary>The code the receiving account's exchange has for a network, and the main account's: never the same text.</summary>
    private static string SourceChain(string network) => "S-" + network.ToUpperInvariant();

    private static string MainChain(string network) => "M-" + network.ToUpperInvariant();

    /// <summary>The address the pretend main account hands out on a network.</summary>
    private static string MainAddress(Setup setup, string network, string asset = "USDT") =>
        $"addr-{setup.Main.Exchange.Uid}-{asset}-{MainChain(network)}".ToLowerInvariant();

    /// <summary>The person allows the account to withdraw, through the service a page would call.</summary>
    private static Task<AccountResult> AllowWithdrawalsAsync(Setup setup) =>
        setup.Host.Accounts.UpdateAsync(Store, setup.Account.Id, new AccountUpdate { MayWithdraw = true });

    private async Task SyncAsync(TestHost host) =>
        host.Time.Now = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    /// <summary>A payment in USDT over Tron that is read at the receiving account and credited to an invoice.</summary>
    private static async Task PaidAsync(Setup setup, string id, decimal amount)
    {
        var host = setup.Host;
        var invoiceId = "inv-" + id;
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
        // The arrivals are read at most every two minutes; a test does not wait for them.
        setup.Host.Get<SettlementArrivals>().ReadAgain();
        await setup.Worker.PassAsync();
    }

    private async Task FollowAsync(Setup setup, SettlementStepData step)
    {
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"NextLookupAt\" = now() - interval '1 second' WHERE \"Id\" = '{step.Id}'");
        await PassAsync(setup);
    }

    private async Task<SettlementPoolData> PoolAsync(Setup setup, string asset = "USDT")
    {
        await using var db = database.CreateContext();
        return await db.SettlementPools.AsNoTracking().SingleAsync(p => p.StoreId == Store && p.AccountKey == setup.Account.AccountKey && p.Asset == asset);
    }

    private async Task<List<SettlementRunData>> RunsAsync(SettlementRunKind kind = SettlementRunKind.Forward)
    {
        await using var db = database.CreateContext();
        return await db.SettlementRuns.AsNoTracking().Where(r => r.Kind == kind).OrderBy(r => r.CreatedAt).ToListAsync();
    }

    private async Task<SettlementRunData> RunAsync(string id)
    {
        await using var db = database.CreateContext();
        return await db.SettlementRuns.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    private async Task<List<SettlementStepData>> StepsAsync(string runId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementSteps.AsNoTracking().Where(s => s.RunId == runId).OrderBy(s => s.Seq).ToListAsync();
    }

    private async Task<List<SettlementDestinationData>> DestinationsAsync()
    {
        await using var db = database.CreateContext();
        return await db.SettlementDestinations.AsNoTracking().Where(d => d.StoreId == Store).OrderBy(d => d.ReadAt).ToListAsync();
    }

    private async Task<List<SettlementEntryData>> EntriesAsync(string poolId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementEntries.AsNoTracking().Where(e => e.PoolId == poolId).OrderBy(e => e.Id).ToListAsync();
    }

    private static List<FakeMoneyRequest> Withdrawals(Setup setup) => setup.Money.Requests.Where(r => r.Kind == "withdraw").ToList();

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

    /// <summary>What the main account's exchange lists once the transfer is credited there.</summary>
    private static DepositRecord Arrival(Setup setup, string id, decimal amount, string? txId, bool isInternal = false, string asset = "USDT") => new()
    {
        DepositId = id,
        Asset = asset,
        NetworkId = setup.Lowest,
        Chain = MainChain(setup.Lowest),
        Amount = amount,
        State = DepositState.Settled,
        RawStatus = "settled",
        TxId = txId,
        Address = MainAddress(setup, setup.Lowest, asset),
        IsInternal = isInternal,
        Timestamp = setup.Host.Now
    };

    /// <summary>
    /// The second half of every transfer here: the exchange reports the withdrawal as sent, the main
    /// account's exchange lists the deposit, and the plugin takes the one for the other. Between two
    /// exchanges the deposit carries the transaction id of the withdrawal. Between two accounts of one
    /// exchange nothing reaches a chain, so the deposit carries a reference of its own and is recognised
    /// by where it arrived, when, and how much.
    /// </summary>
    private async Task<SettlementRunData> SentAndArrivedAsync(Setup setup, SettlementRunData run, SettlementStepData step, bool sameExchange, string asset = "USDT")
    {
        var fee = step.PlannedFee!.Value;
        setup.Money.Change(step.ClientId!, r =>
        {
            r.WithdrawalState = WithdrawalState.Completed;
            r.TxId = "tx-" + step.Id;
            r.Fee = fee;
        });
        await FollowAsync(setup, step);
        var sent = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal((SettlementStepState.Done, "tx-" + step.Id), (sent.State, sent.TxId));
        Assert.Equal(ArrivalState.Waiting, (await RunAsync(run.Id)).ArrivalState);

        // Where the plugin knows how the exchange charges the fee it expects one amount and no other.
        // Where it does not, anything from the amount less the fee up to the amount can be the transfer:
        // the lower end is used between two exchanges and the upper end inside one.
        var arrives = (await RunAsync(run.Id)).ExpectedArrival ?? (sameExchange ? run.Amount : run.Amount - fee);
        setup.Main.Exchange.Put(sameExchange
            ? Arrival(setup, "arr-" + step.Id, arrives, "internal-" + step.Id, isInternal: true, asset: asset)
            : Arrival(setup, "arr-" + step.Id, arrives, "tx-" + step.Id, asset: asset));
        await PassAsync(setup);
        var arrived = await RunAsync(run.Id);
        Assert.Equal((ArrivalState.Arrived, "arr-" + step.Id, (decimal?)arrives), (arrived.ArrivalState, arrived.ArrivalDepositId, arrived.ArrivedAmount));
        return arrived;
    }

    // ---- Any exchange in either role -------------------------------------------------------------

    [Theory]
    [MemberData(nameof(EveryExchange))]
    public async Task An_account_at_any_exchange_can_be_the_main_account_or_receive_payments_and_changes_role_when_nothing_holds_it(string exchange)
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Stores.Put(new StoreData { Id = Store });

        var first = await host.AddAccountAsync(Store, exchange, role: AccountRole.Main);
        var second = await host.AddAccountAsync(Store, exchange);
        Assert.Equal(AccountRole.Main, (await host.AccountRowAsync(first.Id)).Role);
        Assert.Equal(AccountRole.Receive, (await host.AccountRowAsync(second.Id)).Role);

        // No setting names the main account and no invoice holds the receiving one: each takes the other role.
        var received = await host.Accounts.UpdateAsync(Store, first.Id, new AccountUpdate { Role = AccountRole.Receive });
        Assert.True(received.Ok, string.Join(" ", received.Errors));
        var becameMain = await host.Accounts.UpdateAsync(Store, second.Id, new AccountUpdate { Role = AccountRole.Main });
        Assert.True(becameMain.Ok, string.Join(" ", becameMain.Errors));
        Assert.Equal(AccountRole.Receive, (await host.AccountRowAsync(first.Id)).Role);
        Assert.Equal(AccountRole.Main, (await host.AccountRowAsync(second.Id)).Role);

        // An invoice that waits for a payment at the receiving account holds it in its role.
        await host.ReserveAsync(Store, "inv-held");
        var held = await host.Accounts.UpdateAsync(Store, first.Id, new AccountUpdate { Role = AccountRole.Main });
        Assert.Equal([AccountService.InvoiceHoldsReceivingAccountText], held.Errors);
        Assert.Equal(AccountRole.Receive, (await host.AccountRowAsync(first.Id)).Role);

        // The settlement that names the main account holds that one in its role.
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store,
            new SettlementSettings { Enabled = true, Forward = true, MainAccountId = second.Id, TargetAsset = "USDT" }, User));
        var named = await host.Accounts.UpdateAsync(Store, second.Id, new AccountUpdate { Role = AccountRole.Receive });
        Assert.Equal([AccountService.NamedInSettingsText], named.Errors);
        Assert.Equal(AccountRole.Main, (await host.AccountRowAsync(second.Id)).Role);
    }

    [Theory]
    [MemberData(nameof(EveryExchange))]
    public async Task An_account_that_becomes_the_main_account_is_no_longer_allowed_to_withdraw_or_sell(string exchange)
    {
        var setup = await SetupAsync(exchange, exchange);
        await using var host = setup.Host;
        // Forced onto the row: a main account must lose both, whatever its exchange lets a key do.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayWithdraw\" = true, \"MayTrade\" = true WHERE \"Id\" = '{setup.Account.Id}'");

        // The store's main account steps down first: an exchange account is never both.
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, new SettlementSettings { TargetAsset = "USDT" }, User));
        var result = await host.Accounts.UpdateAsync(Store, setup.Account.Id, new AccountUpdate { Role = AccountRole.Main });

        Assert.True(result.Ok, string.Join(" ", result.Errors));
        var row = await host.AccountRowAsync(setup.Account.Id);
        Assert.Equal((AccountRole.Main, false, false), (row.Role, row.MayWithdraw, row.MayTrade));
    }

    // ---- From payment to arrival ----------------------------------------------------------------

    /// <summary>
    /// Every exchange as the main account of a transfer from another exchange: the nearest one before it in
    /// the list whose client can withdraw. And every exchange whose client can withdraw as the receiving
    /// account beside a main account at its own exchange. The network with the lowest fee changes from
    /// route to route.
    /// </summary>
    private static List<(string Source, string Main, int Cheapest)> Routes()
    {
        var ids = ExchangeIds;
        var routes = new List<(string, string, int)>();
        for (var i = 0; i < ids.Length; i++)
        {
            var source = Enumerable.Range(1, ids.Length - 1).Select(back => ids[(i - back + ids.Length) % ids.Length]).First(CanWithdraw);
            routes.Add((source, ids[i], i % Networks.Length));
            if (CanWithdraw(ids[i]))
                routes.Add((ids[i], ids[i], (i + 1) % Networks.Length));
        }
        return routes;
    }

    public static TheoryData<string, string, int> EveryRouteToAMainAccount()
    {
        var data = new TheoryData<string, string, int>();
        foreach (var (source, main, cheapest) in Routes())
            data.Add(source, main, cheapest);
        return data;
    }

    [Fact]
    public void The_routes_cover_every_exchange_that_can_send_and_every_exchange_as_the_main_account_of_another_one()
    {
        var routes = Routes();
        Assert.Equal(11, ExchangeIds.Length);
        // The two clients that have no withdrawal are never the sending side; what the plugin does with a
        // receiving account at one of them is a scenario of its own below.
        Assert.Equal(["bitstamp", "coinbase"], ExchangeIds.Except(WithdrawingExchanges).Order());
        var across = routes.Where(r => r.Source != r.Main).ToList();
        Assert.Equal(ExchangeIds.Order(), across.Select(r => r.Main).Order());
        Assert.Equal(WithdrawingExchanges.Order(), across.Select(r => r.Source).Distinct().Order());
        Assert.Equal(WithdrawingExchanges.Order(), routes.Where(r => r.Source == r.Main).Select(r => r.Main).Order());
    }

    [Theory]
    [MemberData(nameof(EveryRouteToAMainAccount))]
    public async Task A_payment_received_at_any_exchange_is_sent_over_the_cheapest_network_and_recognised_at_the_main_account(
        string exchange, string mainExchange, int cheapest)
    {
        var sameExchange = exchange == mainExchange;
        var setup = await SetupAsync(exchange, mainExchange, new Scene { Cheapest = cheapest });
        await using var host = setup.Host;
        var allowed = await AllowWithdrawalsAsync(setup);
        Assert.True(allowed.Ok, string.Join(" ", allowed.Errors));
        await PaidAsync(setup, "dep-1", 100m);

        await PassAsync(setup);

        // Planned over the network with the lowest fee, and asked of the exchange: the receiving account's
        // own code for the network, the main account's own address on it, and the planned amount.
        var run = Assert.Single(await RunsAsync());
        Assert.Equal((false, 99.75m, 100m), (run.IsProof, run.Amount, run.ReservedAmount));
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal((SettlementStepKind.Withdraw, setup.Lowest, SourceChain(setup.Lowest), MainAddress(setup, setup.Lowest), 99.75m, 0.25m, SettlementStepState.Accepted),
            (step.Kind, step.NetworkId, step.Chain, step.Address, step.Amount, step.PlannedFee, step.State));
        Assert.Null(step.Memo);
        Assert.Equal(99.75m, Assert.Single(Withdrawals(setup)).Amount);
        Assert.Empty(setup.Money.Violations);
        // Only the address of that one network was asked of the main account, under the main account's code.
        var destination = Assert.Single(await DestinationsAsync());
        Assert.Equal((setup.Lowest, MainAddress(setup, setup.Lowest)), (destination.NetworkId, destination.Address));
        Assert.All(setup.Main.Exchange.AddressRequests, r => Assert.Equal(("USDT", MainChain(setup.Lowest)), r));
        // What is expected at the main account follows from how the exchange charges its fee.
        Assert.Equal(FeeMode(exchange) switch
        {
            WithdrawFeeMode.OnTop => 99.75m,
            WithdrawFeeMode.FromAmount => 99.5m,
            _ => (decimal?)null
        }, run.ExpectedArrival);

        var arrived = await SentAndArrivedAsync(setup, run, step, sameExchange);

        // The run has ended, the address is proven by the arrival, and the books show what was asked for.
        Assert.Equal(SettlementRunState.Done, arrived.State);
        Assert.NotNull(arrived.FinishedAt);
        Assert.Equal(0m, arrived.ReservedAmount);
        Assert.Equal(DestinationState.Proven, SettlementForwarding.StateOf(Assert.Single(await DestinationsAsync())));
        var pool = await PoolAsync(setup);
        var entries = (await EntriesAsync(pool.Id)).Where(e => e.StepId == step.Id).ToList();
        Assert.Equal(-99.75m, entries.Single(e => e.Kind == SettlementEntryKind.ForwardOut).Amount);
        // A fee that comes out of the amount is not paid on top of it: what was held for it is back.
        Assert.Equal((FeeMode(exchange) == WithdrawFeeMode.FromAmount ? 0.25m : 0m, 0m, 0m), (pool.Available, pool.Reserved, pool.Shortfall));
        Assert.Single(Withdrawals(setup));
        await AssertInvariantsAsync();
    }

    [Theory]
    [MemberData(nameof(ExchangesThatCanWithdraw))]
    public async Task Where_the_way_the_fee_is_charged_is_not_known_the_arrival_is_any_amount_from_the_amount_less_the_fee_to_the_amount(string exchange)
    {
        var mainExchange = ExchangeIds[(Array.IndexOf(ExchangeIds, exchange) + 2) % ExchangeIds.Length];
        var setup = await SetupAsync(exchange, mainExchange);
        await using var host = setup.Host;
        Assert.True((await AllowWithdrawalsAsync(setup)).Ok);
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        setup.Money.Change(step.ClientId!, r => r.WithdrawalState = WithdrawalState.Completed);
        await FollowAsync(setup, step);
        var destination = Assert.Single(await DestinationsAsync());
        run = await RunAsync(run.Id);
        step = Assert.Single(await StepsAsync(run.Id));

        // The exchange gave the withdrawal no transaction id, so only place, time and amount can tell.
        Assert.Null(step.TxId);
        DepositRecord? Found(decimal amount) =>
            SettlementArrivals.Find(run, step, destination, [Arrival(setup, "arr-1", amount, txId: null)], []);
        var unknown = FeeMode(exchange) == WithdrawFeeMode.Unknown;
        Assert.Equal(unknown, run.ExpectedArrival is null);
        var (low, high) = FeeMode(exchange) switch
        {
            WithdrawFeeMode.OnTop => (99.75m, 99.75m),
            WithdrawFeeMode.FromAmount => (99.5m, 99.5m),
            _ => (99.5m, 99.75m)
        };
        Assert.NotNull(Found(low));
        Assert.NotNull(Found(high));
        Assert.Equal(unknown, Found(99.6m) is not null);
        // A deposit that is too small or too large to be the transfer is never taken for it.
        Assert.Null(Found(low - 0.01m));
        Assert.Null(Found(high + 0.01m));
        // Two deposits that both fit leave it open which one it is: a person decides.
        Assert.Null(SettlementArrivals.Find(run, step, destination,
            [Arrival(setup, "arr-1", low, txId: null), Arrival(setup, "arr-2", high, txId: null)], []));
    }

    [Fact]
    public async Task The_memo_of_the_main_account_s_address_goes_out_with_the_withdrawal_and_tells_its_arrival_from_another_deposit()
    {
        // A main account on a network where every customer of the exchange shares one address and the memo
        // says whose deposit it is.
        var setup = await SetupAsync("kraken", "kucoin", new Scene
        {
            MainAccount = fake => fake.AddressFor = (asset, chain) => new DepositAddress
            {
                Asset = asset, Chain = chain, NetworkId = "tron", Address = "shared-address", Memo = "10017"
            }
        });
        await using var host = setup.Host;
        Assert.True((await AllowWithdrawalsAsync(setup)).Ok);
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal(("shared-address", "10017"), (step.Address, step.Memo));
        setup.Money.Change(step.ClientId!, r => r.WithdrawalState = WithdrawalState.Completed);
        await FollowAsync(setup, step);

        // A deposit at the shared address with another memo is somebody else's.
        var other = Arrival(setup, "arr-other", 99.75m, txId: null) with { Address = "shared-address", Memo = "20028" };
        setup.Main.Exchange.Put(other);
        await PassAsync(setup);
        Assert.Equal(ArrivalState.Waiting, (await RunAsync(run.Id)).ArrivalState);

        setup.Main.Exchange.Put(Arrival(setup, "arr-own", 99.75m, txId: null) with { Address = "shared-address", Memo = "10017" });
        await PassAsync(setup);
        var arrived = await RunAsync(run.Id);
        Assert.Equal((ArrivalState.Arrived, "arr-own"), (arrived.ArrivalState, arrived.ArrivalDepositId));
        await AssertInvariantsAsync();
    }

    // ---- An exchange whose client cannot withdraw -------------------------------------------------

    [Theory]
    [MemberData(nameof(ExchangesThatCannotWithdraw))]
    public async Task An_exchange_whose_client_has_no_withdrawal_receives_payments_and_says_why_nothing_is_sent_to_the_main_account(string exchange)
    {
        // No success is staged here: the client of this exchange has no withdrawal, so the pretend account
        // has none either, and what is asserted is what the plugin does about it.
        var setup = await SetupAsync(exchange, "binance");
        await using var host = setup.Host;

        // Allowing withdrawals is refused, and the refusal names the exchange and the reason.
        var refused = await AllowWithdrawalsAsync(setup);
        Assert.Equal([AccountService.NoWithdrawalText(Name(exchange))], refused.Errors);
        var row = await host.AccountRowAsync(setup.Account.Id);
        Assert.False(row.MayWithdraw);
        var settings = (await host.Settings.GetAsync(Store)).Settlement;
        Assert.Equal(SettlementForwarding.MayNotWithdrawText, SettlementForwarding.WhyNotForwarding(row, settings));

        // The payment is received and counted all the same; it stays in the account's pool.
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        Assert.Empty(await RunsAsync());
        Assert.Empty(setup.Money.Requests);
        var kept = await PoolAsync(setup);
        Assert.Equal((100m, 0m), (kept.Available, kept.Reserved));
        // The pool says why it is kept, where the person looks for it.
        Assert.EndsWith(SettlementForwarding.MayNotWithdrawText, kept.PlanNote);

        // Even a row that says the account may withdraw sends nothing: what the client can do decides.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayWithdraw\" = true WHERE \"Id\" = '{setup.Account.Id}'");
        row = await host.AccountRowAsync(setup.Account.Id);
        Assert.Equal(SettlementForwarding.CannotWithdrawText, SettlementForwarding.WhyNotForwarding(row, settings));
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"PlanAfter\" = now() - interval '1 second' WHERE \"Available\" > 0");
        await PassAsync(setup);
        Assert.Empty(await RunsAsync());
        Assert.Empty(setup.Money.Requests);
        kept = await PoolAsync(setup);
        Assert.Equal(100m, kept.Available);
        Assert.EndsWith(SettlementForwarding.CannotWithdrawText, kept.PlanNote);
        await AssertInvariantsAsync();
    }

    [Theory]
    [MemberData(nameof(ExchangesThatCannotWithdraw))]
    public async Task An_exchange_whose_client_has_no_withdrawal_is_a_main_account_like_any_other(string mainExchange)
    {
        // A main account is only read: its addresses and its deposit history. Nothing is withdrawn from it.
        var setup = await SetupAsync("binance", mainExchange, new Scene { Cheapest = 1 });
        await using var host = setup.Host;
        Assert.True((await AllowWithdrawalsAsync(setup)).Ok);
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal((setup.Lowest, MainAddress(setup, setup.Lowest)), (step.NetworkId, step.Address));
        var arrived = await SentAndArrivedAsync(setup, run, step, sameExchange: false);
        Assert.Equal(SettlementRunState.Done, arrived.State);
        Assert.Empty(setup.Main.Exchange.Money.Requests);
        await AssertInvariantsAsync();
    }

    // ---- A sale first, on an exchange with a separate trading wallet ------------------------------

    /// <summary>The public prices a sale is guarded by: one bid for every market, and no other exchange to compare with.</summary>
    private sealed class OneBid : ISettlementPrices
    {
        public Task<decimal?> BidAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
            Task.FromResult<decimal?>(1m);

        public Task<IReadOnlyList<decimal>> OtherBidsAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<decimal>>([]);
    }

    [Fact]
    public void Four_exchanges_sell_from_a_wallet_of_their_own()
    {
        Assert.Equal(["bybit", "kucoin", "okx", "whitebit"], TradingWalletExchanges.Order());
    }

    [Theory]
    [MemberData(nameof(ExchangesWithATradingWallet))]
    public async Task What_was_sold_in_the_trading_wallet_is_back_in_the_funding_wallet_before_it_is_sent_to_the_main_account(string exchange)
    {
        var mainExchange = ExchangeIds[(Array.IndexOf(ExchangeIds, exchange) + 3) % ExchangeIds.Length];
        var setup = await SetupAsync(exchange, mainExchange, new Scene
        {
            Asset = "USDC",
            Sells = true,
            Settings = s => s.Convert = true,
            Services = services => services.AddSingleton<ISettlementPrices>(new OneBid())
        });
        await using var host = setup.Host;
        setup.Money.Price = 1m;
        var allowed = await host.Accounts.UpdateAsync(Store, setup.Account.Id, new AccountUpdate { MayTrade = true, MayWithdraw = true });
        Assert.True(allowed.Ok, string.Join(" ", allowed.Errors));
        await PaidAsync(setup, "dep-1", 40m);

        // The payment is carried to the trading wallet, sold there, and the proceeds carried back.
        await PassAsync(setup);
        var sale = Assert.Single(await RunsAsync(SettlementRunKind.Convert));
        Assert.Equal(SettlementRunState.Done, sale.State);
        Assert.Equal(
            [
                (SettlementStepKind.TransferToTrading, "USDT", 40m, SettlementStepState.Done),
                (SettlementStepKind.Sell, "USDT", 40m, SettlementStepState.Done),
                (SettlementStepKind.TransferToFunding, "USDC", 40m, SettlementStepState.Done)
            ],
            (await StepsAsync(sale.Id)).Select(s => (s.Kind, s.Asset, s.Amount, s.State)));
        Assert.Equal(40m, (await PoolAsync(setup, "USDC")).Available);

        // The transfer to the main account follows, from the funding wallet, which is the wallet a
        // withdrawal takes from. It is planned as soon as the proceeds are booked, in this pass or the next.
        for (var pass = 0; pass < 3 && Withdrawals(setup).Count == 0; pass++)
            await PassAsync(setup);
        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal((SettlementStepKind.Withdraw, "USDC", setup.Lowest, MainAddress(setup, setup.Lowest, "USDC"), 39.75m, SettlementStepState.Accepted),
            (step.Kind, step.Asset, step.NetworkId, step.Address, step.Amount, step.State));
        Assert.Equal((0m, 0.25m), (setup.Money.Balance("USDT"), setup.Money.Balance("USDC")));
        Assert.Equal((0m, 0m), (setup.Money.Balance("USDT", WalletKind.Trading), setup.Money.Balance("USDC", WalletKind.Trading)));
        Assert.Empty(setup.Money.Violations);

        var arrived = await SentAndArrivedAsync(setup, run, step, sameExchange: false, asset: "USDC");
        Assert.Equal(SettlementRunState.Done, arrived.State);
        Assert.Equal(-39.75m, (await EntriesAsync((await PoolAsync(setup, "USDC")).Id)).Single(e => e.StepId == step.Id && e.Kind == SettlementEntryKind.ForwardOut).Amount);
        await AssertInvariantsAsync();
    }

    // ---- Accounts the exchange does not name ------------------------------------------------------

    [Theory]
    [MemberData(nameof(EveryExchange))]
    public async Task While_an_exchange_names_no_account_behind_a_key_its_accounts_keep_to_one_role_and_the_refusal_says_what_to_do(string exchange)
    {
        // Two exchanges never name the account behind a key, and the others do not when the call that
        // would name it fails. Two keys can then be two accounts or one, and one account in both roles is
        // what must never happen: a transfer that arrives there would be taken for a customer's payment.
        var other = ExchangeIds[(Array.IndexOf(ExchangeIds, exchange) + 1) % ExchangeIds.Length];
        foreach (var (first, second) in new[] { (AccountRole.Main, AccountRole.Receive), (AccountRole.Receive, AccountRole.Main) })
        {
            await using var host = await TestHost.CreateAsync(database);
            var existing = await host.AddAccountWithoutIdAsync("store-one", exchange, first);
            Assert.Null((await host.AccountRowAsync(existing.Id)).AccountUid);

            // Refused in another store as well, and whether or not the new key names its account.
            var refusal = second == AccountRole.Main ? AccountService.MainMayAlsoReceiveText(Name(exchange)) : AccountService.ReceiveMayAlsoBeMainText(Name(exchange));
            Assert.Equal([refusal], (await TryAddAsync(host, "store-two", exchange, null, second)).Errors);
            Assert.Equal([refusal], (await TryAddAsync(host, "store-two", exchange, "4711", second)).Errors);
            Assert.Empty(await host.Accounts.ListAsync("store-two"));
            // The person is told why, and what is left to do.
            Assert.Contains(Name(exchange), refusal);
            Assert.Contains("can't tell whether it is the same exchange account", refusal);
            Assert.Contains("another exchange", refusal);

            // The same role once more is fine, and so is the other role at another exchange.
            var sameRole = await TryAddAsync(host, "store-two", exchange, null, first);
            Assert.True(sameRole.Ok, string.Join(" ", sameRole.Errors));
            Assert.True((await TryAddAsync(host, "store-two", other, null, second)).Ok);

            // A saved account does not change into the other role either while another one keeps the first,
            // and does once that one is gone.
            var changed = await host.Accounts.UpdateAsync("store-one", existing.Id, new AccountUpdate { Role = second });
            Assert.Equal([refusal], changed.Errors);
            Assert.Equal(first, (await host.AccountRowAsync(existing.Id)).Role);
            Assert.True((await host.Accounts.DeleteAsync("store-two", sameRole.Account!.Id)).Ok);
            changed = await host.Accounts.UpdateAsync("store-one", existing.Id, new AccountUpdate { Role = second });
            Assert.True(changed.Ok, string.Join(" ", changed.Errors));
            Assert.Equal(second, (await host.AccountRowAsync(existing.Id)).Role);
        }
    }

    private static Task<AccountResult> TryAddAsync(TestHost host, string store, string exchange, string? uid, AccountRole role)
    {
        var apiKey = "role-key-" + Guid.NewGuid().ToString("N");
        host.Exchanges.Register(apiKey, new FakeExchange { Uid = uid }.Offer("USDT", "tron", "TRX"));
        return host.Accounts.AddAsync(store, new AccountInput
        {
            Exchange = exchange,
            Role = role,
            ApiKey = apiKey,
            ApiSecret = "secret-secret",
            Passphrase = "phrase-phrase"
        });
    }

    // ---- What a catalogue read names to the exchange ----------------------------------------------

    [Fact]
    public async Task An_exchange_that_tells_withdrawal_decimals_one_asset_per_call_is_named_the_assets_the_account_sends_on()
    {
        await using var host = await TestHost.CreateAsync(database);
        await SyncAsync(host);
        host.Stores.Put(new StoreData { Id = Store, StoreName = "Test store" });
        // The store sells for USDC, which no payer pays in here.
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, new SettlementSettings { Enabled = true, TargetAsset = "USDC" }, User));

        var gate = await host.AddAccountAsync(Store, "gate", configure: e => e.Offer("USDT", "tron").Offer("DOT", "polkadot"));
        // The key check names nothing; the read of the assets and networks that follows it does.
        string[] Named() => Assert.IsAssignableFrom<IReadOnlyCollection<string>>(
            host.Exchanges.Created.Where(o => o.Credentials.ApiKey == gate.ApiKey).Select(o => o.Assets).Last()).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(1, gate.Exchange.NetworkCalls);
        Assert.Equal(["USDC"], Named());
        // Naming assets does not narrow what is stored: the catalogue covers every asset as before.
        Assert.Equal(["DOT", "USDT"], (await host.Accounts.GetAsync(Store, gate.Id))!.Catalogue.Select(n => n.Asset).Order(StringComparer.Ordinal));

        // An account that sells for something else than the store is asked about that.
        Assert.True((await host.Accounts.UpdateAsync(Store, gate.Id, new AccountUpdate { SettlementTarget = "DAI" })).Ok);
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, gate.Id));
        Assert.Equal(2, gate.Exchange.NetworkCalls);
        Assert.Equal(["DAI"], Named());

        // Once a payment was counted the account holds a pool of what was paid, and may come to send it as it is.
        host.OpenInvoice(Store, "inv-1");
        gate.Exchange.Put(host.Deposit("dep-1", 25m));
        await host.Reader.ReadAsync(new HistoryRead(gate.AccountKey, host.Now.AddHours(-1), host.Now, ["USDT"]));
        var counted = await host.DepositDecisions.AssignDepositAsync(Store, (await host.DepositAsync("dep-1")).Id, "inv-1");
        Assert.True(counted.Ok, counted.Error);
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, gate.Id));
        Assert.Equal(3, gate.Exchange.NetworkCalls);
        Assert.Equal(["DAI", "USDT"], Named());

        // An exchange whose one read says all there is to know is named nothing, as before.
        var binance = await host.AddAccountAsync(Store, "binance");
        Assert.Equal(1, binance.Exchange.NetworkCalls);
        Assert.All(host.Exchanges.Created.Where(o => o.Credentials.ApiKey == binance.ApiKey), o => Assert.Null(o.Assets));
    }
}
