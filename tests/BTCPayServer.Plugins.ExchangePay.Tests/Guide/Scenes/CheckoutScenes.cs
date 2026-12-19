using System.Text.RegularExpressions;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Controllers;
using BTCPayServer.Data;
using BTCPayServer.Models.InvoicingModels;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Services.Invoices;
using ExchangePay.Core;
using ExchangePay.Core.Reservations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.NewtonsoftJson;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NetworkRequest = BTCPayServer.Plugins.ExchangePay.Controllers.ExchangePayCheckoutController.NetworkRequest;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Guide.Scenes;

/// <summary>
/// The pictures of what the plugin adds to BTCPay Server's checkout: the step that asks for the network,
/// the step that shows where to pay, and the step that takes a gift card. This part of the checkout is not
/// a page the server renders. It is a Vue component: the server gives the browser the component's template,
/// its texts and the data of the invoice, and the browser draws the rest.
/// <para>
/// Each scene is a test. It brings an invoice of the example store into the state of its picture through
/// the plugin's own code, renders the plugin's partial the way BTCPay Server's checkout page does, builds
/// the data the component is given for that invoice, checks what the picture is there to show, and hands
/// both to <see cref="GuidePictures"/> as one page. From there scripts/guide-checkout/render.js lets Vue
/// render the saved template with the saved data, and scripts/guide-pictures.py draws what comes out.
/// </para>
/// </summary>
public sealed class CheckoutScenes(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string View = "/Views/Shared/ExchangePay/ExchangePayCheckout.cshtml";

    /// <summary>
    /// The properties of BTCPay Server's checkout model that the plugin's component reads, beside the
    /// plugin's own data. <see cref="ModelAsync"/> fills these and leaves the rest of the model empty.
    /// </summary>
    private static readonly string[] ReadByTheComponent = ["cryptoImage", "due", "isUnsetTopUp", "paymentMethodId", "paymentMethodName", "rootPath"];

    /// <summary>The example store on BTCPay Server's own invoices, with the accounts that take its payments.</summary>
    private sealed record Example(Checkout Checkout, StoreData Store, TestAccount ShopTill, TestAccount OnlineShop, TestAccount SecondTill)
    {
        public TestHost Host => Checkout.Host;
    }

    /// <summary>
    /// The example store of the guide on the harness that has BTCPay Server's invoices. <see cref="GuideStore"/>
    /// makes a host of its own, which has no invoices of BTCPay Server, and <see cref="Checkout"/> makes a
    /// host of its own as well, so the two cannot be combined: the five accounts are connected here once
    /// more, word for word as <see cref="GuideStore"/> connects them. The deposit addresses on Tron are
    /// the ones the scenes of the Deposits page gave the same accounts. The store accepts USDT and USDC,
    /// as on the guide's picture of the Assets page.
    /// </summary>
    /// <param name="secondTillAlso">A network that "Second till" takes beside the two of the example store.</param>
    private async Task<Example> ExampleAsync(Action<FakeExchange>? secondTillAlso = null)
    {
        var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        // A new host empties the plugin's tables and leaves BTCPay Server's as they are: the store an
        // earlier scene made there goes first, and its invoices with it.
        await using (var db = checkout.BTCPayDatabase.CreateContext())
            await db.Stores.Where(s => s.Id == GuideStore.StoreId).ExecuteDeleteAsync();
        var store = await checkout.AddStoreAsync(GuideStore.StoreId, ["USDT", "USDC"]);
        var shopTill = await AddAsync(host, "binance", "Shop till", "vT8kQ2mZp4LxW9aR7cJd3nHsB6yEf1Gu", exchange => exchange
            .Offer("USDT", "tron", "TRX", minDeposit: 1m, withdrawFee: 1m, chainName: "Tron (TRC20)", assetName: "TetherUS", confirmations: 1, contractAddress: "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t")
            .Offer("USDT", "ethereum", "ETH", minDeposit: 5m, withdrawFee: 4m, chainName: "Ethereum (ERC20)", assetName: "TetherUS", confirmations: 6, contractAddress: "0xdac17f958d2ee523a2206206994597c13d831ec7")
            .Offer("USDT", "bsc", "BSC", minDeposit: 0.01m, withdrawFee: 0.3m, chainName: "BNB Smart Chain (BEP20)", assetName: "TetherUS", confirmations: 15, contractAddress: "0x55d398326f99059ff775485246999027b3197955")
            .Offer("USDC", "solana", "SOL", minDeposit: 1m, withdrawFee: 1m, chainName: "Solana", assetName: "USDC", confirmations: 1, contractAddress: "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v")
            .Offer("BTC", "bitcoin", "BTC", minDeposit: 0.0001m, withdrawFee: 0.0002m, chainName: "Bitcoin", assetName: "Bitcoin", confirmations: 1));
        var onlineShop = await AddAsync(host, "okx", "Online shop", "5c1e9b7a-3f2d-4e8a-9c6b-0d4f7a2e1b3c", exchange => exchange
            .Offer("USDT", "tron", "USDT-TRC20", minDeposit: 1m, withdrawFee: 1.5m, chainName: "USDT-TRC20", assetName: "Tether", confirmations: 1, contractAddress: "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t")
            .Offer("USDT", "ethereum", "USDT-ERC20", minDeposit: 5m, withdrawFee: 3m, chainName: "USDT-ERC20", assetName: "Tether", confirmations: 64, contractAddress: "0xdac17f958d2ee523a2206206994597c13d831ec7")
            .Offer("USDC", "solana", "USDC-Solana", minDeposit: 1m, depositEnabled: false, withdrawFee: 1m, chainName: "USDC-Solana", assetName: "USD Coin", confirmations: 1, contractAddress: "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v")
            .Offer("BTC", "bitcoin", "BTC-Bitcoin", minDeposit: 0.0001m, withdrawFee: 0.0001m, chainName: "BTC-Bitcoin", assetName: "Bitcoin", confirmations: 1));
        var secondTill = await AddAsync(host, "bybit", "Second till", "Kq3ZxP8mW2nLr7Yt", exchange =>
        {
            exchange
                .Offer("USDT", "tron", "TRX", minDeposit: 1m, withdrawFee: 1m, chainName: "TRC20", assetName: "Tether USDT", confirmations: 1)
                .Offer("USDT", "ethereum", "ETH", minDeposit: 5m, withdrawFee: 5m, chainName: "ERC20", assetName: "Tether USDT", confirmations: 6);
            secondTillAlso?.Invoke(exchange);
        });
        await AddAsync(host, "kucoin", "Reserve", "66a1f0c2e4b8d93a7f5c2e10", enabled: false, offer: exchange => exchange
            .Offer("USDT", "tron", "TRC20", minDeposit: 1m, withdrawFee: 1m, chainName: "TRC20", assetName: "Tether", confirmations: 1));
        await AddAsync(host, "kraken", "Main account", "Hn4RwT9yUe2Ks7Vb1Mz6Qp3Xc8Lj5Fd0Ga+Zi/No", role: AccountRole.Main, offer: exchange => exchange
            .Offer("USDT", "tron", "Tether USD (TRC20)", minDeposit: 2m, withdrawFee: 4m, chainName: "Tron (TRC20)", assetName: "Tether USD", confirmations: 20)
            .Offer("USDT", "ethereum", "Tether USD (ERC20)", minDeposit: 5m, withdrawFee: 5m, chainName: "Ethereum (ERC20)", assetName: "Tether USD", confirmations: 70)
            .Offer("BTC", "bitcoin", "Bitcoin", minDeposit: 0.0001m, withdrawFee: 0.00015m, chainName: "Bitcoin", assetName: "Bitcoin", confirmations: 3));
        GiveTronAddress(shopTill, "TRRSDP2inUFD3R1NEPiJPCGEK7j6mQBjyh");
        GiveTronAddress(onlineShop, "TEdUHhxe4FvNNYbqM73VXNkUdi7eshhFjU");
        GiveTronAddress(secondTill, "TYWtUewAhpTZe7TTyaS7RQh1L3cmQNVCnE");
        return new Example(checkout, store, shopTill, onlineShop, secondTill);
    }

    /// <summary>Connects an account the way <see cref="GuideStore"/> does, with a key that looks like one of the exchange's.</summary>
    private static async Task<TestAccount> AddAsync(TestHost host, string exchange, string label, string apiKey, Action<FakeExchange> offer,
        AccountRole role = AccountRole.Receive, bool enabled = true)
    {
        var fake = new FakeExchange { Uid = "uid" + Guid.NewGuid().ToString("N")[..10] };
        offer(fake);
        host.Exchanges.Register(apiKey, fake);
        var result = await host.Accounts.AddAsync(GuideStore.StoreId, new AccountInput
        {
            Exchange = exchange,
            Label = label,
            Role = role,
            Enabled = enabled,
            ApiKey = apiKey,
            ApiSecret = "secret-" + Guid.NewGuid().ToString("N"),
            Passphrase = "passphrase-" + Guid.NewGuid().ToString("N")
        });
        Assert.True(result.Ok, string.Join(" ", result.Errors));
        return new TestAccount(result.Account!, fake, apiKey);
    }

    /// <summary>
    /// The payers of these scenes pay on Tron. The address is invented and in Tron's format, because the
    /// picture shows it and its QR code.
    /// </summary>
    private static void GiveTronAddress(TestAccount account, string address) =>
        account.Exchange.AddressFor = (asset, chain) =>
        {
            var network = account.Exchange.ListNetworks().First(n => n.Asset == asset && n.Chain == chain);
            return network.NetworkId == "tron"
                ? new DepositAddress { Asset = asset, Chain = chain, NetworkId = network.NetworkId, Address = address }
                : throw new InvalidOperationException($"The scenes have no address for {asset} on {network.NetworkId}.");
        };

    // ---- What a payer does -------------------------------------------------------------------------------------

    /// <summary>
    /// An invoice of 25 US dollars whose payer opened the checkout and picked USDT among its payment
    /// methods: BTCPay Server has asked the plugin for the prompt, which lists the networks.
    /// </summary>
    private static async Task<string> OpenedAsync(Example example)
    {
        var created = await example.Checkout.CreateInvoiceAsync(example.Store, 25m);
        Assert.True(await example.Checkout.ActivateAsync(created.Id), await example.Checkout.InvoiceLogTextAsync(created.Id));
        return created.Id;
    }

    /// <summary>
    /// The payer presses the button of a network: the component posts the network to the address the
    /// plugin's data named, and the plugin's public endpoint takes it.
    /// </summary>
    private static async Task PickAsync(Example example, string invoiceId, string network)
    {
        var data = (await PictureAsync(example, invoiceId)).Data;
        Assert.Equal($"i/{invoiceId}/exchangepay/{Checkout.Id()}/network", data.Value<string>("selectPath"));
        var answer = await CheckoutEndpoint.For(example.Checkout, new CheckoutLimits(true))
            .SelectNetwork(invoiceId, Checkout.Id().ToString(), new NetworkRequest { Network = network }, CancellationToken.None);
        Assert.IsType<OkObjectResult>(answer);
    }

    // ---- What the browser is given -----------------------------------------------------------------------------

    /// <summary>
    /// What a picture is made from: the model the component is given, and the page that
    /// <see cref="GuidePictures"/> keeps, which is the plugin's partial as the server rendered it followed
    /// by that model. <see cref="Data"/> is the plugin's part of the model, and <see cref="Texts"/> are the
    /// component's sentences by their keys, read from the partial.
    /// </summary>
    private sealed record Picture(JObject Model, JObject Data, JObject Texts, string Page)
    {
        public JObject Selected => Assert.IsType<JObject>(Data["selected"]);
        public IEnumerable<JToken> Networks => Data["networks"]!;
    }

    /// <summary>A request for the checkout of an invoice. Nobody is signed in: whoever has the link may pay.</summary>
    private static DefaultHttpContext At(string invoiceId)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("pay.example");
        http.Request.RouteValues["invoiceId"] = invoiceId;
        return http;
    }

    /// <summary>
    /// The checkout model of the invoice for its payment method USDT. BTCPay Server builds this model in
    /// UIInvoiceController.GetCheckoutModel, which needs the whole server and cannot run here. Of BTCPay
    /// Server's own part, the properties the component reads are filled the way that method fills them,
    /// from the invoice and its prompt as the plugin left them; every other property stays as an empty
    /// model has it. The plugin's part is added by the plugin's own extension, called with what BTCPay
    /// Server calls it with, except the maker of addresses, which the extension does not use.
    /// </summary>
    private static async Task<CheckoutModel> ModelAsync(Example example, string invoiceId, HttpRequest request)
    {
        var invoice = await example.Checkout.InvoiceAsync(invoiceId);
        var handler = example.Checkout.Handler();
        var prompt = Assert.IsType<PaymentPrompt>(invoice.GetPaymentPrompt(handler.PaymentMethodId));
        Assert.True(prompt.Activated);
        var extension = new ExchangePayCheckoutModelExtension(handler.Asset);
        var model = new CheckoutModel
        {
            // The name the plugin registers for the payment method (AddDefaultPrettyName): the asset's code.
            PaymentMethodName = handler.Asset.Code,
            PaymentMethodId = handler.PaymentMethodId.ToString(),
            RootPath = request.PathBase.Value.WithTrailingSlash(),
            CryptoImage = request.GetRelativePathOrAbsolute(extension.Image),
            Due = prompt.Calculate().Due.ShowMoney(prompt.RateDivisibility ?? prompt.Divisibility),
            IsUnsetTopUp = invoice.IsUnsetTopUp()
        };
        extension.ModifyCheckoutModel(new CheckoutModelContext(model, example.Store, example.Store.GetStoreBlob(), invoice, null!, prompt, handler));
        return model;
    }

    /// <summary>
    /// Renders the plugin's partial where BTCPay Server's checkout page renders it, with that page's model,
    /// and writes the model the way that page writes it for the component: with the settings ASP.NET Core
    /// gives BTCPay Server's JSON, and with the characters of markup escaped.
    /// </summary>
    /// <param name="state">
    /// Values of the component's own state that presses of the payer left behind. A scene that names one
    /// says which press.
    /// </param>
    private static async Task<Picture> PictureAsync(Example example, string invoiceId, object? state = null)
    {
        var http = At(invoiceId);
        var model = await ModelAsync(example, invoiceId, http.Request);
        var partial = await ViewRenderer.Default.RenderOnAsync(http, typeof(UIInvoiceController), nameof(UIInvoiceController.Checkout), View, model);
        var html = partial.Html;

        // The component is the one the model names, and it reads nothing of BTCPay Server's model that was left empty.
        Assert.Equal(ExchangePayConstants.CheckoutComponentName, model.CheckoutBodyComponentName);
        Assert.Contains($"<template id=\"{ExchangePayConstants.CheckoutComponentName}\">", html);
        Assert.Empty(Regex.Matches(html, @"\bmodel\.([A-Za-z]+)").Select(read => read.Groups[1].Value).Distinct().Except(ReadByTheComponent));

        var settings = JsonSerializerSettingsProvider.CreateSerializerSettings();
        settings.StringEscapeHandling = StringEscapeHandling.EscapeHtml;
        var json = JsonConvert.SerializeObject(model, settings);
        var written = JObject.Parse(json);

        const string start = "const strings = ";
        var from = html.IndexOf(start, StringComparison.Ordinal) + start.Length;
        var texts = JObject.Parse(html[from..html.IndexOf(";\n", from, StringComparison.Ordinal)].Trim());

        var page = html + Block("picture-model", json) + (state is null ? "" : Block("picture-state", JsonConvert.SerializeObject(state, settings)));
        return new Picture(written, Assert.IsType<JObject>(written[ExchangePayConstants.CheckoutDataKey]), texts, page);
    }

    private static string Block(string id, string json) => $"\n<script type=\"application/json\" id=\"{id}\">{json}</script>\n";

    // ---- The pictures ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Checkout_networks()
    {
        // The example store's accounts take USDT on three networks, and none of them needs a memo or tag.
        // The picture is there to show a network that does, so in this scene the pretend exchange behind
        // "Second till" offers USDT on TON as well, says that a memo is needed there and names no
        // smallest deposit. Everything else is the example store.
        var example = await ExampleAsync(secondTill => secondTill
            .Offer("USDT", "ton", "TON", memoRequired: true, withdrawFee: 0.3m, chainName: "TON", assetName: "Tether USDT", confirmations: 1));
        await using var checkout = example.Checkout;

        var invoiceId = await OpenedAsync(example);

        var picture = await PictureAsync(example, invoiceId);
        // Nothing is picked yet, so the component asks for the network.
        Assert.Null(picture.Data["selected"]);
        Assert.Equal("Which network will you send {0} on?", picture.Texts.Value<string>("pick_title"));
        Assert.Equal("{0} ({1})", picture.Texts.Value<string>("asset_named"));
        Assert.Equal(("USDT", "TetherUS"), (picture.Data.Value<string>("asset"), picture.Data.Value<string>("assetName")));
        // One button for each network, with the smallest deposit where an exchange names one.
        Assert.Equal("Minimum {0} {1}", picture.Texts.Value<string>("min_deposit"));
        Assert.Equal("Needs a memo or tag", picture.Texts.Value<string>("needs_memo"));
        Assert.Equal([("Ethereum (ERC20)", "5", false), ("Tron (TRC20)", "1", false), ("BNB Smart Chain (BEP20)", "0.01", false), ("TON", null, true)],
            picture.Networks.Select(n => (n.Value<string>("name"), n.Value<string>("minDeposit"), n.Value<bool>("memoRequired"))));
        Assert.Equal("The address depends on the network. Pick the network your wallet or exchange will send on.", picture.Texts.Value<string>("pick_hint"));
        // No account is kept busy before the payer picks.
        Assert.Empty(await example.Host.AllReservationsAsync());

        GuidePictures.Save("checkout-networks", picture.Page, frame: "checkout");
    }

    [Fact]
    public async Task Checkout_address()
    {
        var example = await ExampleAsync();
        await using var checkout = example.Checkout;
        var invoiceId = await OpenedAsync(example);
        example.Host.Advance(TimeSpan.FromSeconds(20));

        await PickAsync(example, invoiceId, "tron");

        var picture = await PictureAsync(example, invoiceId);
        // The first account in the store's order gave its address on Tron, and the amount is the invoice's.
        Assert.Equal(("tron", "Tron (TRC20)", "TRRSDP2inUFD3R1NEPiJPCGEK7j6mQBjyh", false),
            (picture.Selected.Value<string>("networkId"), picture.Selected.Value<string>("networkName"), picture.Selected.Value<string>("address"),
                picture.Selected.Value<bool>("exactAmount")));
        Assert.Equal(JTokenType.Null, picture.Selected["memo"]!.Type);
        Assert.Equal("25.000000", picture.Model.Value<string>("due"));
        Assert.False(picture.Model.Value<bool>("isUnsetTopUp"));
        Assert.Equal(example.ShopTill.Id, Assert.Single(await example.Host.AllReservationsAsync()).AccountId);
        // The sentences of the step.
        Assert.Equal("{0} on {1}", picture.Texts.Value<string>("summary"));
        Assert.Equal("Change", picture.Texts.Value<string>("change"));
        Assert.Equal("Amount ({0})", picture.Texts.Value<string>("amount"));
        Assert.Equal("Scan the code, or tap it to copy the address. Enter the amount yourself.", picture.Texts.Value<string>("qr_caption"));
        Assert.Equal("Address", picture.Texts.Value<string>("address"));
        Assert.Equal("Send only {0} on {1}. Other assets or networks can be lost.", picture.Texts.Value<string>("network_only"));

        GuidePictures.Save("checkout-address", picture.Page, frame: "checkout");
    }

    [Fact]
    public async Task Checkout_exact_amount()
    {
        var example = await ExampleAsync();
        await using var checkout = example.Checkout;
        var host = example.Host;
        await host.SaveSettingsAsync(GuideStore.StoreId, settings => settings.Mode = MatchMode.ExactAmount);
        // Three invoices of 25 dollars wait for 25.00 USDT on Tron, one at each account that takes it.
        for (var i = 0; i < 3; i++)
        {
            await PickAsync(example, await OpenedAsync(example), "tron");
            host.Advance(TimeSpan.FromMinutes(1));
        }
        var held = await host.AllReservationsAsync();
        Assert.Equal(new[] { example.ShopTill.Id, example.OnlineShop.Id, example.SecondTill.Id }.Order(), held.Select(r => r.AccountId).Order());
        Assert.All(held, r => Assert.Equal(25m, r.ExpectedAmount));

        // The fourth invoice of the same amount is asked for one step more, so that its payment can be told apart.
        var invoiceId = await OpenedAsync(example);
        await PickAsync(example, invoiceId, "tron");

        var picture = await PictureAsync(example, invoiceId);
        Assert.Equal("25.01", picture.Model.Value<string>("due"));
        Assert.True(picture.Selected.Value<bool>("exactAmount"));
        Assert.Equal("Tron (TRC20)", picture.Selected.Value<string>("networkName"));
        Assert.Equal(25.01m, (await host.AllReservationsAsync()).Single(r => r.InvoiceId == invoiceId).ExpectedAmount);
        Assert.Equal("Exactly this amount must arrive, to the last digit. Add any sending fee on top.", picture.Texts.Value<string>("exact_note"));

        // The step is the one of the picture "checkout-address". This picture is about its amount, so it
        // is cut under the sentence: the QR code and everything after it are left out.
        GuidePictures.Save("checkout-exact-amount", picture.Page, drop: ".qr-container ~ * | .qr-container", frame: "checkout");
    }

    [Fact]
    public async Task Checkout_gift_card()
    {
        var example = await ExampleAsync();
        await using var checkout = example.Checkout;
        // The merchant lets payers pay with Binance's gift cards at "Shop till", as on the picture of that account's page.
        var switched = await example.Host.Accounts.UpdateAsync(GuideStore.StoreId, example.ShopTill.Id, new AccountUpdate { TakeGiftCards = true });
        Assert.True(switched.Ok, string.Join(" ", switched.Errors));
        var invoiceId = await OpenedAsync(example);

        // The payer pressed "Pay with a gift card" under the list of networks. That button calls the
        // component's openCard, which sets cardOpen and leaves the form empty: the step stands in place
        // of the other two.
        var picture = await PictureAsync(example, invoiceId, new { cardOpen = true });
        Assert.Matches(@"exchangepay-card-open"" v-on:click=""openCard"">\{\{ tx\('card_open'\) \}\}</button>", picture.Page);
        Assert.Matches(@"openCard \(\) \{\s+Object\.assign\(this, cardStart\(\)\);\s+this\.cardOpen = true;", picture.Page);
        // The store takes one kind of card, so the form names it and asks for what Binance prints on it.
        Assert.Equal($"i/{invoiceId}/exchangepay/gift-card", picture.Data["giftCards"]!.Value<string>("path"));
        var kind = Assert.Single(picture.Data["giftCards"]!["kinds"]!);
        Assert.Equal(("binance", "Binance Gift Card", "Redemption code", "Gift Card Number", false),
            (kind.Value<string>("id"), kind.Value<string>("name"), kind.Value<string>("codeLabel"), kind.Value<string>("numberLabel"), kind.Value<bool>("passphrase")));
        Assert.Equal("Pay with a gift card", picture.Texts.Value<string>("card_open"));
        Assert.Equal("Continue", picture.Texts.Value<string>("card_continue"));
        Assert.Equal("Back", picture.Texts.Value<string>("card_back"));

        GuidePictures.Save("checkout-gift-card", picture.Page, frame: "checkout");
    }
}
