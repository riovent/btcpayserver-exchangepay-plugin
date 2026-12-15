using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Models.InvoicingModels;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Rating;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Rates;
using ExchangePay.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What the plugin adds to BTCPay Server's invoice page and to every row of its invoice list: the table of
/// the exchange deposits that paid the invoice. The view is rendered the way BTCPay Server renders it, with
/// BTCPay Server's own formatter and view components and the plugin's payment method handlers.
/// </summary>
public sealed class InvoicePageTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-invoice-page";
    private const string View = "/Views/Shared/ExchangePay/ViewExchangePayPaymentData.cshtml";
    private const string TxId = "9f3c2b7a1d4e5f60718293a4b5c6d7e8f9a0b1c2d3e4f5061728394a5b6c7d8e";

    private static ExchangePayPaymentDetails Details(string depositId, string? txId = TxId, Action<ExchangePayPaymentDetails>? change = null)
    {
        var details = new ExchangePayPaymentDetails
        {
            Exchange = "binance", AccountId = "acc-1", AccountLabel = "Till 1", NetworkId = "tron", NetworkName = "Tron (TRC20)",
            DepositId = depositId, TxId = txId, State = DepositState.Settled, RawStatus = "1"
        };
        change?.Invoke(details);
        return details;
    }

    /// <summary>A payment of an invoice as BTCPay Server hands it to the view.</summary>
    private static PaymentEntity Payment(ExchangePayPaymentDetails details, decimal value = 25m,
        PaymentStatus status = PaymentStatus.Settled, string? destination = "TXk4rSmoQfeWcjEjyoJ8PGrbmEpEu6PSv9") => new()
    {
        Id = "binance:account:" + details.DepositId,
        PaymentMethodId = Checkout.Id(),
        Currency = "USDT",
        Value = value,
        Divisibility = 6,
        Status = status,
        Destination = destination,
        Details = ExchangePayJson.ToToken(details)
    };

    private static async Task<RenderedView> RenderAsync(Checkout checkout, params PaymentEntity[] payments)
    {
        // The currencies BTCPay Server knows, and the plugin's assets the way the plugin registers them.
        var currencies = new CurrencyNameTable(
        [
            new AssemblyCurrencyDataProvider(typeof(BidAsk).Assembly, "BTCPayServer.Rating.Currencies.json"),
            new InMemoryCurrencyDataProvider(ExchangePayAssets.FromConfiguration(null).All
                .Select(asset => new CurrencyData { Code = asset.Code, Name = asset.Name, Divisibility = asset.Decimals, Crypto = true })
                .ToArray())
        ], NullLogger<CurrencyNameTable>.Instance);
        await currencies.ReloadCurrencyData(TestContext.Current.CancellationToken);
        using var renderer = new ViewRenderer(services =>
        {
            services.AddSingleton(checkout.Handlers);
            services.AddSingleton(new DisplayFormatter(currencies));
        });
        var host = checkout.Host;
        var controller = Pages.Arm(new UIExchangePayOverviewController(host.Overview, host.Accounts, host.Settings, host.RateCheck,
            host.Assets, ExchangePayDefaultRules.Build(host.Assets.All, []), ExchangePayDefaultRules.Others.None,
            host.Logs.For<UIExchangePayOverviewController>(), new PlainLocalizer()), Store);
        return await renderer.RenderAsync(controller, nameof(UIExchangePayOverviewController.Overview), View,
            new InvoiceDetailsModel { Payments = payments.ToList() }, partial: true);
    }

    /// <summary>
    /// The texts BTCPay Server's component for long ids was given, in the order of the page. The component
    /// writes one text several times into the markup (cut short for the eye, whole for print and for the
    /// copy button), so the markup is no measure of what a reader sees: one component is one id on the page.
    /// </summary>
    private static string?[] Ids(RenderedView part) => part.Parts(".truncate-center").Select(id => id.Attribute("data-text")).ToArray();

    /// <summary>The cell of a row of the table that stands under the heading with this text.</summary>
    private static RenderedView Cell(RenderedView page, int row, string heading)
    {
        var index = page.TextsOf("thead th").ToList().IndexOf(heading);
        Assert.True(index >= 0, $"The table has no column \"{heading}\". It has: {string.Join(", ", page.TextsOf("thead th"))}");
        return page.Parts("tbody tr")[row].Parts("td")[index];
    }

    [Fact]
    public async Task The_exchange_s_deposit_id_and_the_transaction_id_are_each_shown_once()
    {
        await using var checkout = await Checkout.CreateAsync(database);

        var page = await RenderAsync(checkout,
            // The exchange has an id of its own for the deposit.
            Payment(Details("4070000000000012345")),
            // The exchange reports the transaction id as the deposit's id.
            Payment(Details(TxId)),
            // A transfer inside the exchange has no transaction.
            Payment(Details("internal-77", txId: null, d => d.IsInternal = true)));

        Assert.Equal(3, page.Count("tbody tr"));
        var deposits = new[] { Cell(page, 0, "Deposit"), Cell(page, 1, "Deposit"), Cell(page, 2, "Deposit") };
        Assert.Equal([TxId, "4070000000000012345"], Ids(deposits[0]));
        Assert.StartsWith("Transaction ", deposits[0].Text);
        Assert.Contains("The exchange's deposit id ", deposits[0].Text);
        Assert.Equal([TxId], Ids(deposits[1]));
        Assert.StartsWith("Transaction ", deposits[1].Text);
        Assert.DoesNotContain("deposit id", deposits[1].Text);
        Assert.Equal(["internal-77"], Ids(deposits[2]));
        Assert.StartsWith("The exchange's deposit id ", deposits[2].Text);
        Assert.DoesNotContain("Transaction", deposits[2].Text);
    }

    [Theory]
    // What is no object at all.
    [InlineData("\"text\"")]
    [InlineData("[1]")]
    // Written by a later version: a state this version has no name for.
    [InlineData("{\"depositId\":\"d-9\",\"state\":\"SomethingNew\"}")]
    // A field of another kind than the one it is read as.
    [InlineData("{\"depositId\":\"d-9\",\"late\":{\"x\":1}}")]
    public async Task A_payment_whose_details_can_not_be_read_is_shown_without_them(string stored)
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var unreadable = Payment(Details("dep-1"), value: 12.5m);
        unreadable.Details = JToken.Parse(stored);

        // BTCPay Server renders the view for every invoice of its list: a view that throws takes the list down.
        var page = await RenderAsync(checkout, unreadable, Payment(Details("4070000000000012345")));

        var rows = page.Parts("tbody tr");
        Assert.Equal(2, rows.Count);
        Assert.Equal("The details stored with this payment can't be read.", rows[0].Parts("td")[0].Text);
        // The line takes the place of every cell but the amount's, so the amount stays under its heading.
        Assert.Equal((page.Count("thead th") - 1).ToString(), rows[0].Parts("td")[0].Attribute("colspan"));
        Assert.Equal(2, rows[0].Count("td"));
        Assert.Equal("12.500000 USDT", rows[0].TextOf(".payment-value"));
        // The payment next to it is shown whole.
        Assert.Equal([TxId, "4070000000000012345"], Ids(Cell(page, 1, "Deposit")));
        Assert.Equal("25.000000 USDT", rows[1].TextOf(".payment-value"));
    }

    [Theory]
    [InlineData(DepositState.Settled, "Received")]
    [InlineData(DepositState.Processing, "Credited, not final yet")]
    [InlineData(DepositState.Pending, "Not credited by the exchange yet")]
    [InlineData(DepositState.Held, "Held by the exchange")]
    [InlineData(DepositState.Failed, "Rejected or returned")]
    public async Task The_state_at_the_exchange_is_said_in_the_words_of_the_plugin_s_deposit_list(DepositState state, string words)
    {
        await using var checkout = await Checkout.CreateAsync(database);

        var page = await RenderAsync(checkout, Payment(Details("dep-1", change: d =>
        {
            d.State = state;
            d.RawStatus = "status-7";
        })));

        // The list of deposits and this table are read side by side: one state has one name on both.
        var status = Cell(page, 0, "Exchange status");
        Assert.Equal(words, status.TextOf(".badge"));
        Assert.Equal(words + " The exchange's own word for it: status-7", status.Text);
    }

    [Fact]
    public async Task The_address_a_payment_went_to_is_shown_as_BTCPay_Server_shows_it_for_its_own_payments()
    {
        await using var checkout = await Checkout.CreateAsync(database);

        var page = await RenderAsync(checkout,
            Payment(Details("dep-1"), destination: "TXk4rSmoQfeWcjEjyoJ8PGrbmEpEu6PSv9"),
            // The exchange did not say where a transfer between two of its accounts went.
            Payment(Details("dep-2", txId: null, d => d.IsInternal = true), destination: null));

        Assert.Equal(["Account", "Network", "Destination", "Deposit", "Exchange status", "Paid"], page.TextsOf("thead th"));
        Assert.Equal(["TXk4rSmoQfeWcjEjyoJ8PGrbmEpEu6PSv9"], Ids(Cell(page, 0, "Destination")));
        Assert.Empty(Ids(Cell(page, 1, "Destination")));
        Assert.Equal("", Cell(page, 1, "Destination").Text);
        Assert.Equal(["dep-2"], Ids(Cell(page, 1, "Deposit")));
        // Every row has a cell under every heading.
        Assert.All(page.Parts("tbody tr"), row => Assert.Equal(6, row.Count("td")));
    }

    [Fact]
    public async Task What_an_exchange_or_the_merchant_wrote_is_printed_as_text()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        const string markup = "<b onclick=\"x()\">bold</b>";

        // The account's label is the merchant's; the rest is what an exchange reported about a deposit.
        var page = await RenderAsync(checkout, Payment(Details("dep-" + markup, "tx-" + markup, d =>
        {
            d.Exchange = "exchange-" + markup;
            d.AccountLabel = "label-" + markup;
            d.NetworkName = "network-" + markup;
            d.Sender = "sender-" + markup;
            d.RawStatus = "status-" + markup;
        }), destination: "address-" + markup));

        Assert.False(page.Has("b"));
        Assert.Equal(0, page.Count("[onclick]"));
        Assert.Equal($"exchange-{markup} (label-{markup})", Cell(page, 0, "Account").Text);
        Assert.Equal("network-" + markup, Cell(page, 0, "Network").Text);
        Assert.Equal(["address-" + markup], Ids(Cell(page, 0, "Destination")));
        Assert.Equal(["tx-" + markup, "dep-" + markup, "sender-" + markup], Ids(Cell(page, 0, "Deposit")));
        Assert.EndsWith("The exchange's own word for it: status-" + markup, Cell(page, 0, "Exchange status").Text);
    }

    // ---- The mark next to an invoice's status ---------------------------------------------------------

    private const string StatusView = "/Components/InvoiceStatus/Default.cshtml";

    /// <summary>BTCPay Server's own view of an invoice's status, with the plugin's payment methods registered.</summary>
    private static async Task<RenderedView> RenderStatusAsync(Checkout checkout, params PaymentEntity[] payments)
    {
        var extensions = ExchangePayAssets.FromConfiguration(null).All
            .Select(asset => (ICheckoutModelExtension)new ExchangePayCheckoutModelExtension(asset))
            .ToDictionary(extension => extension.PaymentMethodId);
        using var renderer = new ViewRenderer(services => services.AddSingleton(extensions));
        var host = checkout.Host;
        var controller = Pages.Arm(new UIExchangePayOverviewController(host.Overview, host.Accounts, host.Settings, host.RateCheck,
            host.Assets, ExchangePayDefaultRules.Build(host.Assets.All, []), ExchangePayDefaultRules.Others.None,
            host.Logs.For<UIExchangePayOverviewController>(), new PlainLocalizer()), Store);
        return await renderer.RenderAsync(controller, nameof(UIExchangePayOverviewController.Overview), StatusView,
            new BTCPayServer.Components.InvoiceStatus.InvoiceStatusViewModel
            {
                State = new InvoiceState(InvoiceStatus.Settled, InvoiceExceptionStatus.None),
                Payments = payments.ToList(),
                InvoiceId = ""
            }, partial: true);
    }

    [Fact]
    public async Task Next_to_the_status_of_an_invoice_paid_this_way_BTCPay_Server_draws_the_plugin_s_mark()
    {
        await using var checkout = await Checkout.CreateAsync(database);

        // Two payments of one invoice by the same method: the mark is drawn once.
        var page = await RenderStatusAsync(checkout, Payment(Details("dep-1")), Payment(Details("dep-2")));

        Assert.Equal("Settled", page.TextOf(".badge"));
        Assert.Equal(1, page.Count("img"));
        Assert.Equal(ExchangePayCheckoutModelExtension.Icon, page.Attribute("img", "src"));
        Assert.Equal(Checkout.Id().ToString(), page.Attribute("img", "alt"));
    }

    [Fact]
    public async Task An_invoice_without_a_payment_has_no_mark_next_to_its_status()
    {
        await using var checkout = await Checkout.CreateAsync(database);

        var page = await RenderStatusAsync(checkout);

        Assert.Equal("Settled", page.TextOf(".badge"));
        Assert.Equal(0, page.Count("img"));
    }
}
