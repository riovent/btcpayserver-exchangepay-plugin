using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges.WhiteBit;

namespace ExchangePay.Core.Tests;

/// <summary>
/// WhiteBIT Codes: applying one and finding it again in the account's list of codes, against canned answers
/// in the shape of WhiteBIT's documentation. Nothing here reaches WhiteBIT.
/// </summary>
public class WhiteBitGiftCardTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const string Secret = "secret456";
    private const string ApplyPath = "/api/v4/main-account/codes/apply";
    private const string ListPath = "/api/v4/main-account/codes/history";
    private const string Code = "WBe11f4fce-2a53-4edc-b195-66b693bd77e3ETH";
    private const string Passphrase = "open-sesame-25";

    private const string Applied =
        """{"message":"Code was successfully applied","ticker":"eth","amount":"0.002","external_id":"be08a482-5faf-11ed-9b6a-0242ac120002"}""";

    private static (WhiteBitClient, FakeHttp) Create(FakeHttp http) =>
        (new WhiteBitClient(http.Client(), new ExchangeConnectionOptions
        {
            Exchange = ExchangeKind.WhiteBit,
            Credentials = new ExchangeCredentials("key123", Secret)
        }, new FixedTime(Now)), http);

    private static JsonElement SignedBody(RecordedRequest request, string path)
    {
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(path, request.Uri.PathAndQuery);
        Assert.Equal("key123", request.Headers["X-TXC-APIKEY"]);
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(request.Body));
        Assert.Equal(payload, request.Headers["X-TXC-PAYLOAD"]);
        Assert.Equal(Convert.ToHexStringLower(HMACSHA512.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(payload))), request.Headers["X-TXC-SIGNATURE"]);
        using var doc = JsonDocument.Parse(request.Body);
        var body = doc.RootElement.Clone();
        Assert.Equal(path, body.GetProperty("request").GetString());
        return body;
    }

    private static string Record(string code, string amount, DateTimeOffset at, string ticker = "ETH", string id = "cf7c3ff8-5eb0-11ed-9b6a-0242ac120002") =>
        $$"""{"amount":"{{amount}}","code":"{{code}}","date":{{at.ToUnixTimeSeconds()}},"status":"Activated","ticker":"{{ticker}}","external_id":"{{id}}"}""";

    private static string Page(IEnumerable<string> records, int? total = null, int offset = 0) =>
        $$"""{"total":{{total?.ToString() ?? "null"}},"data":[{{string.Join(",", records)}}],"limit":100,"offset":{{offset}}}""";

    /// <summary>Other people's codes, newest first, a minute apart, starting at <paramref name="newest"/>.</summary>
    private static IEnumerable<string> Others(int count, DateTimeOffset newest, int from = 0) =>
        Enumerable.Range(from, count).Select(i => Record($"WB{i:D8}-0000-4000-8000-000000000000USDT", "+1", newest.AddMinutes(-i), "USDT"));

    private static int Offset(HttpRequestMessage request)
    {
        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.GetValues("X-TXC-PAYLOAD").Single())));
        return doc.RootElement.GetProperty("offset").GetInt32();
    }

    [Fact]
    public async Task Applying_sends_the_code_and_its_passphrase_once_signed_and_says_what_was_credited()
    {
        var (client, http) = Create(new FakeHttp().On(ApplyPath, Applied, HttpStatusCode.Created));

        var redeemed = await client.RedeemGiftCardAsync(new GiftCardRedemptionRequest { Code = $" {Code} ", Passphrase = Passphrase, PayerReference = "inv-7f3a" });

        Assert.Equal("ETH", redeemed.Asset);
        Assert.Equal(0.002m, redeemed.Amount);
        Assert.Equal("be08a482-5faf-11ed-9b6a-0242ac120002", redeemed.Reference);
        var body = SignedBody(Assert.Single(http.Requests), ApplyPath);
        Assert.Equal(Code, body.GetProperty("code").GetString());
        Assert.Equal(Passphrase, body.GetProperty("passphrase").GetString());
        // WhiteBIT has no field for who hands a code in, so nothing about the payer leaves.
        Assert.DoesNotContain("inv-7f3a", http.Requests[0].Body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task A_code_without_a_passphrase_is_sent_without_that_field(string? passphrase)
    {
        var (client, http) = Create(new FakeHttp().On(ApplyPath, Applied, HttpStatusCode.Created));

        await client.RedeemGiftCardAsync(new GiftCardRedemptionRequest { Code = Code, Passphrase = passphrase });

        Assert.False(SignedBody(Assert.Single(http.Requests), ApplyPath).TryGetProperty("passphrase", out _));
    }

    [Theory]
    [InlineData("""{"code":0,"message":"Validation failed","errors":{"code":["Incorrect code or passphrase"]}}""", HttpStatusCode.BadRequest, GiftCardRefusal.WrongEntry)]
    [InlineData("""{"code":0,"message":"Validation failed","errors":{"code":["Code not applied"]}}""", HttpStatusCode.BadRequest, GiftCardRefusal.WrongEntry)]
    [InlineData("""{"code":0,"message":"Validation failed","errors":{"code":["The code field is required."]}}""", HttpStatusCode.BadRequest, GiftCardRefusal.WrongEntry)]
    [InlineData("""{"code":0,"message":"Validation failed","errors":{"nonce":["x"],"passphrase":["The passphrase may not be greater than 25 characters."]}}""", HttpStatusCode.BadRequest, GiftCardRefusal.WrongEntry)]
    [InlineData("""{"code":0,"message":"Validation failed","errors":{"code":["Code already applied"]}}""", HttpStatusCode.BadRequest, GiftCardRefusal.AlreadyRedeemed)]
    [InlineData("""{"code":0,"message":"Validation failed","errors":{"code":["This code was created by you"]}}""", HttpStatusCode.BadRequest, GiftCardRefusal.AccountCannot)]
    [InlineData("""{"code":0,"message":"Inner validation failed","errors":{"error":["KYC required"]}}""", HttpStatusCode.UnprocessableEntity, GiftCardRefusal.AccountCannot)]
    // The words of a 422 are localized: the field says what it is about.
    [InlineData("""{"code":0,"message":"Внутрішня помилка","errors":{"error":["Потрібна верифікація"]}}""", HttpStatusCode.UnprocessableEntity, GiftCardRefusal.AccountCannot)]
    [InlineData("""{"code":0,"message":"Inner validation failed","errors":{"code":["Codes are disabled for this currency"]}}""", HttpStatusCode.UnprocessableEntity, GiftCardRefusal.NotAccepted)]
    [InlineData("""{"code":0,"message":"Внутрішня помилка","errors":{"code":["Коди вимкнено для цієї валюти"]}}""", HttpStatusCode.UnprocessableEntity, GiftCardRefusal.NotAccepted)]
    [InlineData("""{"code":0,"message":"This action is unauthorized. Enable your key in API settings"}""", HttpStatusCode.Forbidden, GiftCardRefusal.KeyCannot)]
    [InlineData("""{"code":0,"message":"Unauthorized"}""", HttpStatusCode.Unauthorized, GiftCardRefusal.KeyCannot)]
    [InlineData("""{"code":0,"message":"Too many requests."}""", HttpStatusCode.TooManyRequests, GiftCardRefusal.Other)]
    [InlineData("""{"code":0,"message":"Validation failed","errors":{"request":["The request field is required."]}}""", HttpStatusCode.BadRequest, GiftCardRefusal.Other)]
    public async Task A_no_from_WhiteBIT_is_a_refusal_and_is_read_for_its_reason(string answer, HttpStatusCode status, GiftCardRefusal reason)
    {
        var (client, http) = Create(new FakeHttp().On(ApplyPath, answer, status));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.RedeemGiftCardAsync(new GiftCardRedemptionRequest { Code = Code }));

        Assert.False(ex.OutcomeUnknown);
        Assert.Equal(status, ex.HttpStatus);
        Assert.Equal(reason, client.ReadGiftCardRefusal(ex));
        // One request and no second try.
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("""{"message":"Code was successfully applied"}""")]
    [InlineData("""{"message":"Code was successfully applied","ticker":"ETH"}""")]
    [InlineData("""{"message":"Code was successfully applied","ticker":"ETH","amount":"0"}""")]
    [InlineData("""{"message":"Code was successfully applied","amount":"0.002"}""")]
    [InlineData("""{"message":"Code was successfully applied","ticker":"ETH","amount":"pending"}""")]
    [InlineData("[]")]
    public async Task A_success_that_does_not_say_what_was_credited_leaves_open_whether_the_code_is_spent(string answer)
    {
        var (client, _) = Create(new FakeHttp().On(ApplyPath, answer, HttpStatusCode.Created));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.RedeemGiftCardAsync(new GiftCardRedemptionRequest { Code = Code }));

        Assert.True(ex.OutcomeUnknown);
    }

    [Theory]
    [InlineData("<html>Bad gateway</html>", HttpStatusCode.BadGateway)]
    [InlineData("""{"code":0,"message":"Service unavailable"}""", HttpStatusCode.ServiceUnavailable)]
    [InlineData("", HttpStatusCode.Created)]
    public async Task An_answer_that_does_not_say_what_became_of_the_code_is_no_refusal(string answer, HttpStatusCode status)
    {
        var (client, _) = Create(new FakeHttp().On(ApplyPath, answer, status));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.RedeemGiftCardAsync(new GiftCardRedemptionRequest { Code = Code }));

        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task No_error_repeats_the_code_or_its_passphrase_however_WhiteBIT_words_it()
    {
        var answer = $$$"""{"code":0,"message":"Validation failed","errors":{"code":["The code {{{Code.ToLowerInvariant()}}} is wrong"],"passphrase":["{{{Passphrase}}} does not fit"]}}""";
        var (client, _) = Create(new FakeHttp().On(ApplyPath, answer, HttpStatusCode.BadRequest));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() =>
            client.RedeemGiftCardAsync(new GiftCardRedemptionRequest { Code = Code, Passphrase = Passphrase }));

        foreach (var text in (string[])[ex.Message, ex.ExchangeMessage, ex.ToString()])
        {
            Assert.DoesNotContain(Code, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Passphrase, text, StringComparison.OrdinalIgnoreCase);
        }
        // What is left still says which fields WhiteBIT spoke about, which is what the reason is read from.
        Assert.Equal(GiftCardRefusal.WrongEntry, client.ReadGiftCardRefusal(ex));
    }

    [Fact]
    public async Task A_code_this_account_applied_is_found_in_its_list_with_what_it_credited_and_when()
    {
        var at = Now.AddMinutes(-3);
        var (client, http) = Create(new FakeHttp().On(ListPath, Page([.. Others(2, Now), Record(Code, "+0.002", at), .. Others(2, at, 2)], total: 5), HttpStatusCode.Created));

        var found = await client.GetGiftCardRedemptionAsync($" {Code} ", Now.AddMinutes(-5));

        Assert.NotNull(found);
        Assert.Equal("ETH", found.Asset);
        Assert.Equal(0.002m, found.Amount);
        Assert.Equal("cf7c3ff8-5eb0-11ed-9b6a-0242ac120002", found.Reference);
        Assert.Equal(at, found.RedeemedAt);
        var body = SignedBody(Assert.Single(http.Requests), ListPath);
        Assert.Equal(100, body.GetProperty("limit").GetInt32());
        Assert.Equal(0, body.GetProperty("offset").GetInt32());
        // The list has no filter, and the code is not sent to it.
        Assert.DoesNotContain(Code, http.Requests[0].Body);
    }

    [Fact]
    public async Task A_code_is_found_whatever_letter_case_the_list_writes_it_in()
    {
        var (client, _) = Create(new FakeHttp().On(ListPath, Page([Record(Code.ToUpperInvariant(), "+0.002", Now)], total: 1), HttpStatusCode.Created));

        Assert.NotNull(await client.GetGiftCardRedemptionAsync(Code.ToLowerInvariant(), Now.AddMinutes(-5)));
    }

    [Fact]
    public async Task The_list_is_read_page_after_page_until_the_code_shows()
    {
        var http = new FakeHttp().On(request => Offset(request) switch
        {
            0 => Page(Others(100, Now), total: 250),
            100 => Page(Others(100, Now, 100), total: 250, offset: 100),
            200 => Page([.. Others(20, Now, 200), Record(Code, "+0.002", Now.AddHours(-4))], total: 250, offset: 200),
            _ => null
        });
        var (client, _) = Create(http);

        var found = await client.GetGiftCardRedemptionAsync(Code, Now.AddHours(-5));

        Assert.NotNull(found);
        Assert.Equal([0, 100, 200], http.Requests.Select(r => SignedBody(r, ListPath).GetProperty("offset").GetInt32()));
    }

    [Theory]
    // Fewer records than a page takes: the list ended.
    [InlineData(40, null, 1)]
    // A full page, and the list says that it holds no more.
    [InlineData(100, 100, 1)]
    public async Task A_list_read_to_its_end_without_the_code_proves_that_the_account_did_not_apply_it(int records, int? total, int requests)
    {
        var http = new FakeHttp().On(request => Offset(request) == 0 ? Page(Others(records, Now), total) : null);
        var (client, _) = Create(http);

        Assert.Null(await client.GetGiftCardRedemptionAsync(Code, Now.AddMinutes(-5)));

        Assert.Equal(requests, http.Requests.Count);
    }

    [Fact]
    public async Task The_list_is_read_no_further_back_than_a_whole_page_older_than_the_moment_the_caller_names()
    {
        // The second page starts two hours before the moment named: more than the hour the two clocks may differ by.
        var since = Now.AddHours(-1);
        var http = new FakeHttp().On(request => Offset(request) switch
        {
            0 => Page(Others(100, Now), total: 5000),
            100 => Page(Others(100, since.AddHours(-2), 100), total: 5000, offset: 100),
            _ => null
        });
        var (client, _) = Create(http);

        Assert.Null(await client.GetGiftCardRedemptionAsync(Code, since));

        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task One_old_record_among_newer_ones_does_not_end_the_reading()
    {
        var since = Now.AddHours(-1);
        var old = Record("WBold00000-0000-4000-8000-000000000000USDT", "-5", since.AddDays(-30), "USDT");
        var http = new FakeHttp().On(request => Offset(request) switch
        {
            0 => Page([old, .. Others(99, Now)], total: 150),
            100 => Page([.. Others(49, Now, 99), Record(Code, "+0.002", Now.AddMinutes(-90))], total: 150, offset: 100),
            _ => null
        });
        var (client, _) = Create(http);

        Assert.NotNull(await client.GetGiftCardRedemptionAsync(Code, since));
    }

    [Fact]
    public async Task A_record_within_the_hour_before_the_moment_named_still_counts_as_new()
    {
        // WhiteBIT's clock may be behind this server's: a page whose records are all older than the moment
        // named, and none by an hour, is read past.
        var since = Now;
        var withinTheHour = Enumerable.Range(0, 100).Select(i =>
            Record($"WB{i:D8}-0000-4000-8000-000000000000USDT", "+1", since.AddMinutes(-1).AddSeconds(-30 * i), "USDT"));
        var http = new FakeHttp().On(request => Offset(request) switch
        {
            0 => Page(withinTheHour, total: 101),
            100 => Page([Record(Code, "+0.002", since.AddMinutes(-59))], total: 101, offset: 100),
            _ => null
        });
        var (client, _) = Create(http);

        Assert.NotNull(await client.GetGiftCardRedemptionAsync(Code, since));
    }

    [Fact]
    public async Task A_code_this_account_made_itself_is_no_redemption()
    {
        var (client, _) = Create(new FakeHttp().On(ListPath, Page([Record(Code, "-0.002", Now)], total: 1), HttpStatusCode.Created));

        Assert.Null(await client.GetGiftCardRedemptionAsync(Code, Now.AddMinutes(-5)));
    }

    [Theory]
    [InlineData("""{"total":0,"limit":100,"offset":0}""")]
    [InlineData("""{"total":1,"data":{"0":{}},"limit":100,"offset":0}""")]
    [InlineData("""{"total":1,"data":["x"],"limit":100,"offset":0}""")]
    [InlineData("""{"total":1,"data":[{"amount":"a lot","code":"WBe11f4fce-2a53-4edc-b195-66b693bd77e3ETH","date":1765540800,"ticker":"ETH"}],"limit":100,"offset":0}""")]
    [InlineData("""{"total":1,"data":[{"code":"WBe11f4fce-2a53-4edc-b195-66b693bd77e3ETH","date":1765540800,"ticker":"ETH"}],"limit":100,"offset":0}""")]
    [InlineData("""{"total":1,"data":[{"amount":"+0.002","code":"WBe11f4fce-2a53-4edc-b195-66b693bd77e3ETH","date":1765540800}],"limit":100,"offset":0}""")]
    public async Task A_list_that_cannot_be_read_does_not_pass_for_a_list_without_the_code(string answer)
    {
        var (client, _) = Create(new FakeHttp().On(ListPath, answer, HttpStatusCode.Created));

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetGiftCardRedemptionAsync(Code, Now.AddMinutes(-5)));

        Assert.True(ex.OutcomeUnknown);
        Assert.DoesNotContain(Code, ex.Message);
    }

    [Fact]
    public async Task A_list_longer_than_WhiteBIT_lets_anyone_read_cannot_tell()
    {
        // Every page is full and none is old: the code may stand past the ten thousandth record.
        var http = new FakeHttp().On(request => Page(Others(100, Now, Offset(request)), total: 50_000, offset: Offset(request)));
        var (client, _) = Create(http);

        var ex = await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetGiftCardRedemptionAsync(Code, Now.AddDays(-30)));

        Assert.True(ex.OutcomeUnknown);
        Assert.Equal(100, http.Requests.Count);
        Assert.Equal(9_900, http.Requests.Max(r => SignedBody(r, ListPath).GetProperty("offset").GetInt32()));
    }

    [Fact]
    public async Task WhiteBIT_has_no_read_of_a_code_before_it_is_applied()
    {
        var (client, http) = Create(new FakeHttp().On(_ => "{}"));

        await Assert.ThrowsAsync<NotSupportedException>(() => client.CheckGiftCardAsync(Code));

        Assert.Empty(http.Requests);
        Assert.Null(WhiteBitExchange.Descriptor.GiftCards!.NumberLabel);
    }
}
