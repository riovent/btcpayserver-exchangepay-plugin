using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Guide.Scenes;

/// <summary>
/// The pictures of the guide's parts "Settlement" and "Payouts": the Settlement page, the page of one run,
/// the page that sends payouts from an exchange account, and the pages of payout withdrawals. Each scene
/// is a test: it fills the example store, opens a page of the plugin the way a merchant would, checks
/// that the page shows what the guide says about the picture, and hands the page to <see cref="GuidePictures"/>.
/// <para>
/// Everything that moves money is timed with the database's clock, which a test cannot set. So the clock
/// of these scenes is the real one, and their pictures carry the day and the hour they were made.
/// </para>
/// </summary>
public sealed class SettlementScenes(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = GuideStore.StoreId;
    private const string S = ExchangePayConstants.DatabaseSchema;

    /// <summary>What one bitcoin brings in USDT in these scenes, at every exchange.</summary>
    private const decimal BitcoinPrice = 99880m;

    /// <summary>The trading fee of the pretend exchanges: a tenth of a percent of what a sale brings.</summary>
    private const decimal TradingFeeShare = 0.001m;

    /// <summary>The public prices a sale is planned and guarded with.</summary>
    private sealed class Prices : ISettlementPrices
    {
        public Task<decimal?> BidAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
            Task.FromResult<decimal?>(baseAsset == "BTC" ? BitcoinPrice : 1m);

        public Task<IReadOnlyList<decimal>> OtherBidsAsync(string exchangeId, string baseAsset, string quoteAsset, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<decimal>>([]);
    }

    // ---- The store ------------------------------------------------------------------------------------

    private async Task SyncAsync(TestHost host) =>
        host.Time.Now = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    /// <summary>
    /// The example store at the database's time, known to BTCPay Server, with its owner's name and with
    /// deposit addresses in the format of their networks.
    /// </summary>
    private async Task<GuideStore> StoreAsync()
    {
        var store = await GuideStore.CreateAsync(database, services => services.AddSingleton<ISettlementPrices>(new Prices()));
        var host = store.Host;
        await SyncAsync(host);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store, StoreName = "Example store" });
        host.Stores.Users[Store] = new Dictionary<string, string> { [Pages.UserId] = "owner@example.com" };
        PaymentScenes.GiveAddresses(store);
        foreach (var account in store.Accounts)
            GiveIds(account);
        return store;
    }

    /// <summary>
    /// The pretend exchange numbers its requests "sell-1", "withdraw-2", and a page shows that as the
    /// exchange's id. Here each request gets an id that looks like one of its exchange, before its answer
    /// leaves. The pretend exchange has no way to be told an id and a request's id is not to be changed
    /// once it is made, so the id is written through the property itself.
    /// </summary>
    private static void GiveIds(TestAccount account)
    {
        var id = typeof(FakeMoneyRequest).GetProperty(nameof(FakeMoneyRequest.Id))!;
        var count = 0;
        account.Exchange.Money.BeforeAnswer = request =>
        {
            if (request is not null)
                id.SetValue(request, IdOf(account.View.Exchange, request.Kind, ++count));
            return Task.CompletedTask;
        };
    }

    private static string IdOf(string exchange, string kind, int count) => (exchange, kind) switch
    {
        // Binance numbers its orders and names a withdrawal with 32 hex digits.
        ("binance", "sell") => (28457103926L + count).ToString(CultureInfo.InvariantCulture),
        ("binance", _) => "7213fea8e94b4a5593d507237e5a55" + count.ToString("x2", CultureInfo.InvariantCulture),
        // OKX gives an order a long number and a transfer or a withdrawal a short one.
        (_, "sell") => (2841907735016448000L + count * 4096L).ToString(CultureInfo.InvariantCulture),
        (_, "withdraw") => (118273450 + count * 7).ToString(CultureInfo.InvariantCulture),
        _ => (754147300 + count * 11).ToString(CultureInfo.InvariantCulture)
    };

    /// <summary>
    /// The merchant lets an account sell: the key gets the right to trade at the exchange, and the account
    /// is saved with selling allowed, which tests the key for it.
    /// </summary>
    private static async Task LetSellAsync(TestHost host, TestAccount account, bool tradingWallet)
    {
        account.Exchange.SupportsTrading = true;
        account.Exchange.HasSeparateTradingWallet = tradingWallet;
        account.Exchange.Permissions = new() { CanRead = true, CanTrade = true, CanWithdraw = account.Exchange.Permissions.CanWithdraw, IpRestricted = true };
        var saved = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate { MayTrade = true });
        Assert.True(saved.Ok, string.Join(" ", saved.Errors));
        // From here on the pretend exchange refuses a request whose step was not written down first.
        account.Exchange.Money.Database = host.Database;
        account.Exchange.Money.Price = BitcoinPrice;
    }

    /// <summary>
    /// The merchant lets an account withdraw, to the main account or, with <paramref name="payouts"/>, for
    /// payouts as well: the key gets the right at the exchange, and the account is saved with it allowed.
    /// </summary>
    private static async Task LetSendAsync(TestHost host, TestAccount account, bool payouts = false, params string[] networks)
    {
        account.Exchange.SupportsWithdrawal = true;
        account.Exchange.Permissions = new() { CanRead = true, CanTrade = account.Exchange.Permissions.CanTrade, CanWithdraw = true, IpRestricted = true };
        var saved = await host.Accounts.UpdateAsync(Store, account.Id, new AccountUpdate
        {
            MayWithdraw = true,
            PayPayouts = payouts ? true : null,
            ForwardNetworks = networks.Length > 0 ? networks : null
        });
        Assert.True(saved.Ok, string.Join(" ", saved.Errors));
        account.Exchange.Money.Database = host.Database;
    }

    /// <summary>
    /// The exchange says from which amount and with how many decimals it sends on each network, as a real
    /// one does. The pretend exchanges of the example store leave both out, and a payout is not planned
    /// on an account whose exchange does not say them.
    /// </summary>
    private static void NameWithdrawalRules(TestAccount account)
    {
        var networks = account.Exchange.ListNetworks();
        account.Exchange.ClearNetworks();
        foreach (var n in networks)
        {
            account.Exchange.Offer(n.Asset, n.NetworkId, n.Chain, n.MinDeposit, n.MemoRequired, n.DepositEnabled, n.WithdrawFee,
                withdrawMin: n.Asset == "BTC" ? 0.001m : 2m, withdrawPrecision: n.Asset == "BTC" ? 8 : 6, n.WithdrawEnabled, n.ChainName, n.AssetName,
                n.ExchangeAsset, n.Confirmations, n.ContractAddress, n.WithdrawMax);
        }
    }

    // ---- What happens in the store --------------------------------------------------------------------

    /// <summary>A payment of an invoice as its payer makes it.</summary>
    private sealed record Payment(string InvoiceId, decimal Price, string Asset, string NetworkId, decimal Amount, string DepositId, string TxId, string Status);

    /// <summary>The invoices of customers who stand at the checkout at the same moment and do not pay.</summary>
    private readonly Queue<string> _otherInvoices = new(["Bn5tH8wQzL3xVc7RkM2pYd", "Tg9cK4sWn6ZqJb2XfL8vRm", "Xr3mP7dYh5NwQe9TsB4kGz", "Lc6vJ2nRt8KxWq4ZgD9hMf"]);

    /// <summary>
    /// A payer pays an invoice on one account of the store, and the server reads the payment and credits
    /// it. An invoice gets the first account of the store's list that is free, so for a payment on a later
    /// account other customers hold the accounts before it; their invoices run out unpaid afterwards.
    /// </summary>
    private async Task PaidAsync(GuideStore store, TestAccount account, Payment payment)
    {
        var host = store.Host;
        var others = new List<ReservationData>();
        while (true)
        {
            var invoiceId = account.Id == store.Accounts[others.Count].Id ? payment.InvoiceId : _otherInvoices.Dequeue();
            host.Invoices.Set(host.OpenInvoice(Store, invoiceId, payment.Asset) with { Price = payment.Price, Currency = "USD", CreatedAt = host.Now });
            var held = await host.ReserveAsync(Store, invoiceId, payment.Asset, payment.NetworkId);
            if (invoiceId != payment.InvoiceId)
            {
                others.Add(held);
                continue;
            }
            Assert.Equal(account.Id, held.AccountId);
            var network = account.Exchange.ListNetworks().First(n => n.Asset == payment.Asset && n.NetworkId == payment.NetworkId);
            account.Exchange.Put(new DepositRecord
            {
                DepositId = payment.DepositId,
                Asset = payment.Asset,
                Chain = network.Chain,
                NetworkId = payment.NetworkId,
                Amount = payment.Amount,
                State = DepositState.Settled,
                RawStatus = payment.Status,
                TxId = payment.TxId,
                Address = held.Address,
                Timestamp = host.Now
            });
            account.Exchange.Money.SetBalance(payment.Asset, account.Exchange.Money.Balance(payment.Asset) + payment.Amount);
            break;
        }
        // The account is read for its waiting invoice a few seconds later.
        host.Advance(TimeSpan.FromSeconds(15));
        await host.WatchAsync();
        await SyncAsync(host);
        Assert.Equal(payment.InvoiceId, (await host.DepositAsync(payment.DepositId)).InvoiceId);
        host.SetStage(payment.InvoiceId, InvoiceStage.Settled);
        foreach (var other in others)
        {
            await host.Reservations.ReleaseAsync(other.Id);
            host.SetStage(other.InvoiceId, InvoiceStage.Expired);
        }
    }

    /// <summary>
    /// One pass of the settlement worker, at a moment when everything that waits for its time is due: the
    /// next lookup of a request, the next look at a pool, the next read of the main account's deposits.
    /// The database's clock cannot be moved, so the times are.
    /// </summary>
    private async Task PassAsync(TestHost host)
    {
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"SettlementSteps\" SET \"NextLookupAt\" = now() - interval '1 second' WHERE \"NextLookupAt\" IS NOT NULL; " +
            $"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"NextLookupAt\" = now() - interval '1 second' WHERE \"NextLookupAt\" IS NOT NULL; " +
            $"UPDATE \"{S}\".\"SettlementPools\" SET \"PlanAfter\" = now() - interval '1 second' WHERE \"Available\" > 0");
        await SyncAsync(host);
        host.Get<SettlementArrivals>().ReadAgain();
        await host.Get<SettlementWorker>().PassAsync();
    }

    /// <summary>
    /// Lets time pass. The database's clock cannot be moved, so every time the plugin has written is made
    /// earlier by the same span instead: what happened is that much longer ago, and what was due later is
    /// due that much sooner. The two tables whose rows the plugin never changes, the ledger's entries and
    /// the decisions, keep their times: a trigger refuses the change, and a scene does not go around it.
    /// </summary>
    private async Task LaterAsync(TimeSpan by)
    {
        var seconds = ((int)by.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        var statements = await database.ScalarAsync<string>(
            "SELECT string_agg(format('UPDATE %I.%I SET %s', table_schema, table_name, sets), '; ') FROM (" +
            $"SELECT c.table_schema, c.table_name, string_agg(format('%I = %I - interval ''{seconds} seconds''', c.column_name, c.column_name), ', ') AS sets " +
            "FROM information_schema.columns c JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name " +
            $"WHERE c.table_schema = '{S}' AND t.table_type = 'BASE TABLE' AND c.data_type = 'timestamp with time zone' " +
            "AND NOT EXISTS (SELECT 1 FROM information_schema.triggers g WHERE g.event_object_schema = c.table_schema " +
            "AND g.event_object_table = c.table_name AND g.event_manipulation = 'UPDATE') " +
            "GROUP BY c.table_schema, c.table_name) AS made");
        await database.ExecuteAsync(statements);
    }

    /// <summary>The exchange has sent the newest withdrawal it was asked for: it now lists it as done, with its transaction and its fee.</summary>
    private static FakeMoneyRequest Sends(TestAccount account, string txId, decimal fee)
    {
        var money = account.Exchange.Money;
        var withdrawal = money.Requests.Last(r => r.Kind == "withdraw");
        Assert.Equal(WithdrawalState.Pending, withdrawal.WithdrawalState);
        money.Change(withdrawal.ClientId, r =>
        {
            r.WithdrawalState = WithdrawalState.Completed;
            r.TxId = txId;
            r.Fee = fee;
        });
        // The pretend exchange takes the amount of a withdrawal from the balance when it is asked for; the fee leaves with it here.
        money.SetBalance(withdrawal.Asset, money.Balance(withdrawal.Asset) - fee);
        return withdrawal;
    }

    private static UIExchangePaySettlementController Settlement(TestHost host) =>
        Pages.Arm(new UIExchangePaySettlementController(host.Get<SettlementOverview>(), host.Get<SettlementDecisions>(),
            host.Get<SettlementLedger>(), new PlainLocalizer()), Store);

    private static UIExchangePayPayoutsController Payouts(TestHost host) =>
        Pages.Arm(new UIExchangePayPayoutsController(host.Get<PayoutPages>(), host.Get<PayoutWithdrawals>(), new PlainLocalizer()), Store);

    private static async Task<(SettlementPageViewModel Model, RenderedView Page)> SettlementPageAsync(TestHost host)
    {
        var controller = Settlement(host);
        var result = await controller.Settlement();
        return (Pages.Model<SettlementPageViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Settlement), result));
    }

    private static async Task<(SettlementRunViewModel Model, RenderedView Page)> RunPageAsync(TestHost host, string runId)
    {
        var controller = Settlement(host);
        var result = await controller.Run(runId);
        return (Pages.Model<SettlementRunViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Run), result));
    }

    /// <summary>What a table of facts says next to a label.</summary>
    private static string FactOf(RenderedView page, string table, string label) =>
        page.Parts(table + " tr").Single(row => row.Has("th") && row.TextOf("th") == label).TextOf("td");

    // ---- Settlement -----------------------------------------------------------------------------------

    /// <summary>The payment of 0.015 BTC for an invoice of 1500 USD, on the account that is to sell it.</summary>
    private static Payment Bitcoin(string depositId) => new("Jf2sN9cQe5UwGa8TzB4mKx", 1500m, "BTC", "bitcoin", 0.015m, depositId,
        "1f61ae843d5900a6771e4db0936ad0599f2664efaabb0603f227400fe4de6197", "2");

    private static SettlementSettings SellsForUsdt() => new()
    {
        Enabled = true,
        Convert = true,
        TargetAsset = "USDT",
        // A sale of 0.015 BTC is worth more than the largest sale a store starts with.
        MaxSaleValue = 2000m
    };

    [Fact]
    public async Task Settlement_run()
    {
        await using var store = await StoreAsync();
        var host = store.Host;
        // OKX keeps a trading wallet beside the funding wallet: a sale there is three requests.
        await LetSellAsync(host, store.OnlineShop, tradingWallet: true);
        store.OnlineShop.Exchange.Money.SaleFee = 0.015m * BitcoinPrice * TradingFeeShare;
        store.OnlineShop.Exchange.Money.SaleFeeAsset = "USDT";
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, SellsForUsdt(), Pages.UserId));

        await PaidAsync(store, store.OnlineShop, Bitcoin("118265031"));
        await PassAsync(host);

        var (list, _) = await SettlementPageAsync(host);
        var run = Assert.Single(list.History);
        Assert.Equal((SettlementRunState.Done, "Sold 0.015 BTC for 1498.2 USDT."), (run.State, run.Sentence));
        var (model, page) = await RunPageAsync(host, run.Id);
        Assert.Equal("Sale of 0.015 BTC", page.TextOf("h2"));
        Assert.Equal("Sold 0.015 BTC for 1498.2 USDT.", page.TextOf("#RunSentence"));
        Assert.Equal("Online shop (OKX)", FactOf(page, "#RunFacts", "Account"));
        Assert.Equal("USDT", FactOf(page, "#RunFacts", "Sold for"));
        Assert.Equal("99880", FactOf(page, "#RunFacts", "Planned with the price"));
        Assert.Contains("Reserved from the pool", page.TextsOf("#RunFacts th"));
        Assert.Equal(["Transfer to the trading wallet", "Sale", "Transfer back to the funding wallet"], model.Steps.Select(s => s.KindText));
        Assert.All(model.Steps, step => Assert.Equal(SettlementStepState.Done, step.State));
        Assert.Equal(3, page.Count("[id^='Step-']"));
        Assert.Equal("Done", FactOf(page, "#Step-2", "State"));
        // The trading fee was taken in USDT, so less than the sale brought goes back to the funding wallet.
        Assert.Equal("3. Transfer back to the funding wallet: 1496.7018 USDT", page.TextOf("#Step-3 h5"));

        GuidePictures.Save("settlement-run", page);
    }

    [Fact]
    public async Task Settlement_run_decide()
    {
        await using var store = await StoreAsync();
        var host = store.Host;
        // Binance sells from the wallet a payment arrives in: a sale there is one request.
        await LetSellAsync(host, store.ShopTill, tradingWallet: false);
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, SellsForUsdt(), Pages.UserId));
        await PaidAsync(store, store.ShopTill, Bitcoin("4071529336018731008"));

        // The order never reaches Binance, and the server cannot tell: all it gets is a timeout.
        store.ShopTill.Exchange.Money.Next(new MoneyScript
        {
            Outcome = MoneyOutcome.NotHappened,
            Error = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.GatewayTimeout, "-1007",
                "Timeout waiting for response from backend server. Send status unknown; execution status unknown.", outcomeUnknown: true)
        });
        await PassAsync(host);
        var (waiting, _) = await SettlementPageAsync(host);
        Assert.Equal(SettlementOverview.WaitingForExchangeText, Assert.Single(waiting.OpenRuns).Sentence);
        // Six minutes later the order is looked up once more, and Binance does not list it.
        await LaterAsync(MoneyRequests.UnknownNeedsPersonAfter + TimeSpan.FromMinutes(1));
        await PassAsync(host);

        var (list, _) = await SettlementPageAsync(host);
        var run = Assert.Single(list.OpenRuns);
        Assert.Equal(SettlementRunState.NeedsPerson, run.State);
        Assert.Equal(NeedsYouKind.Run, Assert.Single(list.NeedsYou).Kind);
        var (model, page) = await RunPageAsync(host, run.Id);
        Assert.Equal("Sale of 0.015 BTC", page.TextOf("h2"));
        Assert.StartsWith("Binance did not answer a sale of 0.015 BTC at ", page.TextOf("#RunSentence"));
        Assert.EndsWith(", and it cannot be found there. Nothing else is sent on this account until you say whether it happened.", page.TextOf("#RunSentence"));
        var step = Assert.Single(model.Steps);
        Assert.Equal(("Sale", SettlementStepState.Unknown), (step.KindText, step.State));
        Assert.Equal("No answer", FactOf(page, "#Step-1", "State"));
        Assert.Equal("The exchange's id of the request", page.TextOf("#Decide-1 label"));
        Assert.Equal(["It happened", "It did not happen"], page.TextsOf("#Decide-1 button"));

        GuidePictures.Save("settlement-run-decide", page);
    }

    /// <summary>
    /// A store that sells for USDT and sends the proceeds to its main account at Kraken, to addresses its
    /// owner confirms first. "Online shop" sold a payment in bitcoin and sent the USDT over Ethereum, the
    /// network its owner chose for it: the address was confirmed, the proof transfer arrived, and the rest
    /// followed. Then "Shop till" took 250 USDT. Its transfer is the first over Tron, so Kraken's address
    /// there was read and waits for the owner.
    /// </summary>
    private async Task SettlesAsync(GuideStore store)
    {
        var host = store.Host;
        await LetSellAsync(host, store.OnlineShop, tradingWallet: true);
        await LetSendAsync(host, store.OnlineShop, networks: "ethereum");
        await LetSellAsync(host, store.ShopTill, tradingWallet: false);
        await LetSendAsync(host, store.ShopTill);
        store.OnlineShop.Exchange.Money.SaleFee = 0.015m * BitcoinPrice * TradingFeeShare;
        store.OnlineShop.Exchange.Money.SaleFeeAsset = "USDT";
        var settings = SellsForUsdt();
        settings.Forward = true;
        settings.MainAccountId = store.MainAccount.Id;
        settings.ForwardAddressConfirmation = AddressConfirmation.Manual;
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, settings, Pages.UserId));

        // The sale, and the first look at where its proceeds go: Kraken's address on Ethereum is read.
        await PaidAsync(store, store.OnlineShop, Bitcoin("118265031"));
        await PassAsync(host);
        await PassAsync(host);
        var (read, _) = await SettlementPageAsync(host);
        var ethereum = Assert.Single(read.Destinations);
        Assert.True(ethereum.CanConfirm);

        // The owner compares the address with Kraken's website and confirms it with the amount the page proposes.
        var confirming = Settlement(host);
        Pages.Redirect(await confirming.ConfirmDestination(ethereum.Id, Digits.Plain(ethereum.ProofAmount!.Value), null), "Settlement");
        Assert.Equal("The address is confirmed. The first transfer to it is the small proof transfer.", Pages.StatusText(confirming));
        await PassAsync(host);
        var proof = Sends(store.OnlineShop, "0x47c352f47f1349178b1c5475526e5017d9f356c393904f51abb6008a4dbfe0fd", 3m);
        await PassAsync(host);
        Arrives(store, proof, "QZ7RHL4-KTDMPX-2NWV3B");
        await PassAsync(host);

        // The address is proven, and what is left in the pool follows.
        await PassAsync(host);
        var rest = Sends(store.OnlineShop, "0xb58bc460b8151a3a6f919f81e02b8ab01a6e914299b64ad9904ab8accfdd4bfd", 3m);
        Assert.NotSame(proof, rest);
        await PassAsync(host);
        Arrives(store, rest, "QC4WNP9-BXJHTL-7MRK2D");
        await PassAsync(host);

        await PaidAsync(store, store.ShopTill, new Payment("Rm8cV3xKq6TzNb2WpL9sJh", 250m, "USDT", "tron", 250m, "4071530198246531072",
            "de7d885c86b51344a7753077d1daaaf485845d081b51c5bff36b83b7b36ff362", "1"));
        await PassAsync(host);
        await PassAsync(host);
    }

    /// <summary>Kraken lists a transfer as a deposit of the main account: the same transaction, the amount that was sent.</summary>
    private static void Arrives(GuideStore store, FakeMoneyRequest withdrawal, string depositId)
    {
        var main = store.MainAccount.Exchange;
        var network = main.ListNetworks().First(n => n.Asset == withdrawal.Asset && main.Address(n.Asset, n.Chain).Address == withdrawal.Address);
        main.Put(new DepositRecord
        {
            DepositId = depositId,
            Asset = withdrawal.Asset,
            Chain = network.Chain,
            NetworkId = network.NetworkId,
            Amount = withdrawal.Amount,
            State = DepositState.Settled,
            RawStatus = "Success",
            TxId = withdrawal.TxId,
            Address = withdrawal.Address,
            Timestamp = store.Host.Now
        });
    }

    [Fact]
    public async Task Settlement_page()
    {
        await using var store = await StoreAsync();
        var host = store.Host;
        await SettlesAsync(store);

        var (model, page) = await SettlementPageAsync(host);
        Assert.True(page.Has("#SettleNow"));
        Assert.True(page.Has("#Pause"));
        Assert.StartsWith("Payments are sold for USDT on the account that received them.", page.TextOf("#SettlementOn"));
        var needs = Assert.Single(model.NeedsYou);
        Assert.Equal((NeedsYouKind.Destination, "The address of USDT on Tron (TRC20) at Main account waits for you to confirm it."), (needs.Kind, needs.Sentence));
        Assert.Equal([("Online shop", "BTC", 0m), ("Online shop", "USDT", 0m), ("Shop till", "USDT", 250m)],
            model.Pools.Select(p => (p.AccountLabel, p.Asset, p.Available)).OrderBy(p => p.AccountLabel).ThenBy(p => p.Asset));
        Assert.Equal(2, model.Destinations.Count);
        Assert.Empty(model.OpenRuns);
        Assert.Empty(model.AwaitedRuns);
        Assert.Equal(["Sent 1481.7018 USDT.", "Sent 9 USDT.", "Sold 0.015 BTC for 1498.2 USDT."], model.History.Select(r => r.Sentence));
        Assert.Equal(["Needs you", "Pools", "Destinations", "Runs"], page.TextsOf("h3"));

        GuidePictures.Save("settlement-page", page, width: 1100);
    }

    [Fact]
    public async Task Settlement_destinations()
    {
        await using var store = await StoreAsync();
        var host = store.Host;
        await SettlesAsync(store);

        var (model, page) = await SettlementPageAsync(host);
        Assert.Equal("Settled funds are sent to the main account Main account, only to addresses confirmed here.", page.TextOf("#ForwardOn"));
        var tron = model.Destinations.Single(d => d.Network.StartsWith("Tron", StringComparison.Ordinal));
        Assert.Equal(("USDT", "Read from Kraken. Compare it with the address the exchange's website shows, then confirm.", true),
            (tron.Asset, tron.Sentence, tron.CanConfirm));
        var row = page.Part("#Destination-" + tron.Id);
        Assert.Equal("Proof transfer", row.TextOf("label"));
        Assert.Equal("Confirm the address", row.TextOf("button"));
        var ethereum = model.Destinations.Single(d => d.Network.StartsWith("Ethereum", StringComparison.Ordinal));
        Assert.StartsWith("Proven by a transfer on ", ethereum.Sentence);
        Assert.False(ethereum.CanConfirm);
        Assert.NotNull(ethereum.LastArrivalAt);

        // The picture is the part "Destinations": what stands before its heading and after its table is left out.
        GuidePictures.Save("settlement-destinations", page,
            drop: $".sticky-header | #SectionNav | :has(~ #{SettlementPageViewModel.DestinationsFragment}) | div:has(> #DestinationsTable) ~ *", width: 1100);
    }

    // ---- Payouts --------------------------------------------------------------------------------------

    /// <summary>The first payout of the scenes: 250 USDT to an address on Tron.</summary>
    private const string Payout = "3Wk8qTzH5nVxLc2RmYb9JdGfPs4A";
    private const string Recipient = "TD49Sd5j2rEKvdbeMxmgK9uZFMBmPDdYzE";

    /// <summary>"Online shop" at OKX pays the store's payouts, and holds USDT nothing else claims.</summary>
    private static async Task PaysPayoutsAsync(GuideStore store)
    {
        NameWithdrawalRules(store.OnlineShop);
        await LetSendAsync(store.Host, store.OnlineShop, payouts: true);
        store.OnlineShop.Exchange.Money.SetBalance("USDT", 3240.5m);
    }

    private static async Task<RenderedView> SendPageAsync(TestHost host, params string[] payoutIds)
    {
        var controller = Payouts(host);
        return await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayPayoutsController.Send), await controller.Send(payoutIds));
    }

    /// <summary>
    /// What a browser posts from the Send page as it was rendered: the hidden figures, the account that is
    /// chosen and the boxes that are ticked, under the names the page gave them.
    /// </summary>
    private static PayoutSendInput Posted(RenderedView page)
    {
        var input = new PayoutSendInput();
        PayoutSendItemInput Item(string index)
        {
            var i = int.Parse(index, CultureInfo.InvariantCulture);
            while (input.Payouts.Count <= i)
                input.Payouts.Add(new PayoutSendItemInput());
            return input.Payouts[i];
        }
        foreach (var field in page.Parts("#SendForm input[name]"))
        {
            var name = field.Attribute("name")!;
            var value = field.Attribute("value");
            if (name == "__RequestVerificationToken" || field.Attribute("type") is "radio" or "checkbox" && field.Attribute("checked") is null)
                continue;
            var offered = Regex.Match(name, @"^Payouts\[(\d+)\]\.Offers\[(\d+)\]\.(\w+)$");
            if (offered.Success)
            {
                var offers = Item(offered.Groups[1].Value).Offers;
                var j = int.Parse(offered.Groups[2].Value, CultureInfo.InvariantCulture);
                while (offers.Count <= j)
                    offers.Add(new PayoutSendOfferInput());
                switch (offered.Groups[3].Value)
                {
                    case "AccountId": offers[j].AccountId = value; break;
                    case "Fee": offers[j].Fee = value; break;
                    case "Total": offers[j].Total = value; break;
                    default: Assert.Fail("The form posts a field the scenes do not know: " + name); break;
                }
                continue;
            }
            var own = Regex.Match(name, @"^Payouts\[(\d+)\]\.(\w+)$");
            Assert.True(own.Success, "The form posts a field the scenes do not know: " + name);
            var payout = Item(own.Groups[1].Value);
            switch (own.Groups[2].Value)
            {
                case "PayoutId": payout.PayoutId = value; break;
                case "Amount": payout.Amount = value; break;
                case "Destination": payout.Destination = value; break;
                case "AccountId": payout.AccountId = value; break;
                case "LookedAtHistory": payout.LookedAtHistory = value == "true"; break;
                default: Assert.Fail("The form posts a field the scenes do not know: " + name); break;
            }
        }
        return input;
    }

    /// <summary>
    /// A person chooses an approved payout on BTCPay Server's payouts page, presses "Send" there, looks at
    /// the plugin's page and presses its button. The id of the withdrawal that was written comes back.
    /// </summary>
    private static async Task<string> SendAsync(TestHost host, string payoutId, decimal amount, string address)
    {
        host.Payouts.Put(Store, payoutId, "USDT", amount, "tron:" + address);
        var page = await SendPageAsync(host, payoutId);
        var controller = Payouts(host);
        var sent = Pages.Redirect(await controller.SendPayouts(Posted(page)), nameof(UIExchangePayPayoutsController.Withdrawal));
        Assert.Equal("The withdrawal is written and is sent now.", Pages.StatusText(controller));
        return (string)sent.RouteValues!["rowId"]!;
    }

    private static async Task<(PayoutWithdrawalViewModel Model, RenderedView Page)> WithdrawalPageAsync(TestHost host, string rowId)
    {
        var controller = Payouts(host);
        var result = await controller.Withdrawal(rowId);
        return (Pages.Model<PayoutWithdrawalViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayPayoutsController.Withdrawal), result));
    }

    /// <summary>The request reaches nobody, and the server cannot tell: OKX's gateway answers that it took too long.</summary>
    private static MoneyScript NoAnswer() => new()
    {
        Outcome = MoneyOutcome.NotHappened,
        Error = new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.GatewayTimeout, "50004", "API endpoint request timeout.", outcomeUnknown: true)
    };

    [Fact]
    public async Task Payout_send()
    {
        await using var store = await StoreAsync();
        var host = store.Host;
        await PaysPayoutsAsync(store);
        // Only OKX and WhiteBIT say how they take a withdrawal's fee, so of the example store only "Online
        // shop" can pay a payout. The picture is of a choice between two accounts: a second one is added here.
        var second = await host.AddAccountAsync(Store, "whitebit", label: "Back office", configure: fake =>
        {
            fake.Offer("USDT", "tron", "TRC20", minDeposit: 1m, withdrawFee: 1m, withdrawMin: 2m, withdrawPrecision: 6, chainName: "TRC20", assetName: "Tether US", confirmations: 20);
            fake.SupportsWithdrawal = true;
            fake.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = true, IpRestricted = true };
        });
        await LetSendAsync(host, second, payouts: true);
        second.Exchange.Money.SetBalance("USDT", 1820m);
        host.Payouts.Put(Store, Payout, "USDT", 250m, "tron:" + Recipient);

        var controller = Payouts(host);
        var result = await controller.Send([Payout]);
        var payout = Assert.Single(Pages.Model<PayoutSendViewModel>(result).Payouts);
        Assert.Null(payout.Reason);
        Assert.Equal([(second.Id, 1m, 251m), (store.OnlineShop.Id, 1.5m, 251.5m)], payout.Offers.Select(o => (o.AccountId, o.Fee, o.Total)));
        Assert.Equal(second.Id, payout.ChosenAccountId);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayPayoutsController.Send), result);
        Assert.Equal("Send from an exchange account", page.TextOf("h2"));
        Assert.Contains("New: tested against simulated exchanges only.", page.TextOf("#PayoutsExperimental"));
        Assert.Contains("The recipient receives exactly the payout's amount.", page.TextOf("#WhoPays"));
        Assert.Equal(Payout, FactOf(page, "#Payout-0 table", "Payout"));
        Assert.Equal("250 USDT", FactOf(page, "#Payout-0 table", "The recipient receives"));
        Assert.Equal("Tron (TRC20)", FactOf(page, "#Payout-0 table", "Network"));
        Assert.Equal(Recipient, FactOf(page, "#Payout-0 table", "Address"));
        Assert.Contains("Back office (WhiteBIT): fee 1 USDT, 251 USDT leaves the account.", page.TextOf("#Payout-0"));
        Assert.Contains("Online shop (OKX): fee 1.5 USDT, 251.5 USDT leaves the account.", page.TextOf("#Payout-0"));
        Assert.Equal(second.Id, page.Attribute("#Payout-0 input[type=radio][checked]", "value"));
        Assert.Equal("Send 1 payout", page.TextOf("#Send"));

        GuidePictures.Save("payout-send", page);
    }

    [Fact]
    public async Task Payout_withdrawal()
    {
        await using var store = await StoreAsync();
        var host = store.Host;
        await PaysPayoutsAsync(store);
        var rowId = await SendAsync(host, Payout, 250m, Recipient);
        await PassAsync(host);
        Sends(store.OnlineShop, "55fc2d9d56ba1f4197aad08ce84ad8eb1877d9be19e0a868d4d2b0e00eba9a0b", 1.5m);
        await PassAsync(host);

        var (model, page) = await WithdrawalPageAsync(host, rowId);
        Assert.Equal(PayoutWithdrawalState.Completed, model.State);
        Assert.Equal(PayoutState.Completed, host.Payouts[Payout].State);
        Assert.Equal("Payout of 250 USDT", page.TextOf("h2"));
        Assert.Equal("Sent", page.TextOf("#WithdrawalState"));
        Assert.Equal("Sent 250 USDT.", page.TextOf("#WithdrawalSentence [data-sensitive]"));
        Assert.Equal(["Payout", "In BTCPay", "The recipient receives", "Sent to", "Paid from", "Asked of the exchange", "Fee that was confirmed",
            "Confirmed to leave the account", "Left the account", "Started by", "Started", "Ended"], page.TextsOf("#WithdrawalFacts th"));
        Assert.Equal("Completed", FactOf(page, "#WithdrawalFacts", "In BTCPay"));
        Assert.Equal("Online shop (OKX)", FactOf(page, "#WithdrawalFacts", "Paid from"));
        Assert.Equal("251.5 USDT", FactOf(page, "#WithdrawalFacts", "Left the account"));
        Assert.Contains("The exchange's id", page.TextsOf("#Request th"));
        Assert.Contains("Open in the block explorer", page.TextOf("#Request"));

        GuidePictures.Save("payout-withdrawal", page);
    }

    [Fact]
    public async Task Payout_withdrawal_decide()
    {
        await using var store = await StoreAsync();
        var host = store.Host;
        await PaysPayoutsAsync(store);
        var rowId = await SendAsync(host, Payout, 250m, Recipient);
        store.OnlineShop.Exchange.Money.Next(NoAnswer());
        await PassAsync(host);
        Assert.Equal(SettlementOverview.WaitingForExchangeText, (await WithdrawalPageAsync(host, rowId)).Model.Sentence);
        // Six minutes later the withdrawal is looked up, and OKX does not list it. Six minutes after that it
        // is looked up again, with the same answer: the page then says what the two lookups and the balance showed.
        await LaterAsync(MoneyRequests.UnknownNeedsPersonAfter + TimeSpan.FromMinutes(1));
        await PassAsync(host);
        await LaterAsync(MoneyRequests.UnknownNeedsPersonAfter + TimeSpan.FromMinutes(1));
        await PassAsync(host);

        var (model, page) = await WithdrawalPageAsync(host, rowId);
        Assert.Equal(PayoutWithdrawalState.Unknown, model.State);
        Assert.Equal("No answer", page.TextOf("#WithdrawalState"));
        Assert.StartsWith("OKX did not answer a withdrawal of 250 USDT at ", model.Sentence);
        Assert.EndsWith(", and it cannot be found there. Nothing else is sent on this account until you say whether it happened.", model.Sentence);
        Assert.Contains("Open the withdrawal history of OKX and look for 250 USDT at about ", page.TextOf("#HappenedForm"));
        Assert.Equal("The exchange's id of the withdrawal", page.TextOf("#HappenedForm label"));
        Assert.Equal("It happened", page.TextOf("#Happened"));
        Assert.StartsWith("If the withdrawal did happen and you send this payout again, the recipient is paid twice.", page.TextOf("#WentNowhere"));
        Assert.StartsWith("OKX did not list this withdrawal at ", page.TextOf("#Evidence"));
        Assert.EndsWith(PayoutWithdrawals.BalanceNotLowerText, page.TextOf("#Evidence"));
        Assert.Equal("It did not happen", page.TextOf("#DidNotHappen"));

        // The picture is of the decisions: the table of facts above the request is left out. So is the list of
        // decisions under it, whose one line, the press on Send, keeps the real time while the rest was made older.
        GuidePictures.Save("payout-withdrawal-decide", page, drop: "#WithdrawalFacts | h3:has(+ #Decisions) | #Decisions");
    }

    [Fact]
    public async Task Payout_withdrawals()
    {
        await using var store = await StoreAsync();
        var host = store.Host;
        await PaysPayoutsAsync(store);
        var money = store.OnlineShop.Exchange.Money;

        // The first payout is sent.
        await SendAsync(host, Payout, 250m, Recipient);
        await PassAsync(host);
        Sends(store.OnlineShop, "55fc2d9d56ba1f4197aad08ce84ad8eb1877d9be19e0a868d4d2b0e00eba9a0b", 1.5m);
        await PassAsync(host);
        // OKX refuses the second one.
        money.Next(new MoneyScript
        {
            Outcome = MoneyOutcome.Refused,
            Error = new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.OK, "58207", "Withdrawal address isn't on the verified address list.")
        });
        await SendAsync(host, "8Hc5nRt2WqZxK7mLvB4dYfJg9PsE", 80m, "THFKLQhEpuxb7YjRxTR3BwSQxKrsCy4msi");
        await PassAsync(host);
        // OKX takes the third one and has not sent it yet.
        var accepted = await SendAsync(host, "5Tz9wKc3VnHq8RxM2bLdJ7YfGpAs", 120m, "TGsGtsxgJda1MBn4597kMeX8xpgpgtYDGA");
        await PassAsync(host);
        // The fourth one gets no answer, and six minutes later OKX does not list it.
        money.Next(NoAnswer());
        var unanswered = await SendAsync(host, "6Qm4xJd8LsWv2TnZ7cKhR9BfYgPe", 250m, "TGs7M4okKm7nhwFfFhULm8xzznr52vKH3v");
        await PassAsync(host);
        await LaterAsync(MoneyRequests.UnknownNeedsPersonAfter + TimeSpan.FromMinutes(1));
        await PassAsync(host);
        // The fifth one was confirmed just now.
        var waiting = await SendAsync(host, "9Vb3hLq7NxKc5WmT2zRdJ8YfGsAp", 45m, "TGateFdWiDbfA6WYBEvNh82PiR7FpEG1XJ");
        await PassAsync(host);

        var controller = Payouts(host);
        var result = await controller.Withdrawals();
        var model = Pages.Model<PayoutWithdrawalsViewModel>(result);
        Assert.Equal(unanswered, Assert.Single(model.NeedsYou).Id);
        Assert.Equal([(accepted, PayoutWithdrawalState.Accepted, "Sending 120 USDT."), (unanswered, PayoutWithdrawalState.Unknown, model.NeedsYou[0].Sentence),
            (waiting, PayoutWithdrawalState.Queued, PayoutWithdrawals.WaitsForHoldText)], model.Open.Select(w => (w.Id, w.State, w.Sentence)));
        Assert.Equal([(PayoutWithdrawalState.Refused, "Withdrawal address isn't on the verified address list."), (PayoutWithdrawalState.Completed, "Sent 250 USDT.")],
            model.Ended.Select(w => (w.State, w.Sentence)));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayPayoutsController.Withdrawals), result);
        Assert.StartsWith("OKX did not answer a withdrawal of 250 USDT at ", page.TextOf("#NeedsYou"));
        Assert.Equal("Look at it", page.TextOf("#NeedsYou a"));
        Assert.Equal(["Needs you", "Withdrawals"], page.TextsOf("h3"));
        Assert.Equal(["Accepted by the exchange", "No answer", "Waits to be sent", "Refused by the exchange", "Sent"], page.TextsOf("table .badge"));
        var fields = page.TextsOf("#PayoutsFilter label");
        Assert.Equal(["State", "Asset", "Payout id"], fields.Where(field => !field.StartsWith("Ended, ")));
        Assert.Equal(2, fields.Count(field => field.StartsWith("Ended, ")));

        GuidePictures.Save("payout-withdrawals", page, width: 1100);
    }
}
