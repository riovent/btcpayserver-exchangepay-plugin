using System.Reflection;
using BTCPayServer.Client.Models;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using BTCPayServer.Services.Invoices;
using ExchangePay.Core;
using ExchangePay.Core.Reservations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NicolasDorier.RateLimits;
using static BTCPayServer.Plugins.ExchangePay.Tests.Support.GiftCardScene;
using GiftCardRequest = BTCPayServer.Plugins.ExchangePay.Controllers.ExchangePayCheckoutController.GiftCardRequest;
using PaymentStatus = BTCPayServer.Data.PaymentStatus;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// A gift card at the checkout, on BTCPay Server's own invoices: what the page is told to offer, what the
/// public endpoint takes and answers, what its two limits let through, and what the invoice gets.
/// </summary>
public sealed class GiftCardCheckoutTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Code = "WBcode-0001-ABCD";
    private const string Number = "6000100020003000";
    private const string TooOften = "Too many gift cards were entered for this invoice. Wait a moment and try again.";
    private const string TooManyRequests = "Too many requests. Please wait a moment and try again.";

    private static string NewStoreId() => "store-" + Guid.NewGuid().ToString("N")[..16];

    private static FakeGiftCardDesk Desk(TestAccount account) => account.Exchange.GiftCards;

    private static string Json(IActionResult result) => CheckoutEndpoint.Json(result);

    /// <summary>An invoice whose payer opened the method: BTCPay Server has asked the handler for the prompt.</summary>
    private static async Task<Checkout.Created> OpenedAsync(Checkout checkout, StoreData store, decimal price = 100m, string asset = "USDT")
    {
        var created = await checkout.CreateInvoiceAsync(store, price);
        Assert.True(await checkout.ActivateAsync(created.Id, asset), await checkout.InvoiceLogTextAsync(created.Id));
        return created;
    }

    private static Task<IActionResult> EnterAsync(Checkout checkout, string invoiceId, GiftCardRequest? request, CheckoutLimits? limits = null) =>
        CheckoutEndpoint.For(checkout, limits ?? new CheckoutLimits(true)).EnterGiftCard(invoiceId, request, CancellationToken.None);

    // ---- A card pays an invoice of BTCPay Server ------------------------------------------------------

    [Fact]
    public async Task A_gift_card_entered_at_the_checkout_pays_the_invoice_and_BTCPay_Server_settles_it()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await AccountAsync(checkout.Host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 40m);
        Desk(account).Add(Code, "USDT", 40m);
        var limits = new CheckoutLimits(true);

        var answer = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code }, limits);

        Assert.Equal(StatusCodes.Status200OK, Assert.IsType<OkObjectResult>(answer).StatusCode);
        Assert.Equal("{\"outcome\":\"credited\",\"text\":\"The gift card was redeemed: 40 USDT were credited to this invoice.\",\"asset\":\"USDT\",\"amount\":\"40\"}",
            Json(answer));
        // BTCPay Server has the payment, on the method of the card's asset, and takes the invoice for paid.
        var invoice = await checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Settled);
        var payment = Assert.Single(invoice.GetPayments(false));
        Assert.Equal((40m, Checkout.Id("USDT"), PaymentStatus.Settled), (payment.Value, payment.PaymentMethodId, payment.Status));
        var row = await RowAsync(checkout.Host);
        Assert.Equal((GiftCardRedemptionState.Redeemed, created.Id, store.Id), (row.State, row.InvoiceId, row.StoreId));
        Assert.Contains("A WhiteBIT Code ending in ABCD was redeemed for this invoice: 40 USDT.", await checkout.InvoiceLogTextAsync(created.Id));
        // The exchange was asked once, and the limit per invoice once, under a name of the gift cards' own.
        Assert.Equal(Code, Assert.Single(Desk(account).Requests).Code);
        Assert.Equal([(ZoneLimits.PublicInvoices, "exchangepay-gift-card:" + created.Id)], limits.Asked);
    }

    [Fact]
    public async Task A_card_in_an_asset_whose_method_the_payer_never_opened_pays_the_invoice_all_the_same()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId(), ["USDT", "USDC"]);
        var account = await AccountAsync(checkout.Host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);
        Assert.False((await checkout.PromptAsync(created.Id, "USDC")).Activated);
        Desk(account).Add(Code, "USDC", 30m);

        var answer = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code });

        // The payer looks at the page of one asset and holds a card in another the invoice takes. BTCPay
        // Server keeps a payment for a method the invoice has, opened or not.
        Assert.Equal("{\"outcome\":\"credited\",\"text\":\"The gift card was redeemed: 30 USDC were credited to this invoice.\",\"asset\":\"USDC\",\"amount\":\"30\"}",
            Json(answer));
        var payment = Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false));
        Assert.Equal((30m, Checkout.Id("USDC")), (payment.Value, payment.PaymentMethodId));
        Assert.Equal(InvoiceStatus.New, (await checkout.InvoiceAsync(created.Id)).Status);
        // Nothing was set aside for the asset on the way: a card needs no address.
        Assert.Empty(await checkout.Host.AllReservationsAsync());
    }

    [Fact]
    public async Task A_card_in_an_asset_the_invoice_does_not_take_is_kept_by_the_store_and_the_payer_is_told()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await AccountAsync(checkout.Host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);
        Desk(account).Add(Code, "USDC", 30m);

        var answer = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code });

        Assert.Equal(StatusCodes.Status200OK, Assert.IsType<OkObjectResult>(answer).StatusCode);
        Assert.Equal("{\"outcome\":\"kept\",\"text\":\"The gift card was redeemed: 30 USDC. This invoice could not take the payment, so the store holds it. Contact the store.\",\"asset\":\"USDC\",\"amount\":\"30\"}",
            Json(answer));
        Assert.Empty((await checkout.InvoiceAsync(created.Id)).GetPayments(false));
    }

    // ---- A card beside other payments -----------------------------------------------------------------

    [Fact]
    public async Task What_a_card_leaves_due_is_paid_to_an_address_in_another_asset_and_BTCPay_Server_settles_the_invoice()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId(), ["USDT", "USDC"]);
        var account = await AccountAsync(host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);
        Desk(account).Add(Code, "USDC", 30m);

        var answer = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code });

        // The card paid a part. The invoice is as open as before and asks for the rest, in every asset it takes.
        Assert.Equal("{\"outcome\":\"credited\",\"text\":\"The gift card was redeemed: 30 USDC were credited to this invoice.\",\"asset\":\"USDC\",\"amount\":\"30\"}",
            Json(answer));
        var partly = await checkout.InvoiceAsync(created.Id);
        Assert.Equal(InvoiceStatus.New, partly.Status);
        Assert.Equal(70m, partly.GetPaymentPrompt(Checkout.Id())!.Calculate().Due);
        Assert.Equal(70m, partly.GetPaymentPrompt(Checkout.Id("USDC"))!.Calculate().Due);

        // The payer picks a network of the other asset, as on an invoice no card was entered for, and sends the rest.
        var picked = await checkout.PickAsync(created.Id, "tron");
        Assert.True(picked.Ok, picked.Message);
        Assert.NotNull(picked.Details!.Address);
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-rest", 70m));
        Assert.Equal(1, await host.WatchAsync());

        var invoice = await checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Settled);
        Assert.Equal((InvoiceStatus.Settled, InvoiceExceptionStatus.None), (invoice.Status, invoice.ExceptionStatus));
        Assert.Equal([(30m, Checkout.Id("USDC")), (70m, Checkout.Id("USDT"))],
            invoice.GetPayments(false).OrderBy(p => p.Value).Select(p => (p.Value, p.PaymentMethodId)));
        Assert.All(invoice.GetPayments(false), p => Assert.Equal(PaymentStatus.Settled, p.Status));
        // The deposit is the invoice's by the rules of deposits: the card redeemed before it holds nothing back.
        var deposit = await host.DepositAsync("dep-rest");
        Assert.Equal((created.Id, 70m), (deposit.InvoiceId, deposit.Amount));
        Assert.NotNull(deposit.PaymentId);
    }

    [Fact]
    public async Task A_card_s_payment_names_no_destination_even_where_the_checkout_shows_an_address()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var host = checkout.Host;
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await AccountAsync(host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);
        // The payer picked a network first, so the prompt shows a deposit address when the card is entered.
        var picked = await checkout.PickAsync(created.Id, "tron");
        Assert.True(picked.Ok, picked.Message);
        var address = (await checkout.PromptAsync(created.Id)).Destination;
        Assert.False(string.IsNullOrEmpty(address));
        Desk(account).Add(Code, "USDT", 30m);

        var answer = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code });

        Assert.Contains("\"outcome\":\"credited\"", Json(answer));
        // Nothing was sent to that address: the invoice, its receipt, the payments report and the API would
        // otherwise name a deposit address for money that came as a code.
        var card = Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false));
        Assert.Equal(30m, card.Value);
        Assert.True(string.IsNullOrEmpty(card.Destination), card.Destination);

        // A deposit to the address is recorded with the address, as before.
        host.Advance(TimeSpan.FromSeconds(15));
        account.Exchange.Put(host.Deposit("dep-rest", 70m));
        Assert.Equal(1, await host.WatchAsync());
        var sent = Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false), p => p.Value == 70m);
        Assert.Equal(address, sent.Destination);
    }

    [Fact]
    public async Task A_second_card_pays_what_the_first_left_due()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await AccountAsync(checkout.Host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);
        Desk(account).Add(Code, "USDT", 30m);
        Desk(account).Add("WBcode-0002-EFGH", "USDT", 70m);

        Assert.Contains("\"outcome\":\"credited\"", Json(await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code })));
        Assert.Equal(InvoiceStatus.New, (await checkout.InvoiceAsync(created.Id)).Status);
        var answer = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = "WBcode-0002-EFGH" });

        Assert.Equal("{\"outcome\":\"credited\",\"text\":\"The gift card was redeemed: 70 USDT were credited to this invoice.\",\"asset\":\"USDT\",\"amount\":\"70\"}",
            Json(answer));
        var invoice = await checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Settled);
        Assert.Equal((InvoiceStatus.Settled, InvoiceExceptionStatus.None), (invoice.Status, invoice.ExceptionStatus));
        // Each card is a payment of its own, written once.
        Assert.Equal([30m, 70m], invoice.GetPayments(false).Select(p => p.Value).Order());
        Assert.Equal(2, invoice.GetPayments(false).Select(p => p.Id).Distinct().Count());
        Assert.Equal([GiftCardRedemptionState.Redeemed, GiftCardRedemptionState.Redeemed], (await RowsAsync(checkout.Host)).Select(r => r.State));
    }

    [Fact]
    public async Task A_card_that_holds_more_than_is_due_is_credited_whole_and_nothing_is_given_back()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        checkout.UseRealClock();
        await checkout.StartInvoiceWatcherAsync();
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await AccountAsync(checkout.Host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 40m);
        Desk(account).Add(Code, "USDT", 55m);

        var answer = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code });

        // A card cannot be redeemed in part. All it held is the invoice's payment, and BTCPay Server marks
        // the invoice as paid over, so the store sees what a refund would be about.
        Assert.Equal("{\"outcome\":\"credited\",\"text\":\"The gift card was redeemed: 55 USDT were credited to this invoice.\",\"asset\":\"USDT\",\"amount\":\"55\"}",
            Json(answer));
        var invoice = await checkout.WaitForStatusAsync(created.Id, InvoiceStatus.Settled);
        Assert.Equal((InvoiceStatus.Settled, InvoiceExceptionStatus.PaidOver), (invoice.Status, invoice.ExceptionStatus));
        Assert.Equal(55m, Assert.Single(invoice.GetPayments(false)).Value);
        // The plugin moves nothing for the 15 over: the exchange was asked to redeem, and for nothing else.
        var row = await RowAsync(checkout.Host);
        Assert.Equal((GiftCardRedemptionState.Redeemed, (decimal?)55m), (row.State, row.Amount));
        Assert.Empty(account.Exchange.Money.Requests);
    }

    // ---- The card that is read first ------------------------------------------------------------------

    [Fact]
    public async Task Where_the_exchange_reads_a_card_first_the_page_is_told_what_it_holds_and_redeems_on_the_payer_s_yes()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await AccountAsync(checkout.Host, store.Id, ReadFirst);
        var created = await OpenedAsync(checkout, store, 100m);
        Desk(account).Add(Code, "USDT", 12.5m, Number);

        var asked = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = ReadFirst, Code = Code, Number = Number });

        Assert.Equal("{\"outcome\":\"confirm\",\"text\":\"This gift card holds 12.5 USDT. Redeeming it cannot be undone.\",\"asset\":\"USDT\",\"amount\":\"12.5\"}",
            Json(asked));
        Assert.Empty(Desk(account).Requests);
        Assert.Empty(await RowsAsync(checkout.Host));

        // The page sends back what it was told, as it was told it.
        var said = JObject.Parse(Json(asked));
        var answer = await EnterAsync(checkout, created.Id, new GiftCardRequest
        {
            Kind = ReadFirst, Code = Code, Number = Number,
            ConfirmAsset = said["asset"]!.Value<string>(), ConfirmAmount = said["amount"]!.Value<string>()
        });

        Assert.Equal("{\"outcome\":\"credited\",\"text\":\"The gift card was redeemed: 12.5 USDT were credited to this invoice.\",\"asset\":\"USDT\",\"amount\":\"12.5\"}",
            Json(answer));
        Assert.Single(Desk(account).Requests);
        Assert.Equal(12.5m, Assert.Single((await checkout.InvoiceAsync(created.Id)).GetPayments(false)).Value);
    }

    [Theory]
    [InlineData("USDT", "12,5")]
    [InlineData("USDT", "1.25e1")]
    [InlineData("USDT", " 12.5")]
    [InlineData("USDT", "-12.5")]
    [InlineData("USDT", "12.5 USDT")]
    [InlineData("USDT", "")]
    [InlineData("USDT", null)]
    [InlineData("USDT", "12.4")]
    [InlineData("USDC", "12.5")]
    [InlineData(null, "12.5")]
    public async Task A_yes_to_anything_but_what_the_card_holds_is_no_yes(string? asset, string? amount)
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await AccountAsync(checkout.Host, store.Id, ReadFirst);
        var created = await OpenedAsync(checkout, store, 100m);
        Desk(account).Add(Code, "USDT", 12.5m, Number);

        var answer = await EnterAsync(checkout, created.Id,
            new GiftCardRequest { Kind = ReadFirst, Code = Code, Number = Number, ConfirmAsset = asset, ConfirmAmount = amount });

        // The amount is digits and a point, the way the page was given it. Whatever else arrives, the payer
        // is asked again and nothing is redeemed.
        Assert.Equal("confirm", JObject.Parse(Json(answer))["outcome"]!.Value<string>());
        Assert.Empty(Desk(account).Requests);
    }

    [Theory]
    [InlineData("12.5")]
    [InlineData("12.50")]
    [InlineData("012.5")]
    public async Task A_yes_to_the_card_s_amount_counts_however_many_zeros_it_is_written_with(string amount)
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await AccountAsync(checkout.Host, store.Id, ReadFirst);
        var created = await OpenedAsync(checkout, store, 100m);
        Desk(account).Add(Code, "USDT", 12.5m, Number);

        var answer = await EnterAsync(checkout, created.Id,
            new GiftCardRequest { Kind = ReadFirst, Code = Code, Number = Number, ConfirmAsset = "USDT", ConfirmAmount = amount });

        Assert.Equal("credited", JObject.Parse(Json(answer))["outcome"]!.Value<string>());
    }

    // ---- What the endpoint answers when nothing is redeemed --------------------------------------------

    [Fact]
    public async Task What_cannot_be_an_entry_is_answered_with_a_sentence_for_the_payer_and_asks_nobody()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var listed = await AccountAsync(checkout.Host, store.Id, Listed);
        var readFirst = await AccountAsync(checkout.Host, store.Id, ReadFirst);
        var other = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.AddAccountAsync(other.Id);
        var created = await OpenedAsync(checkout, store, 100m);
        var plain = await OpenedAsync(checkout, other, 100m);
        var limits = new CheckoutLimits(true);
        async Task<string> Said(string invoiceId, GiftCardRequest? request)
        {
            var answer = await EnterAsync(checkout, invoiceId, request, limits);
            // An answer of the endpoint is always one the page can print: the call was let through.
            Assert.Equal(StatusCodes.Status200OK, Assert.IsType<OkObjectResult>(answer).StatusCode);
            var said = JObject.Parse(Json(answer));
            Assert.Equal(["outcome", "text", "asset", "amount"], said.Properties().Select(p => p.Name));
            Assert.Equal((JTokenType.Null, JTokenType.Null), (said["asset"]!.Type, said["amount"]!.Type));
            return said["outcome"]!.Value<string>() + ": " + said["text"]!.Value<string>();
        }

        // No body at all, as a call that is no page's would send it, and a body without a code.
        Assert.Equal("refused: Enter the code of the gift card.", await Said(created.Id, null));
        Assert.Equal("refused: Enter the code of the gift card.", await Said(created.Id, new GiftCardRequest { Kind = Listed }));
        Assert.Equal("refused: Enter the code of the gift card.", await Said(created.Id, new GiftCardRequest { Kind = Listed, Code = "   " }));
        // What no card has.
        Assert.Equal("refused: What was entered is too long, or holds a character no gift card has.",
            await Said(created.Id, new GiftCardRequest { Kind = Listed, Code = new string('A', GiftCardPayments.MaxCodeLength + 1) }));
        // An invoice nobody made, and one that is closed to payers.
        Assert.Equal("refused: This invoice cannot be paid with a gift card any more.", await Said("no-such-invoice", new GiftCardRequest { Kind = Listed, Code = Code }));
        // A gift card the store does not take: no kind, a kind nobody knows, and another store's.
        Assert.Equal("refused: This store does not take this gift card.", await Said(created.Id, new GiftCardRequest { Code = Code }));
        Assert.Equal("refused: This store does not take this gift card.", await Said(created.Id, new GiftCardRequest { Kind = "no-such-exchange", Code = Code }));
        Assert.Equal("refused: This store does not take this gift card.", await Said(plain.Id, new GiftCardRequest { Kind = Listed, Code = Code }));
        // The number, where the exchange reads the card by it.
        Assert.Equal("refused: The number of the gift card is needed as well.", await Said(created.Id, new GiftCardRequest { Kind = ReadFirst, Code = Code }));

        // None of these is a question to an exchange, so none used up the room of the payers who enter a card.
        Assert.Empty(limits.Asked);
        Assert.Empty(Desk(listed).Requests);
        Assert.Empty(Desk(readFirst).NumbersRead);
        Assert.Empty(await RowsAsync(checkout.Host));

        // A code the exchange does not know is one: it is counted, and the exchange is asked.
        Assert.Equal("refused: The exchange does not know this gift card. Check what you entered.", await Said(created.Id, new GiftCardRequest { Kind = Listed, Code = Code }));
        Assert.Equal([(ZoneLimits.PublicInvoices, "exchangepay-gift-card:" + created.Id)], limits.Asked);
        Assert.Single(Desk(listed).Requests);
    }

    // ---- The two limits ---------------------------------------------------------------------------------

    [Fact]
    public async Task An_invoice_that_was_tried_too_often_takes_no_more_cards_for_a_while_and_the_exchange_is_not_asked()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await AccountAsync(checkout.Host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);
        Desk(account).Add(Code, "USDT", 100m);
        var full = new CheckoutLimits(false);

        var answer = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code }, full);

        // The status says that the call was held back; the body is a sentence the page prints like any other.
        Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsType<ObjectResult>(answer).StatusCode);
        Assert.Equal("{\"outcome\":\"unavailable\",\"text\":\"" + TooOften + "\",\"asset\":null,\"amount\":null}", Json(answer));
        Assert.Equal([(ZoneLimits.PublicInvoices, "exchangepay-gift-card:" + created.Id)], full.Asked);
        Assert.Empty(Desk(account).Requests);
        Assert.Empty(await RowsAsync(checkout.Host));
        Assert.Empty((await checkout.InvoiceAsync(created.Id)).GetPayments(false));

        // The card is as good as it was: once there is room again it pays the invoice.
        var later = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code });
        Assert.Equal("credited", JObject.Parse(Json(later))["outcome"]!.Value<string>());
    }

    [Fact]
    public async Task The_limit_of_an_invoice_s_cards_is_not_the_one_of_its_network_picks()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await AccountAsync(checkout.Host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);
        var limits = new CheckoutLimits(true);
        var endpoint = CheckoutEndpoint.For(checkout, limits);

        await endpoint.SelectNetwork(created.Id, ExchangePayAssets.IdOf("USDT"), new() { Network = "tron" }, CancellationToken.None);
        await endpoint.EnterGiftCard(created.Id, new GiftCardRequest { Kind = Listed, Code = Code }, CancellationToken.None);

        // A payer who changed the network a few times can still enter a card, and the other way round.
        Assert.Equal([(ZoneLimits.PublicInvoices, "exchangepay-network:" + created.Id), (ZoneLimits.PublicInvoices, "exchangepay-gift-card:" + created.Id)],
            limits.Asked);
        Assert.Equal(("exchangepay-network", "exchangepay-gift-card"), (ExchangePayConstants.NetworkThrottleScope, ExchangePayConstants.GiftCardThrottleScope));
    }

    [Fact]
    public async Task A_caller_over_its_own_limit_is_answered_before_anything_is_read()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await AccountAsync(checkout.Host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);
        Desk(account).Add(Code, "USDT", 100m);
        var callers = new CheckoutRateLimit(new StillClock());
        var limits = new CheckoutLimits(true);
        Task<IActionResult> Call(string invoiceId, string caller = "198.51.100.23") =>
            CheckoutEndpoint.For(checkout, limits, callers: callers, caller: caller)
                .EnterGiftCard(invoiceId, new GiftCardRequest { Kind = Listed, Code = Code }, CancellationToken.None);

        // Somebody tries invoice ids, as many as one caller may at once. Each try is answered for what it is.
        for (var i = 0; i < CheckoutRateLimit.Burst; i++)
            Assert.Equal("refused", JObject.Parse(Json(await Call($"invented-{i}")))["outcome"]!.Value<string>());

        // From then on its calls are answered without a look at any invoice, the one that is there included.
        var known = await Call(created.Id);
        var invented = await Call("invented-again");
        foreach (var answer in new[] { known, invented })
        {
            Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsType<ObjectResult>(answer).StatusCode);
            Assert.Equal("{\"outcome\":\"unavailable\",\"text\":\"" + TooManyRequests + "\"}", Json(answer));
        }
        Assert.Empty(limits.Asked);
        Assert.Empty(Desk(account).Requests);
        // The count is the checkout's one count of a caller: who used it up on cards picks no network either.
        var pick = await CheckoutEndpoint.For(checkout, limits, callers: callers, caller: "198.51.100.23")
            .SelectNetwork(created.Id, ExchangePayAssets.IdOf("USDT"), new() { Network = "tron" }, CancellationToken.None);
        Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsType<ObjectResult>(pick).StatusCode);

        // Another caller is served.
        Assert.Equal("credited", JObject.Parse(Json(await Call(created.Id, "198.51.100.24")))["outcome"]!.Value<string>());
    }

    [Fact]
    public void The_endpoint_is_open_to_whoever_has_the_invoice_s_link_and_bounded()
    {
        var type = typeof(ExchangePayCheckoutController);
        var action = type.GetMethod(nameof(ExchangePayCheckoutController.EnterGiftCard))!;

        // A payer signs in nowhere, and the page of an invoice carries no anti-forgery token.
        Assert.NotNull(type.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.NotNull(action.GetCustomAttribute<IgnoreAntiforgeryTokenAttribute>());
        var route = Assert.Single(action.GetCustomAttributes<HttpPostAttribute>());
        Assert.Equal("i/{invoiceId}/exchangepay/gift-card", route.Template);
        Assert.Equal(ExchangePayConstants.GiftCardRoute, route.Template);
        Assert.Empty(action.GetCustomAttributes<HttpGetAttribute>());
        // The card is read from the body and from nowhere else: an address is written into logs.
        var body = Assert.Single(action.GetParameters(), p => p.ParameterType == typeof(GiftCardRequest));
        Assert.NotNull(body.GetCustomAttribute<FromBodyAttribute>());
        Assert.Equal(["invoiceId", "request", "cancellationToken"], action.GetParameters().Select(p => p.Name));
        // The server stops reading a larger body by itself, and the longest entry fits many times.
        var limit = action.GetCustomAttribute<RequestSizeLimitAttribute>();
        Assert.NotNull(limit);
        var bytes = (long)typeof(RequestSizeLimitAttribute).GetField("_bytes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(limit)!;
        Assert.Equal(4096, bytes);
        Assert.True(GiftCardPayments.MaxCodeLength + GiftCardPayments.MaxNumberLength + GiftCardPayments.MaxPassphraseLength < bytes / 4);
        // What the payer typed is in no text the request's class would give of itself.
        Assert.False(typeof(GiftCardRequest).GetMethod(nameof(ToString), Type.EmptyTypes)!.DeclaringType == typeof(GiftCardRequest));
    }

    [Fact]
    public async Task What_the_endpoint_tells_the_payer_about_a_card_is_said_in_the_server_s_language()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await AccountAsync(checkout.Host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);
        Desk(account).Add(Code, "USDT", 25m);
        // A translation is looked up by the sentence with its places still open.
        var translations = new TranslatedLocalizer(new()
        {
            ["The gift card was redeemed: {0} {1} were credited to this invoice."] = "Hediye kartı bozduruldu: bu faturaya {0} {1} işlendi.",
            ["Enter the code of the gift card."] = "Hediye kartının kodunu girin.",
            [TooOften] = "Bu fatura için çok fazla hediye kartı girildi. Biraz bekleyip yeniden deneyin.",
            [TooManyRequests] = "Çok fazla istek. Lütfen biraz bekleyip yeniden deneyin."
        });
        Task<IActionResult> Call(GiftCardRequest? request, bool room = true, CheckoutRateLimit? callers = null) =>
            CheckoutEndpoint.For(checkout, new CheckoutLimits(room), translations, callers).EnterGiftCard(created.Id, request, CancellationToken.None);

        var missing = await Call(null);
        var held = await Call(new GiftCardRequest { Kind = Listed, Code = Code }, room: false);
        var callers = new CheckoutRateLimit(new StillClock());
        for (var i = 0; i < CheckoutRateLimit.Burst; i++)
            await Call(null, callers: callers);
        var over = await Call(null, callers: callers);
        var credited = await Call(new GiftCardRequest { Kind = Listed, Code = Code });

        Assert.Equal("Hediye kartının kodunu girin.", JObject.Parse(Json(missing))["text"]!.Value<string>());
        Assert.Equal("Bu fatura için çok fazla hediye kartı girildi. Biraz bekleyip yeniden deneyin.", JObject.Parse(Json(held))["text"]!.Value<string>());
        Assert.Equal("Çok fazla istek. Lütfen biraz bekleyip yeniden deneyin.", JObject.Parse(Json(over))["text"]!.Value<string>());
        Assert.Equal("Hediye kartı bozduruldu: bu faturaya 25 USDT işlendi.", JObject.Parse(Json(credited))["text"]!.Value<string>());
        // The outcome is for the page's script and stays as it is in every language.
        Assert.Equal("credited", JObject.Parse(Json(credited))["outcome"]!.Value<string>());
    }

    [Fact]
    public async Task Nothing_a_payer_types_at_the_checkout_reaches_a_log()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var listed = await AccountAsync(checkout.Host, store.Id, Listed);
        var readFirst = await AccountAsync(checkout.Host, store.Id, ReadFirst);
        var created = await OpenedAsync(checkout, store, 100m);
        const string passphrase = "open sesame 7731";
        const string wrong = "WBcode-9999-ZZZZ";
        Desk(listed).Add(Code, "USDT", 10m, passphrase: passphrase);
        Desk(readFirst).Add("BNcode-0002-EFGH", "USDT", 5m, Number);

        await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = wrong, Passphrase = passphrase });
        await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code, Passphrase = passphrase });
        await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = ReadFirst, Code = "BNcode-0002-EFGH", Number = Number });
        await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = ReadFirst, Code = "BNcode-0002-EFGH", Number = Number, ConfirmAsset = "USDT", ConfirmAmount = "5" });
        Assert.Equal(2, (await checkout.InvoiceAsync(created.Id)).GetPayments(false).Count);

        var written = checkout.Host.Logs.Everything + "\n" + await checkout.InvoiceLogTextAsync(created.Id);
        Assert.NotEmpty(written);
        foreach (var typed in new[] { Code, wrong, "BNcode-0002-EFGH", Number, passphrase })
            Assert.DoesNotContain(typed, written, StringComparison.OrdinalIgnoreCase);
    }

    // ---- What the page is told to offer ---------------------------------------------------------------

    [Fact]
    public async Task The_checkout_of_a_store_that_takes_gift_cards_is_told_which_and_how_to_ask_for_them()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var first = await AccountAsync(checkout.Host, store.Id, Listed);
        checkout.Host.Advance(TimeSpan.FromSeconds(1));
        await AccountAsync(checkout.Host, store.Id, ReadFirst);
        checkout.Host.Advance(TimeSpan.FromSeconds(1));
        // A second account at the same exchange adds nothing to the offer, and neither does one without cards.
        await AccountAsync(checkout.Host, store.Id, Listed);
        await checkout.Host.AddAccountAsync(store.Id, "okx");
        var before = (first.Exchange.AccountCalls, first.Exchange.NetworkCalls);

        var created = await OpenedAsync(checkout, store, 100m);

        var details = await checkout.DetailsAsync(created.Id);
        Assert.Equal([Listed, ReadFirst], details.GiftCards);
        var handler = checkout.Handler();
        var data = new ExchangePayCheckoutModelExtension(handler.Asset).BuildData(created.Id, details);
        var cards = Assert.IsType<JObject>(data["giftCards"]);
        Assert.Equal(["path", "kinds"], cards.Properties().Select(p => p.Name));
        // The address belongs to the invoice and is the endpoint's route, relative to the server's root like the pick's.
        Assert.Equal($"i/{created.Id}/exchangepay/gift-card", cards["path"]!.Value<string>());
        Assert.Equal(ExchangePayConstants.GiftCardRoute.Replace("{invoiceId}", created.Id), cards["path"]!.Value<string>());
        // Each kind under the product's own name, with its fields named as the exchange prints them on the card.
        Assert.Equal(
            "[{\"id\":\"whitebit\",\"name\":\"WhiteBIT Code\",\"codeLabel\":\"Code\",\"numberLabel\":null,\"passphrase\":true}," +
            "{\"id\":\"binance\",\"name\":\"Binance Gift Card\",\"codeLabel\":\"Redemption code\",\"numberLabel\":\"Gift Card Number\",\"passphrase\":false}]",
            cards["kinds"]!.ToString(Formatting.None));
        // Still nothing of the accounts themselves, and no exchange was asked to make the offer.
        var text = data.ToString(Formatting.None);
        foreach (var hidden in new[] { first.Id, first.ApiKey, store.Id, "okx" })
            Assert.DoesNotContain(hidden, text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, (first.Exchange.AccountCalls, first.Exchange.NetworkCalls));
        Assert.Empty(Desk(first).Requests);
    }

    [Fact]
    public async Task The_checkout_of_a_store_without_gift_cards_is_told_nothing_about_them_and_its_prompt_is_stored_as_before()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await checkout.Host.AddAccountAsync(store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);

        var prompt = await checkout.PromptAsync(created.Id);
        var details = ExchangePayJson.ParsePromptDetails(prompt.Details);
        Assert.Null(details.GiftCards);
        Assert.DoesNotContain("giftCards", ((JObject)prompt.Details).Properties().Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        var data = new ExchangePayCheckoutModelExtension(checkout.Handler().Asset).BuildData(created.Id, details);
        Assert.Null(data["giftCards"]);
        Assert.DoesNotContain("gift", data.ToString(Formatting.None), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_offer_no_exchange_of_this_version_answers_to_is_left_off_the_page()
    {
        var asset = ExchangePayAssets.FromConfiguration(null).All.First(a => a.Code == "USDT");
        var extension = new ExchangePayCheckoutModelExtension(asset);

        // A prompt made by another version, or by one whose exchange lost its gift cards since.
        var some = extension.BuildData("inv-1", new ExchangePayPromptDetails { GiftCards = ["no-such-exchange", Listed, "okx", Listed] });
        Assert.Equal([Listed], some["giftCards"]!["kinds"]!.Select(kind => kind["id"]!.Value<string>()));
        var none = extension.BuildData("inv-1", new ExchangePayPromptDetails { GiftCards = ["no-such-exchange", "okx"] });
        Assert.Null(none["giftCards"]);
        Assert.Null(extension.BuildData("inv-1", new ExchangePayPromptDetails { GiftCards = [] })["giftCards"]);
        // An invoice id is written into the address the way any part of an address is.
        Assert.Equal("i/a%20b%2Fc/exchangepay/gift-card",
            extension.BuildData("a b/c", new ExchangePayPromptDetails { GiftCards = [Listed] })["giftCards"]!["path"]!.Value<string>());
    }

    [Fact]
    public async Task What_the_prompt_offered_stays_with_it_through_a_pick_and_a_change_of_network()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await AccountAsync(checkout.Host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);
        Assert.Equal([Listed], (await checkout.DetailsAsync(created.Id)).GiftCards);

        Assert.True((await checkout.PickAsync(created.Id, "tron")).Ok);
        var picked = await checkout.DetailsAsync(created.Id);
        Assert.True(picked.HasSelection);
        Assert.Equal([Listed], picked.GiftCards);

        Assert.True((await checkout.PickAsync(created.Id, "ethereum")).Ok);
        var changed = await checkout.DetailsAsync(created.Id);
        Assert.Equal(("ethereum", true), (changed.NetworkId, changed.HasSelection));
        Assert.Equal([Listed], changed.GiftCards);
        // And the page is told so at every step.
        var data = new ExchangePayCheckoutModelExtension(checkout.Handler().Asset).BuildData(created.Id, changed);
        Assert.Equal([Listed], data["giftCards"]!["kinds"]!.Select(kind => kind["id"]!.Value<string>()));
        Assert.NotNull(data["selected"]);
    }

    [Fact]
    public async Task With_one_network_the_address_is_shown_at_once_and_the_gift_cards_are_offered_beside_it()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await checkout.Host.AddAccountAsync(store.Id, Listed, configure: e => e.Offer("USDT", "tron", "TRX"));
        Assert.True((await checkout.Host.Accounts.UpdateAsync(store.Id, account.Id, new AccountUpdate { TakeGiftCards = true })).Ok);

        var created = await OpenedAsync(checkout, store, 100m);

        var details = await checkout.DetailsAsync(created.Id);
        Assert.True(details.HasSelection);
        Assert.Equal([Listed], details.GiftCards);
    }

    [Fact]
    public void Whatever_writes_a_prompt_anew_keeps_the_gift_cards_it_offered()
    {
        var asset = ExchangePayAssets.FromConfiguration(null).All.First(a => a.Code == "USDT");
        PromptNetwork[] networks = [new() { Id = "tron", Name = "Tron (TRC20)" }];
        var reservation = new ReservationData
        {
            Id = "res-1", StoreId = "s", InvoiceId = "inv-1", AccountId = "acc-1", AccountKey = "whitebit:uid", Asset = "USDT", NetworkId = "tron",
            Chain = "TRX", Address = "T-address", Mode = MatchMode.ReservedAddress
        };
        var prompt = new PaymentPrompt { PaymentMethodId = ExchangePayAssets.GetPaymentMethodId("USDT") };

        // A prompt that never held anything offers nothing, whichever way it is written.
        ExchangePayPromptService.ApplyNoSelection(prompt, asset, MatchMode.ReservedAddress, networks);
        Assert.Null(ExchangePayJson.ParsePromptDetails(prompt.Details).GiftCards);
        ExchangePayPromptService.Apply(prompt, asset, reservation, null, networks);
        Assert.Null(ExchangePayJson.ParsePromptDetails(prompt.Details).GiftCards);

        ExchangePayPromptService.OfferGiftCards(prompt, [Listed, ReadFirst]);
        // The offer is added to what the prompt holds and takes nothing of it away.
        var offered = ExchangePayJson.ParsePromptDetails(prompt.Details);
        Assert.Equal([Listed, ReadFirst], offered.GiftCards);
        Assert.Equal(("tron", "T-address", "res-1"), (offered.NetworkId, offered.Address, offered.ReservationId));

        // A renewal that finds no account writes the prompt without a selection; a pick writes one with it.
        ExchangePayPromptService.ApplyNoSelection(prompt, asset, MatchMode.ReservedAddress, networks);
        var renewed = ExchangePayJson.ParsePromptDetails(prompt.Details);
        Assert.False(renewed.HasSelection);
        Assert.Equal([Listed, ReadFirst], renewed.GiftCards);
        ExchangePayPromptService.Apply(prompt, asset, reservation, null, networks);
        var picked = ExchangePayJson.ParsePromptDetails(prompt.Details);
        Assert.True(picked.HasSelection);
        Assert.Equal([Listed, ReadFirst], picked.GiftCards);
        // Forgetting the network forgets no offer.
        picked.ClearSelection();
        Assert.Equal([Listed, ReadFirst], picked.GiftCards);

        // An offer of nothing takes the offer away, and is stored as no offer at all.
        ExchangePayPromptService.OfferGiftCards(prompt, []);
        Assert.Null(ExchangePayJson.ParsePromptDetails(prompt.Details).GiftCards);
        Assert.DoesNotContain("giftCards", ((JObject)prompt.Details).Properties().Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Who_reads_the_invoice_without_the_right_to_see_the_store_s_accounts_is_not_told_which_gift_cards_it_takes()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        await AccountAsync(checkout.Host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);
        var handler = checkout.Handler();

        var stripped = handler.ParsePaymentPromptDetails((await checkout.PromptAsync(created.Id)).Details);
        Assert.Equal([Listed], stripped.GiftCards);
        handler.StripDetailsForNonOwner(stripped);

        Assert.Null(stripped.GiftCards);
        Assert.DoesNotContain(Listed, ExchangePayJson.ToToken(stripped).ToString(Formatting.None), StringComparison.OrdinalIgnoreCase);
    }

    // ---- The offer and the entry read the same accounts ---------------------------------------------

    [Theory]
    [InlineData("switched off")]
    [InlineData("disabled")]
    [InlineData("rejected by the exchange")]
    [InlineData("not receiving")]
    [InlineData("another store's")]
    public async Task What_an_entry_would_turn_down_for_the_account_s_sake_is_not_offered(string how)
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var elsewhere = await checkout.AddStoreAsync(NewStoreId());
        // The store is paid through one account that takes no gift card, so its checkout opens either way.
        await checkout.Host.AddAccountAsync(store.Id);
        var account = await AccountAsync(checkout.Host, how == "another store's" ? elsewhere.Id : store.Id, Listed);
        Assert.Equal(how == "another store's" ? [] : [Listed], await checkout.Prompts.GiftCardsAsync(store.Id));
        await using (var db = checkout.Host.Database.CreateContext())
        {
            var row = await db.Accounts.SingleAsync(a => a.Id == account.Id);
            switch (how)
            {
                case "switched off": row.TakeGiftCards = false; break;
                case "disabled": row.Enabled = false; break;
                case "rejected by the exchange": row.AuthFailedAt = checkout.Host.Now; break;
                case "not receiving": row.Role = AccountRole.Main; break;
            }
            await db.SaveChangesAsync();
        }
        Desk(account).Add(Code, "USDT", 10m);

        Assert.Empty(await checkout.Prompts.GiftCardsAsync(store.Id));
        var created = await OpenedAsync(checkout, store, 100m);
        Assert.Null((await checkout.DetailsAsync(created.Id)).GiftCards);
        var answer = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code });
        Assert.Equal("refused: This store does not take this gift card.",
            JObject.Parse(Json(answer))["outcome"]!.Value<string>() + ": " + JObject.Parse(Json(answer))["text"]!.Value<string>());
        Assert.Empty(Desk(account).Requests);
    }

    [Fact]
    public async Task The_offer_is_made_in_the_order_the_accounts_are_tried_and_the_entry_goes_to_the_first_of_its_exchange()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var later = await AccountAsync(checkout.Host, store.Id, ReadFirst);
        checkout.Host.Advance(TimeSpan.FromSeconds(1));
        var second = await AccountAsync(checkout.Host, store.Id, Listed);
        checkout.Host.Advance(TimeSpan.FromSeconds(1));
        var preferred = await AccountAsync(checkout.Host, store.Id, Listed);
        await using (var db = checkout.Host.Database.CreateContext())
        {
            // The merchant put the youngest account first.
            (await db.Accounts.SingleAsync(a => a.Id == preferred.Id)).Priority = -1;
            await db.SaveChangesAsync();
        }
        Desk(preferred).Add(Code, "USDT", 10m);
        Desk(second).Add(Code, "USDT", 10m);

        Assert.Equal([Listed, ReadFirst], await checkout.Prompts.GiftCardsAsync(store.Id));
        var created = await OpenedAsync(checkout, store, 100m);
        var answer = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code });

        Assert.Equal("credited", JObject.Parse(Json(answer))["outcome"]!.Value<string>());
        Assert.Single(Desk(preferred).Requests);
        Assert.Empty(Desk(second).Requests);
        Assert.Empty(Desk(later).Requests);
    }

    [Fact]
    public async Task An_open_invoice_keeps_what_it_offered_and_an_entry_is_judged_by_the_accounts_as_they_are_now()
    {
        await using var checkout = await Checkout.CreateAsync(database);
        var store = await checkout.AddStoreAsync(NewStoreId());
        var account = await AccountAsync(checkout.Host, store.Id, Listed);
        var created = await OpenedAsync(checkout, store, 100m);
        Desk(account).Add(Code, "USDT", 10m);

        // The merchant switches gift cards off while the payer looks at the page.
        Assert.True((await checkout.Host.Accounts.UpdateAsync(store.Id, account.Id, new AccountUpdate { TakeGiftCards = false })).Ok);

        // The page of this invoice still shows the offer it was made with.
        Assert.Equal([Listed], (await checkout.DetailsAsync(created.Id)).GiftCards);
        // The card is not taken: the entry reads the account, not the page.
        var answer = await EnterAsync(checkout, created.Id, new GiftCardRequest { Kind = Listed, Code = Code });
        Assert.Equal("This store does not take this gift card.", JObject.Parse(Json(answer))["text"]!.Value<string>());
        Assert.Empty(Desk(account).Requests);
        // An invoice made from then on offers nothing.
        var next = await OpenedAsync(checkout, store, 100m);
        Assert.Null((await checkout.DetailsAsync(next.Id)).GiftCards);
    }

    // ---- The limit inside the service -----------------------------------------------------------------

    [Fact]
    public async Task The_service_asks_its_caller_s_limit_once_per_entry_that_would_reach_the_exchange_and_never_without_one()
    {
        await using var host = await TestHost.CreateAsync(database);
        const string storeId = "store-card-limit";
        var account = await AccountAsync(host, storeId, Listed);
        host.OpenInvoice(storeId, "inv-limit");
        Desk(account).Add(Code, "USDT", 10m);
        var asked = 0;
        Task<bool> Limit(bool room)
        {
            asked++;
            return Task.FromResult(room);
        }

        var held = await Cards(host).EnterAsync(Entry("inv-limit", Listed, Code), () => Limit(false));
        Assert.Equal((GiftCardOutcome.Unavailable, GiftCardPayments.TooOftenText, 1), (held.Outcome, held.Text.Template, asked));
        Assert.Equal(TooOften, GiftCardPayments.TooOftenText);
        Assert.Empty(held.Text.Arguments);
        Assert.Empty(Desk(account).Requests);
        Assert.Empty(await RowsAsync(host));

        var through = await Cards(host).EnterAsync(Entry("inv-limit", Listed, Code), () => Limit(true));
        Assert.Equal((GiftCardOutcome.Credited, 2), (through.Outcome, asked));

        // Without a limit given, as the plugin's own callers enter, none is asked and the entry goes on.
        host.OpenInvoice(storeId, "inv-limit-2");
        Desk(account).Add("WBcode-0002-EFGH", "USDT", 10m);
        var own = await Cards(host).EnterAsync(Entry("inv-limit-2", Listed, "WBcode-0002-EFGH"), null);
        Assert.Equal((GiftCardOutcome.Credited, 2), (own.Outcome, asked));
    }
}
