using BTCPayServer.Data;
using BTCPayServer.Models.InvoicingModels;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Rating;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Rates;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using ExchangePay.Core.Reservations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Guide.Scenes;

/// <summary>
/// The pictures of the guide's part "Taking payments": the Deposits page, the page of one deposit, the
/// page that asks before a deposit is credited by hand, and the table the plugin adds to BTCPay Server's
/// invoice page. Each scene is a test: it fills the example store, opens a page of the plugin the way a
/// merchant would, checks that the page shows what the guide says about the picture, and hands the page
/// to <see cref="GuidePictures"/>.
/// </summary>
public sealed class PaymentScenes(TestDatabase database) : IClassFixture<TestDatabase>
{
    /// <summary>The invoice of the example store that ran out before its payer sent the money.</summary>
    private const string ExpiredInvoice = "Hq4vT8nKxZ2mWpL7cRd9sY";

    /// <summary>The transaction of the payment that came two days after its invoice had ended.</summary>
    private const string LateTransaction = "5e1c9a7b3d2f4860a1b2c3d4e5f60718293a4b5c6d7e8f9012a3b4c5d6e7f809";

    /// <summary>The transaction with which the merchant moved money of their own into the account at OKX.</summary>
    private const string OwnTransaction = "0x7c4e19b2a6d35f8091e2c3b4a5d6f708192a3b4c5d6e7f8091a2b3c4d5e6f701";

    private static UIExchangePayDepositsController Deposits(TestHost host) =>
        Pages.Arm(new UIExchangePayDepositsController(host.DepositQueries, host.DepositDecisions, host.Accounts, host.Reader, host.Invoices, host.Assets, host.Time,
            host.Names, new PlainLocalizer()), GuideStore.StoreId, Shop());

    /// <summary>The store as BTCPay Server knows it: it takes USDT, USDC and BTC through the plugin.</summary>
    private static StoreData Shop()
    {
        var store = new StoreData { Id = GuideStore.StoreId, StoreName = "Example store" };
        foreach (var asset in new[] { "USDT", "USDC", "BTC" })
            store.SetPaymentMethodConfig(ExchangePayAssets.GetPaymentMethodId(asset), new JObject());
        return store;
    }

    /// <summary>
    /// The deposit addresses of the example store's accounts: invented, and in the format of their network,
    /// because a picture shows the address a payment went to.
    /// </summary>
    internal static void GiveAddresses(GuideStore store)
    {
        Give(store.ShopTill, "TRRSDP2inUFD3R1NEPiJPCGEK7j6mQBjyh", "0x2b3447d0c6648b9f7decd644b4bd4a75d565d98d", "bc1qmsau33mjpcr3y8xkzwrnf79zltketw2x84r5eu");
        Give(store.OnlineShop, "TEdUHhxe4FvNNYbqM73VXNkUdi7eshhFjU", "0x2e923d5920a94b470b69692299cf7fe941f232b2", "bc1qsel73ce8kklpc6guplrnj4rzyas2pzlpgq3dh2");
        Give(store.SecondTill, "TYWtUewAhpTZe7TTyaS7RQh1L3cmQNVCnE", "0xb62a71eb348eb1b3e986e0f653e905cd93093a9a", "bc1q9p9tj7jkff7ls5qfuqc4d2d774k52qjuj0ezug");
        Give(store.MainAccount, "TXkisx3VS7PHuymibmJpLnnDmk3sqnzCTQ", "0xea2ce5dce2497a415b7dda93e31373dc47895bf1", "bc1qt6szrhzn5e59yzkr5a0nlg7jjfqaamrwm80924");
    }

    private static void Give(TestAccount account, string tron, string ethereum, string bitcoin) =>
        account.Exchange.AddressFor = (asset, chain) =>
        {
            var network = account.Exchange.ListNetworks().First(n => n.Asset == asset && n.Chain == chain);
            return new DepositAddress
            {
                Asset = asset,
                Chain = chain,
                NetworkId = network.NetworkId,
                Address = network.NetworkId switch
                {
                    "tron" => tron,
                    "ethereum" => ethereum,
                    "bitcoin" => bitcoin,
                    _ => throw new InvalidOperationException($"The scenes have no address for {asset} on {network.NetworkId}.")
                }
            };
        };

    /// <summary>
    /// Two deposits that no invoice was credited with. An invoice of 25 USD asked for USDT on "Shop till",
    /// ran out unpaid, and its payer sent the 25 USDT two days after BTCPay Server had stopped watching it.
    /// And the merchant moved 500 USDT of their own into "Online shop". The server reads an account by
    /// itself only while an invoice can be paid there, so both are found when the merchant reads the accounts.
    /// </summary>
    private async Task<(DepositData Late, DepositData Own)> TwoToDecideAsync(GuideStore store)
    {
        var host = store.Host;
        GiveAddresses(store);
        host.Invoices.Set(host.OpenInvoice(GuideStore.StoreId, ExpiredInvoice) with { Price = 25m, Currency = "USD", CreatedAt = host.Now });
        var reservation = await host.ReserveAsync(GuideStore.StoreId, ExpiredInvoice);
        Assert.Equal(store.ShopTill.Id, reservation.AccountId);
        host.Advance(TimeSpan.FromMinutes(15));
        await host.Reservations.ReleaseAsync(reservation.Id);
        host.SetStage(ExpiredInvoice, InvoiceStage.Expired);

        host.Time.Now = reservation.LateUntil.AddDays(2).AddMinutes(27);
        store.ShopTill.Exchange.Put(new DepositRecord
        {
            DepositId = "4071382956120448512",
            Asset = "USDT",
            Chain = "TRX",
            NetworkId = "tron",
            Amount = 25m,
            State = DepositState.Settled,
            RawStatus = "1",
            TxId = LateTransaction,
            Address = reservation.Address,
            Timestamp = host.Now.AddMinutes(-41)
        });
        store.OnlineShop.Exchange.Put(new DepositRecord
        {
            DepositId = "118264977",
            Asset = "USDT",
            Chain = "USDT-ERC20",
            NetworkId = "ethereum",
            Amount = 500m,
            State = DepositState.Settled,
            RawStatus = "2",
            TxId = OwnTransaction,
            Address = "0x2e923d5920a94b470b69692299cf7fe941f232b2",
            Timestamp = host.Now.AddHours(-3)
        });
        Pages.Redirect(await Deposits(host).Look(store.OnlineShop.Id, "USDT", 1), "Deposits");
        host.Advance(TimeSpan.FromMinutes(2));
        Pages.Redirect(await Deposits(host).Look(store.ShopTill.Id, "USDT", 1), "Deposits");
        host.Advance(TimeSpan.FromMinutes(3));
        return (await host.DepositAsync("4071382956120448512"), await host.DepositAsync("118264977"));
    }

    [Fact]
    public async Task Deposits_to_decide()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        await TwoToDecideAsync(store);

        var controller = Deposits(host);
        var result = await controller.Deposits();
        var model = Pages.Model<DepositsViewModel>(result);
        Assert.Equal((2, 0, 0, 0, 0), (model.OpenCount, model.AsideCount, model.CreditedCount, model.UnwrittenCount, model.UnfinishedCount));
        Assert.Equal(["Shop till", "Online shop"], model.Deposits.Select(d => d.AccountLabel));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Deposits), result);
        Assert.Equal(["To decide (2)", "Set aside (0)", "With an invoice (0)", "Waiting for their payment (0)", "Waiting for the exchange (0)"],
            page.TextsOf("#DepositLists a"));
        // The first heading carries BTCPay Server's switch between a date and "how long ago".
        Assert.StartsWith("First read", page.TextsOf("#DepositRows thead th")[0]);
        Assert.Equal(["Account", "Amount", "Network", "At the exchange", "Why no invoice was credited", "Actions"],
            page.TextsOf("#DepositRows thead th").Skip(1));
        Assert.Equal(2, page.Count("#DepositRows tbody tr"));
        Assert.Contains("25 USDT", page.Text);
        Assert.Contains("Decide", page.TextOf("#DepositRows"));

        // Without scripts the page names the time zone twice: once for the script to fill in, once for a browser without scripts.
        GuidePictures.Save("deposits-to-decide", page, drop: "#FilterZone noscript", width: 1100);
    }

    [Fact]
    public async Task Deposit_page()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        var (late, _) = await TwoToDecideAsync(store);

        var controller = Deposits(host);
        var result = await controller.Deposit(late.Id);
        var model = Pages.Model<DepositViewModel>(result);
        Assert.Equal((25m, "USDT", "Shop till"), (model.Deposit.Amount, model.Deposit.Asset, model.Deposit.AccountLabel));
        Assert.Equal(ExpiredInvoice, Assert.Single(model.Candidates).InvoiceId);
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Deposit), result);
        Assert.Equal("Deposit of 25 USDT", page.TextOf("h2"));
        Assert.Equal(["Amount", "Account", "Network", "At the exchange", "The exchange's time", "First read here", "Last read here",
            "The exchange's deposit id", "Transaction", "Paid to"], page.TextsOf("#DepositFacts th"));
        Assert.StartsWith("Received: the exchange counts it as final.", page.TextOf("#DepositState"));
        Assert.StartsWith("Why no invoice was credited:", page.TextOf("#DepositReason"));
        Assert.Equal(["Credit it to an invoice", "Ask the exchange again", "Not a payment"], page.TextsOf("h3"));
        Assert.Contains("Choose", page.TextOf("#DepositCandidates"));

        GuidePictures.Save("deposit-page", page, width: 1100);
    }

    [Fact]
    public async Task Deposit_credit_confirm()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        var (late, _) = await TwoToDecideAsync(store);

        var controller = Deposits(host);
        var result = await controller.Assign(late.Id, ExpiredInvoice);
        var model = Pages.Model<AssignDepositViewModel>(result);
        Assert.Equal((ExpiredInvoice, InvoiceStage.Expired, 25m, "USD"), (model.InvoiceId, model.Stage, model.Price, model.Currency));
        var page = await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePayDepositsController.Assign), result);
        Assert.Equal($"Credit the deposit to invoice {ExpiredInvoice}?", page.TextOf("h2"));
        Assert.Contains("BTCPay Server does not reopen an expired invoice", page.TextOf(".alert-warning"));
        Assert.Contains("The whole deposit goes to this one invoice", page.Text);
        Assert.Contains("Credit the deposit to this invoice", page.Text);
        Assert.Contains("Back, without crediting", page.Text);
        // Asking changed nothing: the deposit still waits, and no payment was written.
        Assert.Null((await host.DepositAsync(late.DepositId)).InvoiceId);
        Assert.Empty(host.Payments.Added);

        GuidePictures.Save("deposit-credit-confirm", page);
    }

    // ---- The table on BTCPay Server's invoice page -------------------------------------------------

    private const string InvoiceTable = "/Views/Shared/ExchangePay/ViewExchangePayPaymentData.cshtml";

    /// <summary>The invoice of 25 USD that was paid in time.</summary>
    private const string PaidInvoice = "Kp9wR3tYhN6vBq2LxZc8mD";

    /// <summary>The invoice of 50 USD whose two halves both came after it had run out.</summary>
    private const string LateInvoice = "Vd3nJ7sQfW5bGx9TzM2cLr";

    /// <summary>A deposit of USDT on Tron as Binance reports it for "Shop till": final, with its transaction and the address it went to.</summary>
    private static DepositRecord TronDeposit(TestHost host, string id, decimal amount, string txId, string address) => new()
    {
        DepositId = id,
        Asset = "USDT",
        Chain = "TRX",
        NetworkId = "tron",
        Amount = amount,
        State = DepositState.Settled,
        RawStatus = "1",
        TxId = txId,
        Address = address,
        Timestamp = host.Now
    };

    /// <summary>
    /// The payment as BTCPay Server keeps it and hands it to the table. The plugin wrote it through its
    /// payment recorder; the steps here are the ones of the recorder that writes into BTCPay Server
    /// (BTCPayPaymentRecorder.AddAsync): the address, the amount, the decimals of the invoice's prompt, the
    /// status and the details go over unchanged.
    /// </summary>
    private static PaymentEntity AsBTCPayKeepsIt(TestHost host, DepositPayment payment) => new()
    {
        Id = payment.PaymentId,
        PaymentMethodId = new PaymentMethodId(payment.PaymentMethodId),
        Currency = payment.Asset,
        Value = payment.Amount,
        Divisibility = ExchangePayPromptService.DivisibilityFor(host.Assets.Catalog.Find(payment.Asset)!, MatchMode.ReservedAddress),
        Status = payment.Status switch
        {
            RecordedPaymentStatus.Settled => PaymentStatus.Settled,
            RecordedPaymentStatus.Unaccounted => PaymentStatus.Unaccounted,
            _ => PaymentStatus.Processing
        },
        Destination = payment.Destination,
        Details = ExchangePayJson.ToToken(payment.Details)
    };

    /// <summary>
    /// The table "Exchange deposits" as BTCPay Server draws it on the page of an invoice: the plugin's view,
    /// handed the invoice's payments, with BTCPay Server's own formatter and the plugin's payment methods.
    /// </summary>
    private static async Task<RenderedView> InvoiceTableAsync(TestHost host, string invoiceId)
    {
        var payments = host.Payments.Payments.Values.Where(p => p.InvoiceId == invoiceId).OrderBy(p => p.ReceivedAt)
            .Select(p => AsBTCPayKeepsIt(host, p)).ToList();
        // The currencies BTCPay Server knows, and the plugin's assets the way the plugin registers them.
        var currencies = new CurrencyNameTable(
        [
            new AssemblyCurrencyDataProvider(typeof(BidAsk).Assembly, "BTCPayServer.Rating.Currencies.json"),
            new InMemoryCurrencyDataProvider(host.Assets.All
                .Select(asset => new CurrencyData { Code = asset.Code, Name = asset.Name, Divisibility = asset.Decimals, Crypto = true })
                .ToArray())
        ], NullLogger<CurrencyNameTable>.Instance);
        await currencies.ReloadCurrencyData(TestContext.Current.CancellationToken);
        // The payment methods of the plugin, one for each asset. The table asks them to read a payment's details.
        var handlers = new PaymentMethodHandlerDictionary(host.Assets.All.Select(asset => (IPaymentMethodHandler)new ExchangePayPaymentMethodHandler(
            asset, host.Settings, null!, host.Get<RemovalState>(), NullLogger<ExchangePayPaymentMethodHandler>.Instance)));
        using var renderer = new ViewRenderer(services =>
        {
            services.AddSingleton(handlers);
            services.AddSingleton(new DisplayFormatter(currencies));
            services.AddSingleton(host.Names);
        });
        // BTCPay Server's page of an invoice is not the plugin's: one of the plugin's own controllers lends its request.
        var controller = Pages.Arm(new UIExchangePayOverviewController(host.Overview, host.Accounts, host.Settings, host.RateCheck,
            host.Assets, ExchangePayDefaultRules.Build(host.Assets.All, []), ExchangePayDefaultRules.Others.None,
            host.Logs.For<UIExchangePayOverviewController>(), host.Names, new PlainLocalizer()), GuideStore.StoreId, Shop());
        return await renderer.RenderAsync(controller, nameof(UIExchangePayOverviewController.Overview), InvoiceTable,
            new InvoiceDetailsModel { StoreId = GuideStore.StoreId, Payments = payments }, partial: true);
    }

    [Fact]
    public async Task Invoice_exchange_deposits()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        GiveAddresses(store);
        host.Invoices.Set(host.OpenInvoice(GuideStore.StoreId, PaidInvoice) with { Price = 25m, Currency = "USD", CreatedAt = host.Now });
        var reservation = await host.ReserveAsync(GuideStore.StoreId, PaidInvoice);
        Assert.Equal(store.ShopTill.Id, reservation.AccountId);
        // The payer sends the money four minutes later, and the next read of the account finds it.
        host.Advance(TimeSpan.FromMinutes(4));
        store.ShopTill.Exchange.Put(TronDeposit(host, "4071382956120448512", 25m,
            "b7e2a94c1d3f5068a9b1c2d3e4f5061728394a5b6c7d8e9f0a1b2c3d4e5f6a7b", reservation.Address!));
        host.Advance(TimeSpan.FromSeconds(20));
        await host.WatchAsync();
        host.SetStage(PaidInvoice, InvoiceStage.Settled);
        var deposit = await host.DepositAsync("4071382956120448512");
        Assert.Equal((AttributionKind.Matched, (string?)PaidInvoice), (deposit.Attribution, deposit.InvoiceId));

        var page = await InvoiceTableAsync(host, PaidInvoice);
        Assert.Equal("Exchange deposits", page.TextOf("h5"));
        Assert.Equal(["Account", "Network", "Destination", "Deposit", "Exchange status", "Paid"], page.TextsOf("thead th"));
        var row = Assert.Single(page.Parts("tbody tr"));
        Assert.Equal("Binance (Shop till)", row.Parts("td")[0].Text);
        Assert.Equal("Tron (TRC20)", row.Parts("td")[1].Text);
        Assert.Equal("Received", row.TextOf(".badge"));
        Assert.Equal(1, row.Count(".truncate-center a[href]"));
        Assert.True(row.Has(".payment-value .text-success"));
        Assert.Contains("USDT", row.TextOf(".payment-value"));

        GuidePictures.Save("invoice-exchange-deposits", page, width: 1100);
    }

    [Fact]
    public async Task Invoice_late_and_by_hand()
    {
        await using var store = await GuideStore.CreateAsync(database);
        var host = store.Host;
        GiveAddresses(store);
        host.Invoices.Set(host.OpenInvoice(GuideStore.StoreId, LateInvoice) with { Price = 50m, Currency = "USD", CreatedAt = host.Now });
        var reservation = await host.ReserveAsync(GuideStore.StoreId, LateInvoice);
        Assert.Equal(store.ShopTill.Id, reservation.AccountId);
        // Nobody pays in time: the invoice runs out and gives the account back.
        host.Time.Now = reservation.ReleaseAt;
        host.SetStage(LateInvoice, InvoiceStage.Expired);
        Assert.Equal(1, await host.Releaser.RunAsync(TestContext.Current.CancellationToken));

        // Two hours later the payer sends the first half. BTCPay Server still watches the invoice, so the
        // account is still read for it, and the payment goes to the invoice that held the account last.
        host.Advance(TimeSpan.FromHours(2));
        store.ShopTill.Exchange.Put(TronDeposit(host, "4071396204815237120", 25m,
            "3a9f1c5e7b2d4068c1d2e3f4a5b6c7d8e9f0a1b2c3d4e5f60718293a4b5c6d7e", reservation.Address!));
        host.Advance(TimeSpan.FromMinutes(3));
        await host.WatchAsync();
        var late = await host.DepositAsync("4071396204815237120");
        Assert.Equal((AttributionKind.Late, (string?)LateInvoice), (late.Attribution, late.InvoiceId));

        // The second half comes three days later, when nothing reads the account for the invoice any more.
        // The merchant reads the account, finds the deposit under "To decide" and credits it by hand.
        host.Time.Now = reservation.LateUntil.AddDays(2);
        store.ShopTill.Exchange.Put(TronDeposit(host, "4071683915027694592", 25m,
            "d4c8e2a6f0b3517992a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f801", reservation.Address!));
        host.Advance(TimeSpan.FromHours(5));
        Pages.Redirect(await Deposits(host).Look(store.ShopTill.Id, "USDT", 1), "Deposits");
        var stray = await host.DepositAsync("4071683915027694592");
        Assert.Null(stray.InvoiceId);
        var asked = Pages.Model<AssignDepositViewModel>(await Deposits(host).Assign(stray.Id, LateInvoice));
        var confirming = Deposits(host);
        Pages.Redirect(await confirming.Assign(stray.Id, LateInvoice, true, asked.Shown), "Deposit");
        Assert.Equal($"25 USDT was credited to invoice {LateInvoice}.", Pages.StatusText(confirming));

        var page = await InvoiceTableAsync(host, LateInvoice);
        var rows = page.Parts("tbody tr");
        Assert.Equal(2, rows.Count);
        Assert.Equal(["Received", "Arrived late"], rows[0].TextsOf(".badge"));
        Assert.Equal(["Received", "Assigned by hand"], rows[1].TextsOf(".badge"));
        Assert.All(rows, row => Assert.True(row.Has(".payment-value .text-success")));

        GuidePictures.Save("invoice-late-and-by-hand", page, width: 1100);
    }
}
