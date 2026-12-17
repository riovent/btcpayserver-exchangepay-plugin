using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static BTCPayServer.Plugins.ExchangePay.Tests.Support.GiftCardScene;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// Paying an invoice with a gift card: what a payer's entry leads to at an exchange that redeems a code
/// unseen and at one that reads a card first, what is written down of it, what the invoice gets, and what
/// is never sent.
/// </summary>
public sealed class GiftCardPaymentsTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-cards";
    private const string Code = "WBcode-0001-ABCD";
    private const string Number = "6000100020003000";
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static FakeGiftCardDesk Desk(TestAccount account) => account.Exchange.GiftCards;

    /// <summary>An entry at the exchange that reads a card first, made twice: once to be told what it holds, once with a yes to that.</summary>
    private static async Task<GiftCardAnswer> EnterReadFirstAsync(TestHost host, string invoiceId, string code, string number)
    {
        var told = await Cards(host).EnterAsync(Entry(invoiceId, ReadFirst, code, number));
        if (told.Outcome != GiftCardOutcome.Confirm)
            return told;
        return await Cards(host).EnterAsync(Entry(invoiceId, ReadFirst, code, number, confirmAsset: told.Asset, confirmAmount: told.Amount));
    }

    // ---- A card that is redeemed ------------------------------------------------------------------

    [Fact]
    public async Task A_code_the_exchange_redeems_pays_the_invoice_with_what_the_card_held()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25.50m);

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal(GiftCardOutcome.Credited, answer.Outcome);
        Assert.Equal(GiftCardPayments.CreditedText, answer.Text.Template);
        Assert.Equal("The gift card was redeemed: 25.5 USDT were credited to this invoice.", Said(answer));
        Assert.Equal(("USDT", 25.50m), (answer.Asset, answer.Amount));

        var row = await RowAsync(host);
        Assert.Equal(GiftCardRedemptionState.Redeemed, row.State);
        Assert.Equal((Store, "inv-1", account.Id, account.AccountKey), (row.StoreId, row.InvoiceId, row.AccountId, row.AccountKey));
        Assert.Equal(("USDT", 25.50m, "redemption-1"), (row.Asset, row.Amount, row.Reference));
        Assert.Equal(GiftCardPayments.HashOf(Code), row.CodeHash);
        Assert.Equal("ABCD", row.CodeHint);
        Assert.Null(row.Number);
        Assert.Null(row.ProtectedCode);
        Assert.Null(row.NextLookupAt);
        Assert.Null(row.Refusal);
        Assert.Null(row.Detail);
        Assert.False(row.AtCheck);
        Assert.Equal(0, row.Lookups);
        Assert.Equal((host.Now, host.Now, host.Now), (row.CreatedAt, row.SentAt, row.RedeemedAt));
        Assert.NotNull(row.SentAtByDatabase);

        // The card's money is a row among the deposits, owned by the invoice, with an id no exchange gives.
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal(DepositService.GiftCardIdPrefix + row.Id, deposit.DepositId);
        Assert.Equal(row.DepositRowId, deposit.Id);
        Assert.Equal((account.Id, account.AccountKey, "USDT", 25.50m), (deposit.AccountId, deposit.AccountKey, deposit.Asset, deposit.Amount));
        Assert.Equal((DepositState.Settled, "redeemed", true), (deposit.State, deposit.RawStatus, deposit.IsInternal));
        Assert.Equal((Store, "inv-1", ExchangePayAssets.IdOf("USDT")), (deposit.StoreId, deposit.InvoiceId, deposit.PaymentMethodId));
        Assert.Equal(AttributionKind.Matched, deposit.Attribution);
        Assert.Equal("Redeemed from a WhiteBIT Code at the checkout of this invoice.", deposit.Reason);
        Assert.Equal((host.Now, host.Now, host.Now), (deposit.Timestamp, deposit.FirstSeen, deposit.LastSeen));
        Assert.NotNull(deposit.CreditedSeenAt);
        Assert.False(deposit.AssignedManually);
        Assert.Null(deposit.ReservationId);
        Assert.Null(deposit.SetAsideAt);

        // Its payment is written the way every deposit's is.
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal(("inv-1", ExchangePayAssets.IdOf("USDT"), "USDT", 25.50m), (payment.InvoiceId, payment.PaymentMethodId, payment.Asset, payment.Amount));
        Assert.Equal(RecordedPaymentStatus.Settled, payment.Status);
        Assert.Equal(DepositPaymentMapping.PaymentId(account.AccountKey, deposit.DepositId), payment.PaymentId);
        Assert.Equal(0m, payment.AmountOffset);
        Assert.Equal(host.Now, payment.ReceivedAt);
        Assert.Equal((deposit.DepositId, account.Id, "whitebit", true), (payment.Details.DepositId, payment.Details.AccountId, payment.Details.Exchange, payment.Details.IsInternal));
        Assert.False(payment.Details.AssignedManually);
        Assert.Equal((payment.PaymentId, nameof(RecordedPaymentStatus.Settled)), (deposit.PaymentId, deposit.PaymentStatus));

        // The invoice's own log says what paid it, by the card's last characters and never by its code.
        Assert.Equal(("inv-1", "A WhiteBIT Code ending in ABCD was redeemed for this invoice: 25.5 USDT.", false), Assert.Single(host.Payments.Logs));

        // The exchange was asked once, with the code, and was told nothing that names the invoice.
        var request = Assert.Single(Desk(account).Requests);
        Assert.Equal(Code, request.Code);
        Assert.Null(request.Passphrase);
        Assert.Equal(24, request.PayerReference!.Length);
        Assert.All(request.PayerReference, c => Assert.True(char.IsAsciiHexDigitLower(c)));
        Assert.DoesNotContain("inv-1", request.PayerReference, StringComparison.Ordinal);
        Assert.Empty(Desk(account).NumbersRead);
        Assert.Empty(Desk(account).Lookups);
    }

    [Fact]
    public async Task The_exchange_s_time_of_a_redemption_is_the_time_of_the_money()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);
        // The exchange's clock is three seconds behind this server's.
        Desk(account).Clock = host.Now - 3 * Second;

        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Outcome);

        Assert.Equal(host.Now - 3 * Second, (await RowAsync(host)).RedeemedAt);
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal(host.Now - 3 * Second, deposit.Timestamp);
        Assert.Equal(host.Now, deposit.FirstSeen);
        Assert.Equal(host.Now - 3 * Second, Assert.Single(host.Payments.Added).ReceivedAt);
    }

    [Fact]
    public async Task A_card_pays_in_its_own_asset_when_the_invoice_takes_several()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1", "USDT", "USDC");
        // The exchange writes the asset in small letters and with a blank.
        Desk(account).Add(Code, " usdc", 40m);

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((GiftCardOutcome.Credited, "USDC", 40m), (answer.Outcome, answer.Asset, answer.Amount));
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal((ExchangePayAssets.IdOf("USDC"), "USDC", 40m), (payment.PaymentMethodId, payment.Asset, payment.Amount));
        Assert.Equal(("USDC", ExchangePayAssets.IdOf("USDC")), ((await host.AllDepositsAsync()).Single().Asset, (await host.AllDepositsAsync()).Single().PaymentMethodId));
        Assert.Equal("USDC", (await RowAsync(host)).Asset);
    }

    [Theory]
    [InlineData(Listed, "pass phrase", "pass phrase")]
    [InlineData(Listed, "", null)]
    [InlineData(Listed, null, null)]
    [InlineData(ReadFirst, "pass phrase", null)]
    public async Task A_passphrase_goes_with_the_code_only_where_the_exchange_takes_one_and_one_was_typed(string exchange, string? typed, string? sent)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, exchange);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m, number: Number, passphrase: sent);

        var answer = await Cards(host).EnterAsync(Entry("inv-1", exchange, Code, Number, typed, confirmAsset: "USDT", confirmAmount: 25m));

        Assert.Equal(GiftCardOutcome.Credited, answer.Outcome);
        Assert.Equal(sent, Assert.Single(Desk(account).Requests).Passphrase);
    }

    [Fact]
    public async Task Blanks_in_a_code_and_in_a_number_mean_nothing_and_a_passphrase_keeps_its_own()
    {
        await using var host = await TestHost.CreateAsync(database);
        var listed = await AccountAsync(host, Store, Listed);
        var readFirst = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice(Store, "inv-2");
        Desk(listed).Add(Code, "USDT", 25m, passphrase: " two words ");
        Desk(readFirst).Add("BNCODE0001WXYZ", "USDT", 10m, number: Number);

        var first = await Cards(host).EnterAsync(Entry("inv-1", Listed, "  WBcode-0001 -ABCD\t", passphrase: " two words "));
        var second = await Cards(host).EnterAsync(Entry("inv-2", ReadFirst, "BNCODE 0001 WXYZ", "6000 1000 2000 3000", confirmAsset: "usdt ", confirmAmount: 10m));

        Assert.Equal(GiftCardOutcome.Credited, first.Outcome);
        Assert.Equal((Code, " two words "), (Desk(listed).Requests.Single().Code, Desk(listed).Requests.Single().Passphrase));
        Assert.Equal(GiftCardOutcome.Credited, second.Outcome);
        Assert.Equal("BNCODE0001WXYZ", Desk(readFirst).Requests.Single().Code);
        Assert.Equal([Number], Desk(readFirst).NumbersRead);
        Assert.Equal(Number, (await RowsAsync(host)).Single(r => r.InvoiceId == "inv-2").Number);
    }

    [Fact]
    public async Task What_redeems_a_card_is_nowhere_but_at_the_exchange()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice(Store, "inv-2");
        const string passphrase = "open-sesame-77";
        const string lost = "WBcode-0002-LOST";
        Desk(account).Add(Code, "USDT", 25m, passphrase: passphrase);
        Desk(account).Add(lost, "USDT", 5m, passphrase: passphrase);

        var entry = Entry("inv-1", Listed, Code, passphrase: passphrase);
        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(entry)).Outcome);
        // A second card whose answer never arrives: its code is kept for the lookup, and only as a secret.
        Desk(account).AnswerLost = new HttpRequestException("The connection was reset.");
        Assert.Equal(GiftCardOutcome.Unknown, (await Cards(host).EnterAsync(Entry("inv-2", Listed, lost, passphrase: passphrase))).Outcome);

        foreach (var secret in new[] { Code, lost, passphrase })
        {
            Assert.DoesNotContain(secret, host.Logs.Everything, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, entry.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(host.Payments.Logs, l => l.Message.Contains(secret, StringComparison.OrdinalIgnoreCase));
            foreach (var table in new[] { "GiftCardRedemptions", "Deposits" })
            {
                Assert.Equal(0L, await database.ScalarAsync<long>(
                    $"SELECT count(*) FROM \"{ExchangePayConstants.DatabaseSchema}\".\"{table}\" t WHERE t::text ILIKE '%{secret}%'"));
            }
        }
        var rows = await RowsAsync(host);
        Assert.Null(rows.Single(r => r.InvoiceId == "inv-1").ProtectedCode);
        var kept = rows.Single(r => r.InvoiceId == "inv-2").ProtectedCode;
        Assert.True(host.Secrets.TryUnprotect(kept, out var read));
        Assert.Equal(lost, read);
        Assert.Equal("LOST", rows.Single(r => r.InvoiceId == "inv-2").CodeHint);
    }

    [Theory]
    [InlineData("ABCD1234", "1234")]
    [InlineData("ABCD123", "")]
    [InlineData("A", "")]
    public void Only_a_code_of_eight_characters_or_more_shows_its_last_four(string code, string hint) =>
        Assert.Equal(hint, GiftCardPayments.HintOf(code));

    [Fact]
    public async Task A_short_code_is_named_by_nothing_in_the_invoice_s_log()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add("SHORT7", "USDT", 25m);

        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-1", Listed, "SHORT7"))).Outcome);

        Assert.Equal("", (await RowAsync(host)).CodeHint);
        Assert.Equal("A WhiteBIT Code was redeemed for this invoice: 25 USDT.", Assert.Single(host.Payments.Logs).Message);
    }

    // ---- A card that is read first ----------------------------------------------------------------

    [Fact]
    public async Task A_card_that_is_read_first_is_redeemed_only_after_a_yes_to_what_it_holds()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 12.5m, number: Number);

        var told = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number));

        Assert.Equal((GiftCardOutcome.Confirm, "USDT", 12.5m), (told.Outcome, told.Asset, told.Amount));
        Assert.Equal(GiftCardPayments.ConfirmText, told.Text.Template);
        Assert.Equal("This gift card holds 12.5 USDT. Redeeming it cannot be undone.", Said(told));
        // Nothing left this server but the read, and nothing was written down.
        Assert.Equal([Number], Desk(account).NumbersRead);
        Assert.Empty(Desk(account).Requests);
        Assert.Empty(await RowsAsync(host));
        Assert.Empty(await host.AllDepositsAsync());

        var answer = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number, confirmAsset: "USDT", confirmAmount: 12.5m));

        Assert.Equal((GiftCardOutcome.Credited, "USDT", 12.5m), (answer.Outcome, answer.Asset, answer.Amount));
        // The card is read again right before it is redeemed.
        Assert.Equal([Number, Number], Desk(account).NumbersRead);
        Assert.Equal(Code, Assert.Single(Desk(account).Requests).Code);
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Redeemed, Number, "USDT", 12.5m), (row.State, row.Number, row.Asset, row.Amount));
        Assert.Null(row.ProtectedCode);
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal("Redeemed from a Binance Gift Card at the checkout of this invoice.", deposit.Reason);
        Assert.Equal(12.5m, Assert.Single(host.Payments.Added).Amount);
    }

    [Theory]
    [InlineData("USDT", 12.49)]
    [InlineData("USDC", 12.5)]
    [InlineData(null, 12.5)]
    [InlineData("USDT", null)]
    public async Task A_yes_to_something_else_than_the_card_holds_now_is_asked_again(string? asset, double? amount)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1", "USDT", "USDC");
        Desk(account).Add(Code, "USDT", 12.5m, number: Number);

        var told = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number, confirmAsset: asset, confirmAmount: (decimal?)amount));

        Assert.Equal((GiftCardOutcome.Confirm, "USDT", 12.5m), (told.Outcome, told.Asset, told.Amount));
        Assert.Empty(Desk(account).Requests);
        Assert.Empty(await RowsAsync(host));
    }

    [Theory]
    [InlineData("the asset")]
    [InlineData("a blank asset")]
    [InlineData("the amount")]
    public async Task A_read_that_does_not_say_what_the_card_holds_redeems_nothing(string left)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 12.5m, number: Number);
        // The card can be redeemed, says the exchange, and leaves a part of what it holds out.
        Desk(account).ReadAs = read => left switch
        {
            "the asset" => read with { Asset = null },
            "a blank asset" => read with { Asset = " " },
            _ => read with { Amount = null }
        };

        // Without a yes, and with a yes to what the card does hold.
        var first = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number));
        var second = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number, confirmAsset: "USDT", confirmAmount: 12.5m));

        // The payer says yes to what a card holds. With nothing to say yes to, the code stays on this server.
        Assert.All(new[] { first, second }, answer => Assert.Equal((GiftCardOutcome.Unavailable, GiftCardPayments.NotAskedText), (answer.Outcome, answer.Text.Template)));
        Assert.Equal(2, Desk(account).NumbersRead.Count);
        Assert.Empty(Desk(account).Requests);
        Assert.Empty(await RowsAsync(host));
        Assert.Contains(host.Logs.Of<GiftCardPayments>(), l => l.Level == LogLevel.Warning && l.Message.Contains("the exchange did not say what it holds", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_card_that_reads_as_redeemable_and_holds_nothing_is_refused_like_one_that_cannot_be_redeemed(int holds)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 12.5m, number: Number);
        Desk(account).ReadAs = read => read with { Amount = holds };

        // Without a yes, and with a yes to the nothing the read spoke of.
        var first = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number));
        var second = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number, confirmAsset: "USDT", confirmAmount: holds));

        // Nothing pays nothing. The payer is not asked to say yes to it, and a yes does not send the code.
        Assert.All(new[] { first, second }, answer => Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.WrongText), (answer.Outcome, answer.Text.Template)));
        Assert.Equal(2, Desk(account).NumbersRead.Count);
        Assert.Empty(Desk(account).Requests);
        var rows = await RowsAsync(host);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal((GiftCardRedemptionState.Refused, GiftCardRefusal.WrongEntry, true, "Read by its number, the card cannot be redeemed."),
            (row.State, row.Refusal, row.AtCheck, row.Detail)));
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
    }

    [Fact]
    public async Task A_card_in_an_asset_the_invoice_does_not_take_is_not_redeemed_where_it_is_read_first()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "BTC", 0.001m, number: Number);

        var answer = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number, confirmAsset: "BTC", confirmAmount: 0.001m));

        Assert.Equal(GiftCardOutcome.Refused, answer.Outcome);
        Assert.Equal(GiftCardPayments.AssetNotTakenText, answer.Text.Template);
        Assert.Equal("This gift card holds BTC, which this invoice does not take. Nothing was redeemed.", Said(answer));
        Assert.Empty(Desk(account).Requests);
        // The card is as it was, and the read was no wrong try.
        Assert.Empty(await RowsAsync(host));
        Assert.Empty(await host.AllDepositsAsync());
    }

    [Fact]
    public async Task A_number_the_exchange_does_not_know_is_refused_and_written_down_as_a_wrong_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 12.5m, number: Number);

        var answer = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, "6000999988887777"));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.WrongText), (answer.Outcome, answer.Text.Template));
        Assert.Empty(Desk(account).Requests);
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Refused, GiftCardRefusal.WrongEntry, true), (row.State, row.Refusal, row.AtCheck));
        Assert.Equal("Read by its number, the card cannot be redeemed.", row.Detail);
        Assert.Equal("6000999988887777", row.Number);
        Assert.Null(row.SentAt);
        Assert.Null(row.NextLookupAt);
        Assert.Null(row.ProtectedCode);
        Assert.Empty(await host.AllDepositsAsync());
    }

    [Fact]
    public async Task A_card_that_was_redeemed_already_reads_as_one_that_cannot_be_redeemed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 12.5m, number: Number).RedeemedElsewhere = true;

        var answer = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number, confirmAsset: "USDT", confirmAmount: 12.5m));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.WrongText), (answer.Outcome, answer.Text.Template));
        Assert.Empty(Desk(account).Requests);
        Assert.True((await RowAsync(host)).AtCheck);
    }

    [Fact]
    public async Task A_read_the_exchange_turns_down_is_written_down_with_what_the_exchange_said()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 12.5m, number: Number);
        Desk(account).CheckError = FakeGiftCardDesk.Refusal(ExchangeKind.Binance, FakeGiftCardDesk.NotAcceptedCode, "Not for this account.");

        var answer = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.NotAcceptedText), (answer.Outcome, answer.Text.Template));
        Assert.Empty(Desk(account).Requests);
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Refused, GiftCardRefusal.NotAccepted, true), (row.State, row.Refusal, row.AtCheck));
        Assert.Contains("Not for this account.", row.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_that_ends_without_an_answer_leaves_nothing_behind_and_can_be_tried_again()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, ReadFirst);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 12.5m, number: Number);
        Desk(account).CheckError = new HttpRequestException("The connection was reset.");

        var answer = await Cards(host).EnterAsync(Entry("inv-1", ReadFirst, Code, Number));

        Assert.Equal((GiftCardOutcome.Unavailable, GiftCardPayments.NotAskedText), (answer.Outcome, answer.Text.Template));
        Assert.Empty(Desk(account).Requests);
        Assert.Empty(await RowsAsync(host));
        Assert.Contains(host.Logs.Of<GiftCardPayments>(), l => l.Level == LogLevel.Warning && l.Message.Contains("could not be read by its number", StringComparison.Ordinal));

        Desk(account).CheckError = null;
        Assert.Equal(GiftCardOutcome.Credited, (await EnterReadFirstAsync(host, "inv-1", Code, Number)).Outcome);
    }

    // ---- A card the exchange turns down -----------------------------------------------------------

    [Fact]
    public async Task A_code_the_exchange_does_not_know_is_refused_and_written_down_as_a_wrong_code()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.WrongText), (answer.Outcome, answer.Text.Template));
        Assert.Null(answer.Asset);
        Assert.Null(answer.Amount);
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Refused, GiftCardRefusal.WrongEntry, false), (row.State, row.Refusal, row.AtCheck));
        Assert.Contains("No such code.", row.Detail, StringComparison.Ordinal);
        Assert.Equal(host.Now, row.SentAt);
        Assert.Null(row.ProtectedCode);
        Assert.Null(row.NextLookupAt);
        Assert.Null(row.DepositRowId);
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
        Assert.Empty(host.Payments.Logs);
    }

    [Fact]
    public async Task A_wrong_passphrase_is_a_wrong_code()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m, passphrase: "right");

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code, passphrase: "wrong"));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.WrongText), (answer.Outcome, answer.Text.Template));
        Assert.Equal(GiftCardRefusal.WrongEntry, (await RowAsync(host)).Refusal);
        // A code that was turned down can be entered again, with the right passphrase this time.
        host.Advance(Second);
        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code, passphrase: "right"))).Outcome);
        Assert.Equal([GiftCardRedemptionState.Refused, GiftCardRedemptionState.Redeemed], (await RowsAsync(host)).Select(r => r.State));
    }

    [Theory]
    [InlineData(FakeGiftCardDesk.UsedCode, GiftCardRefusal.AlreadyRedeemed, GiftCardOutcome.Refused, GiftCardPayments.UsedText)]
    [InlineData(FakeGiftCardDesk.NotAcceptedCode, GiftCardRefusal.NotAccepted, GiftCardOutcome.Refused, GiftCardPayments.NotAcceptedText)]
    [InlineData("something-new", GiftCardRefusal.Other, GiftCardOutcome.Refused, GiftCardPayments.TurnedDownText)]
    [InlineData(FakeGiftCardDesk.LockedCode, GiftCardRefusal.LockedOut, GiftCardOutcome.Unavailable, GiftCardPayments.PausedText)]
    [InlineData(FakeGiftCardDesk.AccountCode, GiftCardRefusal.AccountCannot, GiftCardOutcome.Unavailable, GiftCardPayments.PausedText)]
    [InlineData(FakeGiftCardDesk.KeyCode, GiftCardRefusal.KeyCannot, GiftCardOutcome.Unavailable, GiftCardPayments.PausedText)]
    public async Task What_the_exchange_gives_as_its_reason_decides_what_the_payer_is_told(string code, GiftCardRefusal refusal, GiftCardOutcome outcome,
        string text)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);
        Desk(account).RedeemError = FakeGiftCardDesk.Refusal(ExchangeKind.WhiteBit, code);

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((outcome, text), (answer.Outcome, answer.Text.Template));
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Refused, refusal), (row.State, row.Refusal));
        Assert.Null(row.ProtectedCode);
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
    }

    // ---- A card that is redeemed and not credited -------------------------------------------------

    [Theory]
    [InlineData("BTC")]
    [InlineData("NOSUCHCOIN")]
    public async Task Where_no_card_is_read_first_a_card_in_an_asset_the_invoice_does_not_take_ends_with_the_store(string asset)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, asset, 0.5m);

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((GiftCardOutcome.Kept, asset, 0.5m), (answer.Outcome, answer.Asset, answer.Amount));
        Assert.Equal(GiftCardPayments.KeptText, answer.Text.Template);
        Assert.Equal($"The gift card was redeemed: 0.5 {asset}. This invoice could not take the payment, so the store holds it. Contact the store.", Said(answer));
        var row = await RowAsync(host);
        Assert.Equal((GiftCardRedemptionState.Redeemed, asset, 0.5m), (row.State, row.Asset, row.Amount));
        // The money is among the deposits without an owner, and a person decides about it.
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal(row.DepositRowId, deposit.Id);
        Assert.Equal((asset, 0.5m, DepositState.Settled), (deposit.Asset, deposit.Amount, deposit.State));
        Assert.Null(deposit.InvoiceId);
        Assert.Null(deposit.StoreId);
        Assert.Null(deposit.PaymentMethodId);
        Assert.Null(deposit.PaymentId);
        Assert.Equal(AttributionKind.Unmatched, deposit.Attribution);
        Assert.Equal($"Redeemed from a WhiteBIT Code at the checkout of invoice inv-1, which does not take {asset}.", deposit.Reason);
        Assert.Empty(host.Payments.Added);
        Assert.Empty(host.Payments.Logs);
        Assert.Contains(host.Logs.Of<GiftCardPayments>(), l => l.Level == LogLevel.Warning && l.Message.Contains("waits among the deposits", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_invoice_that_stopped_taking_the_asset_while_the_code_was_away_leaves_the_money_with_the_store()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1", "USDT", "USDC");
        Desk(account).Add(Code, "USDC", 30m);
        // While the exchange redeems, the store's settings change and the invoice takes USDT only.
        Desk(account).BeforeRedeem = _ =>
        {
            host.Invoices.Change("inv-1", invoice => invoice with { PaymentMethodIds = [ExchangePayAssets.IdOf("USDT")] });
            return Task.CompletedTask;
        };

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal(GiftCardOutcome.Kept, answer.Outcome);
        Assert.Null(Assert.Single(await host.AllDepositsAsync()).InvoiceId);
        Assert.Empty(host.Payments.Added);
    }

    [Fact]
    public async Task When_BTCPay_Server_says_the_invoice_cannot_take_the_payment_the_store_keeps_the_money()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);
        host.Payments.UnavailableInvoices.Add("inv-1");

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((GiftCardOutcome.Kept, GiftCardPayments.KeptText), (answer.Outcome, answer.Text.Template));
        Assert.Equal(("USDT", 25m), (answer.Asset, answer.Amount));
        Assert.Equal(GiftCardRedemptionState.Redeemed, (await RowAsync(host)).State);
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Null(deposit.InvoiceId);
        Assert.Null(deposit.StoreId);
        Assert.Null(deposit.PaymentMethodId);
        Assert.Null(deposit.PaymentId);
        Assert.Equal(AttributionKind.Unmatched, deposit.Attribution);
        Assert.Equal("Redeemed from a WhiteBIT Code at the checkout of invoice inv-1, which could not take the payment.", deposit.Reason);
        Assert.Empty(host.Payments.Added);
        Assert.Empty(host.Payments.Logs);

        // A person can give it to another invoice, like every deposit that waits.
        host.OpenInvoice(Store, "inv-2");
        var assigned = await host.DepositDecisions.AssignDepositAsync(Store, deposit.Id, "inv-2");
        Assert.True(assigned.Ok, assigned.Error);
        Assert.Equal(("inv-2", 25m), (Assert.Single(host.Payments.Added).InvoiceId, host.Payments.Added[0].Amount));
    }

    [Fact]
    public async Task When_BTCPay_Server_has_a_payment_of_the_card_s_name_on_another_invoice_the_store_keeps_the_money()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);
        // The name the card's payment will take is fixed once the entry is written down, before the code is sent.
        Desk(account).BeforeRedeem = async _ =>
        {
            var name = DepositService.GiftCardIdPrefix + (await RowAsync(host)).Id;
            host.Payments.Seed(new DepositPayment
            {
                InvoiceId = "inv-elsewhere",
                PaymentMethodId = ExchangePayAssets.IdOf("USDT"),
                PaymentId = DepositPaymentMapping.PaymentId(account.AccountKey, name),
                Asset = "USDT",
                Amount = 25m,
                Status = RecordedPaymentStatus.Settled,
                ReceivedAt = host.Now,
                Details = new ExchangePayPaymentDetails { DepositId = name }
            });
        };

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        // This invoice will never have the payment, so the payer is not told that it was or will be credited.
        Assert.Equal((GiftCardOutcome.Kept, GiftCardPayments.KeptText), (answer.Outcome, answer.Text.Template));
        Assert.Equal(("USDT", 25m), (answer.Asset, answer.Amount));
        Assert.Equal(GiftCardRedemptionState.Redeemed, (await RowAsync(host)).State);
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Null(deposit.InvoiceId);
        Assert.Null(deposit.StoreId);
        Assert.Null(deposit.PaymentMethodId);
        Assert.Null(deposit.PaymentId);
        Assert.Equal(AttributionKind.Unmatched, deposit.Attribution);
        Assert.Equal("Redeemed from a WhiteBIT Code at the checkout of invoice inv-1, which could not take the payment.", deposit.Reason);
        Assert.Empty(host.Payments.Added);
        Assert.Equal("inv-elsewhere", host.Payments.Single().InvoiceId);
        Assert.Empty(host.Payments.Logs);
    }

    /// <summary>A host whose BTCPay Server answers about invoices until a test says it is down.</summary>
    private async Task<(TestHost Host, FaultyInvoiceLookup Lookup)> HostWithLookupAsync()
    {
        FaultyInvoiceLookup? lookup = null;
        var host = await TestHost.CreateAsync(database, configure: services =>
        {
            lookup ??= new FaultyInvoiceLookup((IInvoiceLookup)services.Last(d => d.ServiceType == typeof(IInvoiceLookup)).ImplementationInstance!);
            services.AddSingleton<IInvoiceLookup>(lookup);
        });
        return (host, lookup!);
    }

    [Fact]
    public async Task When_the_invoice_cannot_be_read_once_the_card_is_redeemed_the_payment_is_tried_and_BTCPay_Server_s_answer_decides()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var owned = host;
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);
        // BTCPay Server answers until the code is on its way, and not after.
        Desk(account).BeforeRedeem = _ =>
        {
            lookup.Down = true;
            return Task.CompletedTask;
        };

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        // Whether the invoice still takes the asset is not known. It did a moment ago, so the payment is written.
        Assert.Equal((GiftCardOutcome.Credited, GiftCardPayments.CreditedText), (answer.Outcome, answer.Text.Template));
        Assert.Equal(("inv-1", 25m), (Assert.Single(host.Payments.Added).InvoiceId, host.Payments.Added[0].Amount));
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal(("inv-1", AttributionKind.Matched), (deposit.InvoiceId, deposit.Attribution));
        Assert.Contains(host.Logs.Of<GiftCardPayments>(), l => l.Level == LogLevel.Warning &&
            l.Message.Contains("the invoice could not be read after the card was redeemed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_card_in_an_asset_the_plugin_has_no_payment_method_for_is_kept_without_asking_BTCPay_Server()
    {
        var (host, lookup) = await HostWithLookupAsync();
        await using var owned = host;
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "NOSUCHCOIN", 25m);
        var asked = 0;
        Desk(account).BeforeRedeem = _ =>
        {
            asked = lookup.Calls;
            lookup.Down = true;
            return Task.CompletedTask;
        };

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        // No invoice takes an asset that is no payment method here. Nothing has to be read to know that,
        // and no payment is tried under a method BTCPay Server never heard of.
        Assert.Equal((GiftCardOutcome.Kept, GiftCardPayments.KeptText), (answer.Outcome, answer.Text.Template));
        Assert.Equal(asked, lookup.Calls);
        Assert.Equal(0, host.Payments.AddCalls);
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Null(deposit.InvoiceId);
        Assert.Null(deposit.PaymentMethodId);
        Assert.Equal(AttributionKind.Unmatched, deposit.Attribution);
        Assert.Equal("Redeemed from a WhiteBIT Code at the checkout of invoice inv-1, which does not take NOSUCHCOIN.", deposit.Reason);
        Assert.DoesNotContain(host.Logs.Of<GiftCardPayments>(), l => l.Message.Contains("could not be read after", StringComparison.Ordinal));
    }

    [Fact]
    public async Task When_BTCPay_Server_cannot_be_written_the_card_s_payment_is_owed_and_made_up_for()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);
        host.Payments.Failure = new InvalidOperationException("The database is not available.");

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        // Redeemed is redeemed: the payer is told so, and that the payment follows.
        Assert.Equal((GiftCardOutcome.Credited, GiftCardPayments.CreditedSoonText), (answer.Outcome, answer.Text.Template));
        Assert.Equal("The gift card was redeemed: 25 USDT. The payment appears on this invoice shortly.", Said(answer));
        Assert.Equal(GiftCardRedemptionState.Redeemed, (await RowAsync(host)).State);
        var deposit = Assert.Single(await host.AllDepositsAsync());
        Assert.Equal(("inv-1", Store), (deposit.InvoiceId, deposit.StoreId));
        Assert.Null(deposit.PaymentId);
        Assert.Empty(host.Payments.Payments);

        // The watcher makes up for it like for every deposit whose payment could not be written.
        host.Payments.Failure = null;
        var owed = Assert.Single(await host.Deposits.ListOwedAsync(host.Now.AddHours(-1)));
        Assert.Equal(deposit.Id, owed.Id);
        var written = await host.Deposits.WriteOwedPaymentAsync(deposit.Id);
        Assert.Equal(PaymentWriteOutcome.Written, written.Outcome);
        var payment = Assert.Single(host.Payments.Added);
        Assert.Equal(("inv-1", 25m, "USDT"), (payment.InvoiceId, payment.Amount, payment.Asset));
        Assert.Equal(payment.PaymentId, (await host.AllDepositsAsync()).Single().PaymentId);
        Assert.Single(Desk(account).Requests);
    }

    [Theory]
    [InlineData("USDT", 0)]
    [InlineData("USDT", -1)]
    [InlineData(" ", 25)]
    public async Task A_redeemed_card_of_which_the_exchange_does_not_say_what_it_held_waits_for_a_person(string asset, int amount)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, asset, amount);

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((GiftCardOutcome.Unknown, GiftCardPayments.UnknownText), (answer.Outcome, answer.Text.Template));
        var row = await RowAsync(host);
        Assert.Equal(GiftCardRedemptionState.Undecided, row.State);
        Assert.Equal("The exchange redeemed the code and did not say what the card held.", row.Detail);
        Assert.Equal("redemption-1", row.Reference);
        Assert.Null(row.ProtectedCode);
        Assert.Null(row.NextLookupAt);
        Assert.Null(row.DepositRowId);
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
    }

    // ---- An answer that does not arrive -----------------------------------------------------------

    [Theory]
    [InlineData(Listed, true)]
    [InlineData(ReadFirst, false)]
    public async Task A_request_that_ends_without_an_answer_leaves_the_entry_open_and_is_looked_up(string exchange, bool keepsCode)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, exchange);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m, number: Number);
        Desk(account).AnswerLost = new HttpRequestException("The connection was reset.");

        var answer = await Cards(host).EnterAsync(Entry("inv-1", exchange, Code, Number, confirmAsset: "USDT", confirmAmount: 25m));

        Assert.Equal((GiftCardOutcome.Unknown, GiftCardPayments.UnknownText), (answer.Outcome, answer.Text.Template));
        var row = await RowAsync(host);
        Assert.Equal(GiftCardRedemptionState.Unknown, row.State);
        Assert.Null(row.Refusal);
        // What is kept of the fault is this plugin's own wording of it, which names no address.
        Assert.Equal("The exchange could not be reached.", row.Detail);
        Assert.Equal(host.Now + GiftCardPayments.FirstLookup, row.NextLookupAt);
        Assert.Equal(host.Now + GiftCardPayments.LookupFor, row.LookupUntil);
        // The code is kept, as a secret, only where a list can be asked about it.
        Assert.Equal(keepsCode, row.ProtectedCode is not null);
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
        Assert.Contains(host.Logs.Of<GiftCardPayments>(), l => l.Level == LogLevel.Warning && l.Message.Contains("It is looked up.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_error_of_the_exchange_that_does_not_say_whether_it_redeemed_is_no_refusal()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);
        Desk(account).RedeemError = new ExchangeApiException(ExchangeKind.WhiteBit, System.Net.HttpStatusCode.BadGateway, null, "Bad gateway.", outcomeUnknown: true);

        var answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal(GiftCardOutcome.Unknown, answer.Outcome);
        Assert.Equal(GiftCardRedemptionState.Unknown, (await RowAsync(host)).State);
    }

    [Fact]
    public async Task An_answer_that_cannot_be_written_down_leaves_the_entry_on_its_way_and_the_lookups_finish_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);

        GiftCardAnswer answer;
        await using (await database.RefuseUpdatesAsync("GiftCardRedemptions", "NEW.\"State\" = 'Redeemed'"))
            answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));

        Assert.Equal((GiftCardOutcome.Unknown, GiftCardPayments.UnknownText), (answer.Outcome, answer.Text.Template));
        var row = await RowAsync(host);
        Assert.Equal(GiftCardRedemptionState.Sending, row.State);
        Assert.Equal(host.Now + GiftCardPayments.SendingGrace, row.NextLookupAt);
        // The entry and its money are written together, or neither is.
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Added);
        Assert.Contains(host.Logs.Of<GiftCardPayments>(), l => l.Level == LogLevel.Error && l.Message.Contains("could not be written down", StringComparison.Ordinal));

        // Before the grace is over nothing looks at it; after it, the exchange's list says what became of the code.
        host.Advance(GiftCardPayments.SendingGrace - Second);
        Assert.Equal(0, await Cards(host).LookUpAsync());
        host.Advance(Second);
        host.Invoices.Change("inv-1", invoice => invoice);
        Assert.Equal(1, await Cards(host).LookUpAsync());
        Assert.Equal(GiftCardRedemptionState.Redeemed, (await RowAsync(host)).State);
        Assert.Equal(("inv-1", 25m), (Assert.Single(host.Payments.Added).InvoiceId, host.Payments.Added[0].Amount));
        Assert.Single(Desk(account).Requests);
    }

    // ---- A code is sent once ----------------------------------------------------------------------

    [Fact]
    public async Task A_code_that_was_redeemed_here_is_never_sent_again()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice(Store, "inv-2");
        Desk(account).Add(Code, "USDT", 25m);
        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Outcome);
        host.Advance(Second);

        var same = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));
        // Small letters, capital letters and blanks make no other code of it.
        var other = await Cards(host).EnterAsync(Entry("inv-2", Listed, " wbCODE-0001-abcd "));

        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.RedeemedForThisText), (same.Outcome, same.Text.Template));
        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.RedeemedHereText), (other.Outcome, other.Text.Template));
        Assert.Single(Desk(account).Requests);
        Assert.Single(await RowsAsync(host));
        Assert.Single(host.Payments.Added);
    }

    [Fact]
    public async Task A_code_whose_outcome_is_open_is_not_sent_again()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice(Store, "inv-2");
        Desk(account).Add(Code, "USDT", 25m);
        Desk(account).AnswerLost = new HttpRequestException("The connection was reset.");
        Assert.Equal(GiftCardOutcome.Unknown, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Outcome);
        Desk(account).AnswerLost = null;
        host.Advance(Second);

        var again = await Cards(host).EnterAsync(Entry("inv-2", Listed, Code));

        Assert.Equal((GiftCardOutcome.Unknown, GiftCardPayments.InHandText), (again.Outcome, again.Text.Template));
        Assert.Single(Desk(account).Requests);
        Assert.Single(await RowsAsync(host));
    }

    [Fact]
    public async Task The_same_code_at_another_account_is_another_card()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await AccountAsync(host, Store, Listed);
        var second = await AccountAsync(host, "store-cards-2", Listed);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice("store-cards-2", "inv-2");
        Desk(first).Add(Code, "USDT", 25m);
        Desk(second).Add(Code, "USDT", 7m);

        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-1", Listed, Code))).Outcome);
        Assert.Equal(GiftCardOutcome.Credited, (await Cards(host).EnterAsync(Entry("inv-2", Listed, Code))).Outcome);

        Assert.Equal([25m, 7m], host.Payments.Added.Select(p => p.Amount));
    }

    [Fact]
    public async Task The_database_holds_one_entry_of_a_code_per_account_that_was_redeemed_or_may_have_been()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);

        async Task AddAsync(GiftCardRedemptionState state, string code = Code, string? accountKey = null)
        {
            await using var db = database.CreateContext();
            db.GiftCardRedemptions.Add(new GiftCardRedemptionData
            {
                Id = Guid.NewGuid().ToString("N"), StoreId = Store, InvoiceId = "inv-1", AccountId = account.Id,
                AccountKey = accountKey ?? account.AccountKey, CodeHash = GiftCardPayments.HashOf(code), CodeHint = "", State = state,
                CreatedAt = host.Now, UpdatedAt = host.Now
            });
            await db.SaveChangesAsync();
        }

        // Entries the exchange turned down, and entries that were found not redeemed, can repeat.
        await AddAsync(GiftCardRedemptionState.Refused);
        await AddAsync(GiftCardRedemptionState.Refused);
        await AddAsync(GiftCardRedemptionState.NotRedeemed);
        await AddAsync(GiftCardRedemptionState.NotRedeemed);
        await AddAsync(GiftCardRedemptionState.Sending);
        foreach (var state in new[]
                 {
                     GiftCardRedemptionState.Sending, GiftCardRedemptionState.Unknown, GiftCardRedemptionState.Undecided, GiftCardRedemptionState.Redeemed
                 })
        {
            var refused = await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => AddAsync(state));
            Assert.Contains(ExchangePayDbContext.OpenGiftCardIndex, refused.InnerException!.Message, StringComparison.Ordinal);
        }
        // Another code, and the same code at another account, are other cards.
        await AddAsync(GiftCardRedemptionState.Sending, "another-code");
        await AddAsync(GiftCardRedemptionState.Sending, accountKey: "whitebit:someone-else");
    }

    [Fact]
    public async Task An_entry_another_server_wrote_a_moment_ago_is_found_by_the_database_and_nothing_is_sent()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        Desk(account).Add(Code, "USDT", 25m);
        // The other server's entry appears between this server's look for the code and its own write:
        // the look happens before the account's client is asked for, so the row is put there at that moment.
        var steps = host.Get<Microsoft.EntityFrameworkCore.IDbContextFactory<ExchangePayDbContext>>();
        await using (var db = await steps.CreateDbContextAsync())
        {
            await using var gate = await database.RefuseUpdatesAsync("GiftCardRedemptions", "false");
            db.GiftCardRedemptions.Add(new GiftCardRedemptionData
            {
                Id = "other-server", StoreId = Store, InvoiceId = "inv-9", AccountId = account.Id, AccountKey = account.AccountKey,
                CodeHash = GiftCardPayments.HashOf(Code), CodeHint = "ABCD", State = GiftCardRedemptionState.Refused,
                CreatedAt = host.Now.AddDays(-2), UpdatedAt = host.Now.AddDays(-2)
            });
            await db.SaveChangesAsync();
        }
        // A trigger turns the old, refused entry into an open one the moment this server inserts its own.
        await database.ExecuteAsync(
            $"CREATE FUNCTION \"{ExchangePayConstants.DatabaseSchema}\".race() RETURNS trigger AS $$ BEGIN " +
            $"UPDATE \"{ExchangePayConstants.DatabaseSchema}\".\"GiftCardRedemptions\" SET \"State\" = 'Sending' WHERE \"Id\" = 'other-server'; RETURN NEW; END $$ LANGUAGE plpgsql; " +
            $"CREATE TRIGGER race BEFORE INSERT ON \"{ExchangePayConstants.DatabaseSchema}\".\"GiftCardRedemptions\" FOR EACH ROW EXECUTE FUNCTION \"{ExchangePayConstants.DatabaseSchema}\".race()");
        GiftCardAnswer answer;
        try
        {
            answer = await Cards(host).EnterAsync(Entry("inv-1", Listed, Code));
        }
        finally
        {
            await database.ExecuteAsync(
                $"DROP TRIGGER IF EXISTS race ON \"{ExchangePayConstants.DatabaseSchema}\".\"GiftCardRedemptions\"; DROP FUNCTION IF EXISTS \"{ExchangePayConstants.DatabaseSchema}\".race()");
        }

        Assert.Equal((GiftCardOutcome.Unknown, GiftCardPayments.InHandText), (answer.Outcome, answer.Text.Template));
        Assert.Empty(Desk(account).Requests);
        Assert.Equal("other-server", (await RowAsync(host)).Id);
    }

    [Fact]
    public async Task Entries_for_one_account_take_turns_and_the_second_sees_what_the_first_did()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice(Store, "inv-2");
        Desk(account).Add(Code, "USDT", 25m);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Desk(account).BeforeRedeem = async _ =>
        {
            arrived.TrySetResult();
            await release.Task;
        };

        var first = Task.Run(() => Cards(host).EnterAsync(Entry("inv-1", Listed, Code)));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = Task.Run(() => Cards(host).EnterAsync(Entry("inv-2", Listed, Code)));
        // The second waits for its turn: it has asked nothing of the exchange while the first is away.
        await Task.Delay(200);
        Assert.False(second.IsCompleted);
        Assert.Single(Desk(account).Requests);
        release.SetResult();

        Assert.Equal(GiftCardOutcome.Credited, (await first).Outcome);
        var late = await second;
        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.RedeemedHereText), (late.Outcome, late.Text.Template));
        Assert.Single(Desk(account).Requests);
        Assert.Single(host.Payments.Added);
    }

    [Fact]
    public async Task An_invoice_that_was_paid_while_an_entry_waited_for_its_turn_takes_no_card()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await AccountAsync(host, Store, Listed);
        host.OpenInvoice(Store, "inv-1");
        host.OpenInvoice(Store, "inv-2");
        Desk(account).Add(Code, "USDT", 25m);
        Desk(account).Add("WBcode-0002-EFGH", "USDT", 25m);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Desk(account).BeforeRedeem = async _ =>
        {
            arrived.TrySetResult();
            await release.Task;
        };

        var first = Task.Run(() => Cards(host).EnterAsync(Entry("inv-1", Listed, Code)));
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = Task.Run(() => Cards(host).EnterAsync(Entry("inv-2", Listed, "WBcode-0002-EFGH")));
        await Task.Delay(200);
        // Meanwhile the second invoice is paid another way.
        host.SetStage("inv-2", InvoiceStage.Settled);
        release.SetResult();

        Assert.Equal(GiftCardOutcome.Credited, (await first).Outcome);
        var late = await second;
        Assert.Equal((GiftCardOutcome.Refused, GiftCardPayments.ClosedText), (late.Outcome, late.Text.Template));
        Assert.Single(Desk(account).Requests);
    }
}
