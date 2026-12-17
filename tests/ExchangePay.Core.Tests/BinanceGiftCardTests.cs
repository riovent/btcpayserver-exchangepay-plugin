using System.Net;
using ExchangePay.Core.Exchanges.Binance;

namespace ExchangePay.Core.Tests;

/// <summary>
/// Gift cards at Binance: the read of a card by its number and the redemption by its code, against canned
/// answers in the shape of Binance's documentation. Nothing here reaches Binance.
/// </summary>
public class BinanceGiftCardTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string VerifyPath = "/sapi/v1/giftcard/verify";
    private const string RedeemPath = "/sapi/v1/giftcard/redeemCode";
    private const string Code = "6H9EKF5ECCWFBHGE";
    private const string Number = "0033002328060227";

    private const string Redeemed =
        """{"code":"000000","message":"success","data":{"referenceNo":"0033002328060227","identityNo":"10317392647411060736","token":"BNB","amount":"0.00000001"},"success":true}""";

    private static (BinanceClient, FakeHttp) Create(FakeHttp http) =>
        (new BinanceClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.Binance,
            Credentials = new ExchangeCredentials("key123", "secret456")
        }, new FixedTime(Now)), http);

    private static GiftCardRedemptionRequest Request(string? payer = "inv-7f3a") => new() { Code = Code, PayerReference = payer };

    [Fact]
    public async Task A_card_is_read_by_its_number_with_one_signed_read_that_redeems_nothing()
    {
        var (client, http) = Create(new FakeHttp().On(VerifyPath,
            """{"code":"000000","message":"success","data":{"valid":true,"token":"bnb","amount":"0.00000001"},"success":true}"""));

        var card = await client.CheckGiftCardAsync($" {Number} ");

        Assert.True(card.Valid);
        Assert.Equal("BNB", card.Asset);
        Assert.Equal(0.00000001m, card.Amount);
        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(VerifyPath, request.Uri.AbsolutePath);
        Assert.Equal(Number, request.Query("referenceNo"));
        Assert.Equal("key123", request.Headers["X-MBX-APIKEY"]);
        Assert.Equal(64, request.Query("signature").Length);
    }

    [Fact]
    public async Task A_card_that_Binance_does_not_call_valid_holds_nothing()
    {
        var (client, _) = Create(new FakeHttp().On(VerifyPath, """{"code":"000000","message":"success","data":{"valid":false},"success":true}"""));

        var card = await client.CheckGiftCardAsync(Number);

        Assert.False(card.Valid);
        Assert.Null(card.Asset);
        Assert.Null(card.Amount);
    }

    [Theory]
    [InlineData("""{"code":"000000","message":"success","success":true}""")]
    [InlineData("""{"code":"000000","message":"success","data":{},"success":true}""")]
    [InlineData("""{"code":"000000","message":"success","data":{"valid":true},"success":true}""")]
    [InlineData("""{"code":"000000","message":"success","data":{"valid":true,"token":"BNB","amount":"0"},"success":true}""")]
    [InlineData("""{"code":"000000","message":"success","data":{"valid":true,"token":"","amount":"1"},"success":true}""")]
    public async Task A_read_by_number_that_does_not_say_what_the_card_is_gives_no_card(string answer)
    {
        var (client, _) = Create(new FakeHttp().On(VerifyPath, answer));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.CheckGiftCardAsync(Number));

        Assert.Contains("gift card", ex.Message);
    }

    [Fact]
    public async Task Redeeming_sends_the_code_once_with_the_payer_s_reference_and_says_what_was_credited()
    {
        var (client, http) = Create(new FakeHttp().On(RedeemPath, Redeemed));

        var redeemed = await client.RedeemGiftCardAsync(new GiftCardRedemptionRequest { Code = $" {Code}\n", PayerReference = "inv-7f3a" });

        Assert.Equal("BNB", redeemed.Asset);
        Assert.Equal(0.00000001m, redeemed.Amount);
        Assert.Equal(Number, redeemed.Reference);
        Assert.Null(redeemed.RedeemedAt);
        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(RedeemPath, request.Uri.AbsolutePath);
        Assert.Equal(Code, request.Query("code"));
        Assert.Equal("inv-7f3a", request.Query("externalUid"));
        // The short window of the requests that move money: an answer that is lost is not taken minutes later.
        Assert.Equal("5000", request.Query("recvWindow"));
        Assert.Equal(Now.ToUnixTimeMilliseconds().ToString(), request.Query("timestamp"));
        Assert.Equal("key123", request.Headers["X-MBX-APIKEY"]);
        Assert.Equal("", request.Body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Without_a_reference_for_the_payer_none_is_sent(string? payer)
    {
        var (client, http) = Create(new FakeHttp().On(RedeemPath, Redeemed));

        await client.RedeemGiftCardAsync(Request(payer));

        Assert.DoesNotContain("externalUid", Assert.Single(http.Requests).Uri.Query);
    }

    [Theory]
    [InlineData("""{"code":-18004,"msg":"Too many invalid redeem attempts."}""", HttpStatusCode.BadRequest, "-18004", GiftCardRefusal.LockedOut)]
    [InlineData("""{"code":"-18004","message":"Too many invalid redeem attempts.","success":false}""", HttpStatusCode.OK, "-18004", GiftCardRefusal.LockedOut)]
    [InlineData("""{"code":-18005,"msg":"Too many invalid verify attempts."}""", HttpStatusCode.BadRequest, "-18005", GiftCardRefusal.LockedOut)]
    [InlineData("""{"code":-18006,"msg":"The amount is too small."}""", HttpStatusCode.BadRequest, "-18006", GiftCardRefusal.NotAccepted)]
    [InlineData("""{"code":"-18007","message":"This token is not currently supported.","success":false}""", HttpStatusCode.OK, "-18007", GiftCardRefusal.NotAccepted)]
    [InlineData("""{"code":-2015,"msg":"Invalid API-key, IP, or permissions for action."}""", HttpStatusCode.Unauthorized, "-2015", GiftCardRefusal.KeyCannot)]
    [InlineData("""{"code":"-2015","message":"Invalid API-key, IP, or permissions for action.","success":false}""", HttpStatusCode.OK, "-2015", GiftCardRefusal.KeyCannot)]
    [InlineData("""{"code":-1002,"msg":"You are not authorized to execute this request."}""", HttpStatusCode.Unauthorized, "-1002", GiftCardRefusal.KeyCannot)]
    [InlineData("""{"code":-1022,"msg":"Signature for this request is not valid."}""", HttpStatusCode.Forbidden, "-1022", GiftCardRefusal.KeyCannot)]
    // The code decides, whatever status it travels with.
    [InlineData("""{"code":-2014,"msg":"API-key format invalid."}""", HttpStatusCode.BadRequest, "-2014", GiftCardRefusal.KeyCannot)]
    // An answer of status 200 with another code than the one of success is a no, also where it does not carry the word.
    [InlineData("""{"code":"-18006","message":"The amount is too small."}""", HttpStatusCode.OK, "-18006", GiftCardRefusal.NotAccepted)]
    // Binance documents no code for a wrong, a redeemed or an expired card: whatever it sends is read as "it did not say".
    [InlineData("""{"code":"-18001","message":"The gift card code is invalid.","success":false}""", HttpStatusCode.OK, "-18001", GiftCardRefusal.Other)]
    [InlineData("""{"code":-1102,"msg":"Mandatory parameter 'code' was not sent."}""", HttpStatusCode.BadRequest, "-1102", GiftCardRefusal.Other)]
    [InlineData("""{"message":"no","success":false}""", HttpStatusCode.OK, null, GiftCardRefusal.Other)]
    public async Task A_no_from_Binance_is_a_refusal_that_keeps_its_code_and_is_read_for_its_reason(string answer, HttpStatusCode status, string? code, GiftCardRefusal reason)
    {
        var (client, http) = Create(new FakeHttp().On(RedeemPath, answer, status));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.RedeemGiftCardAsync(Request()));

        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
        Assert.Equal(code, ex.Code);
        Assert.Equal(status, ex.AnsweredWith);
        Assert.Equal(reason, client.ReadGiftCardRefusal(ex));
        // One request and no second try.
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("""{"code":"-2015","message":"no","success":false}""", HttpStatusCode.Unauthorized, true, false)]
    [InlineData("""{"code":"-1003","message":"Too many requests.","success":false}""", HttpStatusCode.TooManyRequests, false, true)]
    [InlineData("""{"code":"-18006","message":"The amount is too small.","success":false}""", HttpStatusCode.BadRequest, false, false)]
    public async Task A_no_inside_a_successful_answer_is_given_the_status_its_code_stands_for(string answer, HttpStatusCode read, bool key, bool rate)
    {
        var (client, _) = Create(new FakeHttp().On(VerifyPath, answer));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.CheckGiftCardAsync(Number));

        Assert.Equal(read, ex.HttpStatus);
        Assert.Equal(HttpStatusCode.OK, ex.AnsweredWith);
        Assert.Equal(key, ex.IsAuthenticationError);
        Assert.Equal(rate, ex.IsRateLimited);
    }

    [Theory]
    [InlineData("""{"code":"000000","message":"success","success":true}""")]
    [InlineData("""{"code":"000000","message":"success","data":{},"success":true}""")]
    [InlineData("""{"code":"000000","message":"success","data":{"referenceNo":"0033002328060227","token":"BNB"},"success":true}""")]
    [InlineData("""{"code":"000000","message":"success","data":{"referenceNo":"0033002328060227","token":"BNB","amount":"0"},"success":true}""")]
    [InlineData("""{"code":"000000","message":"success","data":{"referenceNo":"0033002328060227","amount":"1"},"success":true}""")]
    [InlineData("""{"data":{"token":"BNB","amount":"soon"}}""")]
    [InlineData("{}")]
    public async Task A_success_that_does_not_say_what_was_credited_leaves_open_whether_the_card_is_spent(string answer)
    {
        var (client, _) = Create(new FakeHttp().On(RedeemPath, answer));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.RedeemGiftCardAsync(Request()));

        Assert.True(ex.OutcomeUnknown);
        Assert.False(ExchangeApiException.IsRefusal(ex));
    }

    [Theory]
    [InlineData("""{"code":-1006,"msg":"An unexpected response was received from the message bus. Execution status unknown."}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"code":"-1007","message":"Timeout waiting for response from backend server. Send status unknown; execution status unknown.","success":false}""", HttpStatusCode.OK)]
    [InlineData("""{"code":"-1000","message":"An unknown error occurred while processing the request.","success":false}""", HttpStatusCode.OK)]
    [InlineData("""{"code":-1001,"msg":"Internal error; unable to process your request. Please try again."}""", HttpStatusCode.BadRequest)]
    [InlineData("<html>Bad gateway</html>", HttpStatusCode.BadGateway)]
    [InlineData("""{"code":-18004,"msg":"Too many invalid redeem attempts."}""", HttpStatusCode.ServiceUnavailable)]
    public async Task An_answer_that_does_not_say_what_became_of_the_request_is_no_refusal(string answer, HttpStatusCode status)
    {
        var (client, _) = Create(new FakeHttp().On(RedeemPath, answer, status));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.RedeemGiftCardAsync(Request()));

        Assert.True(ex.OutcomeUnknown);
    }

    [Theory]
    [InlineData("""{"code":-18008,"msg":"The code 6H9EKF5ECCWFBHGE was redeemed before."}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"code":"-18008","message":"code=6h9ekf5eccwfbhge is not valid","success":false}""", HttpStatusCode.OK)]
    public async Task No_error_repeats_the_code_however_Binance_words_it(string answer, HttpStatusCode status)
    {
        var (client, _) = Create(new FakeHttp().On(RedeemPath, answer, status));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.RedeemGiftCardAsync(Request()));

        Assert.DoesNotContain(Code, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Code, ex.ExchangeMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Code, ex.ToString(), StringComparison.OrdinalIgnoreCase);
        // What is left still says what Binance said.
        Assert.Contains("***", ex.ExchangeMessage);
        Assert.Equal("-18008", ex.Code);
        Assert.False(ex.OutcomeUnknown);
    }

    [Fact]
    public void A_request_prints_without_its_code_and_its_passphrase()
    {
        var request = new GiftCardRedemptionRequest { Code = Code, Passphrase = "open sesame", PayerReference = "inv-7f3a" };

        var printed = request.ToString();

        Assert.DoesNotContain(Code, printed);
        Assert.DoesNotContain("open sesame", printed);
        Assert.Contains("inv-7f3a", printed);
        Assert.DoesNotContain(Code, $"{request}");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_empty_code_or_number_is_not_sent(string empty)
    {
        var (client, http) = Create(new FakeHttp().On(_ => "{}"));

        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.RedeemGiftCardAsync(new GiftCardRedemptionRequest { Code = empty }));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.CheckGiftCardAsync(empty));

        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Binance_lists_no_redeemed_cards_so_a_code_cannot_be_looked_up()
    {
        var (client, http) = Create(new FakeHttp().On(_ => "{}"));

        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetGiftCardRedemptionAsync(Code, Now));

        Assert.Empty(http.Requests);
        Assert.False(BinanceExchange.Descriptor.GiftCards!.ListsRedemptions);
    }
}
