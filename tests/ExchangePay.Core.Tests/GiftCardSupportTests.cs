using System.Net;
using ExchangePay.Core.Exchanges;

namespace ExchangePay.Core.Tests;

/// <summary>What each exchange says about its gift cards, and that it says no more than its client can do.</summary>
public class GiftCardSupportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static (IExchangeClient Client, FakeHttp Http) Create(ExchangeKind exchange)
    {
        // Whatever is asked would be answered: a request that left would be seen.
        var http = new FakeHttp().On(_ => "{}");
        var client = ExchangeRegistry.CreateClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = exchange,
            Credentials = new ExchangeCredentials("key123", "c2VjcmV0NDU2", "pass789")
        }, new FixedTime(Now));
        return (client, http);
    }

    public static TheoryData<ExchangeKind> Exchanges() => [.. ExchangeRegistry.All.Select(d => d.Kind)];

    [Fact]
    public void Two_exchanges_redeem_through_their_API_and_the_others_name_no_gift_card()
    {
        // The documentation of the other nine has no call that redeems a code into the account of the key.
        Assert.Equal([ExchangeKind.Binance, ExchangeKind.WhiteBit], ExchangeRegistry.All.Where(d => d.GiftCards is not null).Select(d => d.Kind).Order());
        Assert.Equal(11, ExchangeRegistry.All.Count);
    }

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task A_client_does_what_its_exchange_s_description_says_and_refuses_the_rest_before_anything_leaves(ExchangeKind exchange)
    {
        var cards = ExchangeRegistry.Get(exchange).GiftCards;
        var (client, http) = Create(exchange);

        if (cards is null)
            await Assert.ThrowsAsync<NotSupportedException>(() => client.RedeemGiftCardAsync(new GiftCardRedemptionRequest { Code = "a-code-of-some-length" }));
        if (cards?.NumberLabel is null)
            await Assert.ThrowsAsync<NotSupportedException>(() => client.CheckGiftCardAsync("0033002328060227"));
        if (cards?.ListsRedemptions != true)
            await Assert.ThrowsAsync<NotSupportedException>(() => client.GetGiftCardRedemptionAsync("a-code-of-some-length", Now));
        Assert.Empty(http.Requests);

        // And what the description promises is there: the call leaves, whatever becomes of the canned answer.
        if (cards is not null)
            Assert.IsNotType<NotSupportedException>(await Record.ExceptionAsync(() => client.RedeemGiftCardAsync(new GiftCardRedemptionRequest { Code = "a-code-of-some-length" })));
        if (cards?.NumberLabel is not null)
            Assert.IsNotType<NotSupportedException>(await Record.ExceptionAsync(() => client.CheckGiftCardAsync("0033002328060227")));
        if (cards?.ListsRedemptions == true)
            Assert.IsNotType<NotSupportedException>(await Record.ExceptionAsync(() => client.GetGiftCardRedemptionAsync("a-code-of-some-length", Now)));
        Assert.Equal(cards is null ? 0 : 1 + (cards.NumberLabel is null ? 0 : 1) + (cards.ListsRedemptions ? 1 : 0), http.Requests.Count);
    }

    [Fact]
    public void A_merchant_is_told_what_the_exchange_s_terms_and_its_key_ask_before_taking_gift_cards()
    {
        Assert.All(ExchangeRegistry.All.Where(d => d.GiftCards is not null), d =>
        {
            var cards = d.GiftCards!;
            Assert.StartsWith(d.DisplayName, cards.ProductName);
            Assert.NotEmpty(cards.CodeLabel);
            Assert.NotEmpty(cards.MerchantNotes);
            Assert.NotEmpty(cards.KeyHints);
            // Whole sentences, each about this exchange or its product.
            Assert.All(cards.MerchantNotes.Concat(cards.KeyHints), note => Assert.EndsWith(".", note));
        });
        // Binance's terms tie taking a card as payment to its written consent: the first thing its merchant reads.
        Assert.Contains("written consent", ExchangeRegistry.Get(ExchangeKind.Binance).GiftCards!.MerchantNotes[0]);
    }

    [Fact]
    public void An_exchange_that_reads_a_card_by_number_or_stops_after_wrong_entries_says_so_in_figures()
    {
        var binance = ExchangeRegistry.Get(ExchangeKind.Binance).GiftCards!;
        Assert.Equal("Gift Card Number", binance.NumberLabel);
        Assert.Equal(new GiftCardLockOut(5, TimeSpan.FromHours(24)), binance.WrongCodes);
        Assert.Equal(new GiftCardLockOut(5, TimeSpan.FromHours(1)), binance.WrongNumbers);
        Assert.False(binance.TakesPassphrase);

        var whiteBit = ExchangeRegistry.Get(ExchangeKind.WhiteBit).GiftCards!;
        Assert.True(whiteBit.TakesPassphrase);
        Assert.True(whiteBit.ListsRedemptions);
        // WhiteBIT documents no stop after wrong codes.
        Assert.Null(whiteBit.WrongCodes);
        Assert.Null(whiteBit.WrongNumbers);
    }

    [Fact]
    public void A_redeemed_card_counts_as_credited_with_deposits_only_where_the_exchange_documents_that_wallet()
    {
        // WhiteBIT documents the Main balance, where its deposits arrive.
        Assert.True(ExchangeRegistry.Get(ExchangeKind.WhiteBit).GiftCards!.CreditedWithDeposits);
        Assert.Contains(ExchangeRegistry.Get(ExchangeKind.WhiteBit).GiftCards!.MerchantNotes, note => note.Contains("Main balance"));
        // Binance's documents name the Spot wallet in one place and "Spot or Funding" in another, and its
        // merchant is told so: nothing is assumed about where the money is.
        var binance = ExchangeRegistry.Get(ExchangeKind.Binance).GiftCards!;
        Assert.False(binance.CreditedWithDeposits);
        Assert.Contains(binance.MerchantNotes, note => note.Contains("does not settle whether"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, GiftCardRefusal.KeyCannot)]
    [InlineData(HttpStatusCode.Forbidden, GiftCardRefusal.KeyCannot)]
    [InlineData(HttpStatusCode.BadRequest, GiftCardRefusal.Other)]
    [InlineData(HttpStatusCode.TooManyRequests, GiftCardRefusal.Other)]
    [InlineData(null, GiftCardRefusal.Other)]
    public void Every_exchange_reads_a_key_that_was_turned_away_the_same_way(HttpStatusCode? status, GiftCardRefusal reason)
    {
        Assert.All(ExchangeRegistry.All, d =>
            Assert.Equal(reason, Create(d.Kind).Client.ReadGiftCardRefusal(new ExchangeApiException(d.Kind, status, null, "no"))));
    }
}
