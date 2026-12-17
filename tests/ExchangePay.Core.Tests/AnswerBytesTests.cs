using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Binance;

namespace ExchangePay.Core.Tests;

/// <summary>
/// How the bytes of an answer become the JSON an adapter reads: whatever way the text is written in, the
/// adapter gets the same words, and an answer that is no JSON is told with its own words.
/// </summary>
public class AnswerBytesTests
{
    private sealed class Probe(HttpClient http) : ExchangeClientBase(BinanceExchange.Descriptor, http,
        new ExchangeConnectionOptions { Exchange = ExchangeKind.Binance, Credentials = new ExchangeCredentials("key", "secret") }, null)
    {
        public Task<JsonElement> Get() => SendAsync(new HttpRequestMessage(HttpMethod.Get, MakeUri("/probe")), CancellationToken.None);

        public override Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task<IReadOnlyList<AssetNetwork>> GetAssetNetworksAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task<DepositAddress> GetDepositAddressAsync(string asset, string chain, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task<IReadOnlyList<DepositRecord>> GetDepositsAsync(DepositQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        protected override (string? Code, string Message) ReadError(JsonElement root) =>
            (root.TryGetProperty("code", out var code) ? code.ToString() : null,
                root.TryGetProperty("msg", out var message) ? message.GetString() ?? "" : "");
    }

    private sealed class Answering(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer());
    }

    /// <summary>The words every way of writing below carries: two alphabets, a sign of three bytes and one of four.</summary>
    private const string Words = "币安 Ünïcödé € 𝄞";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static byte[] Marked(Encoding encoding, string text) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];

    private static HttpResponseMessage Answer(byte[] body, string? type, HttpStatusCode status = HttpStatusCode.OK)
    {
        var content = new ByteArrayContent(body);
        if (type is not null)
            content.Headers.TryAddWithoutValidation("Content-Type", type);
        return new HttpResponseMessage(status) { Content = content };
    }

    private static async Task<JsonElement> Read(byte[] body, string? type)
    {
        using var http = new HttpClient(new Answering(() => Answer(body, type)));
        return await new Probe(http).Get();
    }

    private static async Task<ExchangeApiException> Fail(byte[] body, string? type, HttpStatusCode status = HttpStatusCode.OK)
    {
        using var http = new HttpClient(new Answering(() => Answer(body, type, status)));
        return await Assert.ThrowsAsync<ExchangeApiException>(() => new Probe(http).Get());
    }

    private static string Json(string name) => "{\"name\":" + JsonSerializer.Serialize(name, Relaxed) + ",\"rows\":[1,2.50,\"3\"]}";

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static void IsTheAnswer(JsonElement root)
    {
        Assert.Equal(Words, root.GetProperty("name").GetString());
        var rows = root.GetProperty("rows");
        Assert.Equal(3, rows.GetArrayLength());
        Assert.Equal(1, rows[0].GetInt32());
        // A number keeps the digits it was written with.
        Assert.Equal("2.50", rows[1].GetRawText());
        Assert.Equal("3", rows[2].GetString());
    }

    public static TheoryData<string?> WaysToSayUtf8() =>
    [
        null,
        "application/json",
        "application/json; charset=utf-8",
        "application/json;charset=UTF-8",
        "application/json; charset=\"utf-8\"",
        "application/json; charset=utf8",
        "text/plain",
        "text/plain; charset=utf-8",
        "application/octet-stream"
    ];

    [Theory]
    [MemberData(nameof(WaysToSayUtf8))]
    public async Task An_answer_in_UTF_8_is_read_with_every_word_as_it_was_sent(string? type) =>
        IsTheAnswer(await Read(Utf8.GetBytes(Json(Words)), type));

    [Theory]
    [MemberData(nameof(WaysToSayUtf8))]
    public async Task A_mark_of_the_byte_order_in_front_of_UTF_8_is_not_part_of_the_answer(string? type) =>
        IsTheAnswer(await Read(Marked(new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), Json(Words)), type));

    [Theory]
    [MemberData(nameof(WaysToSayUtf8))]
    public async Task Space_around_the_answer_is_not_part_of_it(string? type) =>
        IsTheAnswer(await Read(Utf8.GetBytes(" \r\n\t" + Json(Words) + "\n \t"), type));

    [Fact]
    public async Task An_answer_that_names_another_way_of_writing_is_read_in_that_way()
    {
        IsTheAnswer(await Read(Encoding.Unicode.GetBytes(Json(Words)), "application/json; charset=utf-16"));
        IsTheAnswer(await Read(Encoding.BigEndianUnicode.GetBytes(Json(Words)), "application/json; charset=utf-16BE"));
        IsTheAnswer(await Read(Encoding.UTF32.GetBytes(Json(Words)), "application/json; charset=utf-32"));

        // One byte for a letter: the same bytes read as UTF-8 would not be text at all.
        var latin = await Read(Encoding.Latin1.GetBytes(Json("Café fermé")), "application/json; charset=iso-8859-1");
        Assert.Equal("Café fermé", latin.GetProperty("name").GetString());
    }

    [Fact]
    public async Task An_answer_that_names_no_way_of_writing_and_starts_with_a_mark_is_read_by_the_mark()
    {
        IsTheAnswer(await Read(Marked(Encoding.Unicode, Json(Words)), "application/json"));
        IsTheAnswer(await Read(Marked(Encoding.BigEndianUnicode, Json(Words)), "application/json"));
        IsTheAnswer(await Read(Marked(Encoding.UTF32, Json(Words)), null));
    }

    [Fact]
    public async Task Bytes_that_are_two_letters_in_the_way_the_answer_names_are_not_read_as_one_sign_of_UTF_8()
    {
        // C3 A9 is "é" in UTF-8 and "Ã©" in the way this answer names: the answer says which it is.
        var root = await Read(Utf8.GetBytes(Json("é")), "application/json; charset=iso-8859-1");

        Assert.Equal("Ã©", root.GetProperty("name").GetString());
    }

    [Theory]
    [MemberData(nameof(WaysToSayUtf8))]
    public async Task A_byte_that_is_no_text_stands_as_the_sign_for_it_and_the_rest_is_read(string? type)
    {
        byte[] body = [.. "{\"name\":\"a"u8, 0xFF, .. "b\",\"memo\":\""u8, 0xE2, 0x82, .. "\"}"u8];

        var root = await Read(body, type);

        // Reading a word that was sent broken never fails: an adapter reads every answer without a guard for it.
        Assert.Equal("a�b", root.GetProperty("name").GetString());
        Assert.Equal("�", root.GetProperty("memo").GetString());
    }

    [Theory]
    [InlineData("application/json; charset=x-not-a-way-of-writing")]
    [InlineData("application/json; charset=windows-1252")]
    [InlineData("application/json; charset=")]
    public async Task An_answer_that_names_a_way_of_writing_this_server_does_not_know_is_read_as_UTF_8(string type)
    {
        IsTheAnswer(await Read(Utf8.GetBytes(Json(Words)), type));

        // What is no answer is still told as what the exchange said, with its status.
        var ex = await Fail(Utf8.GetBytes("<html><body>Café fermé</body></html>"), type.Replace("json", "html"), HttpStatusCode.BadGateway);
        Assert.Equal(HttpStatusCode.BadGateway, ex.HttpStatus);
        Assert.Equal("Café fermé", ex.ExchangeMessage);
        Assert.True(ex.OutcomeUnknown);
    }

    public static TheoryData<string> NoJson() =>
    [
        "{\"name\":\"x\"} and more",
        "{\"name\":\"x\"}{\"name\":\"y\"}",
        "{\"name\":\"x\"",
        "{\"name\":\"x\",}",
        "{'name':'x'}",
        "// a note\n{\"name\":\"x\"}",
        "ok",
        new string('[', 65) + new string(']', 65)
    ];

    [Theory]
    [MemberData(nameof(NoJson))]
    public async Task What_is_no_JSON_is_told_with_its_own_words_and_leaves_the_outcome_open(string body)
    {
        foreach (var type in new[] { null, "application/json", "application/json; charset=utf-8", "application/json; charset=utf-16" })
        {
            var bytes = type is not null && type.EndsWith("16") ? Encoding.Unicode.GetBytes(body) : Utf8.GetBytes(body);

            var ex = await Fail(bytes, type);

            Assert.Equal(ExchangeWords.Readable(body), ex.ExchangeMessage);
            Assert.Null(ex.Code);
            Assert.Equal(HttpStatusCode.OK, ex.HttpStatus);
            // The exchange answered with success and nothing that can be read: what it did is not known.
            Assert.True(ex.OutcomeUnknown);
        }
    }

    public static TheoryData<byte[]> Nothing() =>
    [
        Array.Empty<byte>(),
        " \r\n\t"u8.ToArray(),
        new byte[] { 0xEF, 0xBB, 0xBF },
        new byte[] { 0xEF, 0xBB, 0xBF, (byte)' ', (byte)'\n' }
    ];

    [Theory]
    [MemberData(nameof(Nothing))]
    public async Task An_answer_of_nothing_leaves_the_outcome_open(byte[] body)
    {
        foreach (var type in new[] { null, "application/json", "application/json; charset=utf-8" })
        {
            var ex = await Fail(body, type);

            Assert.Equal("OK", ex.ExchangeMessage);
            Assert.True(ex.OutcomeUnknown);
            Assert.Equal(HttpStatusCode.OK, ex.HttpStatus);
        }
    }

    [Fact]
    public async Task A_page_of_a_gateway_is_told_in_the_way_of_writing_it_names()
    {
        const string page = "<html><head><title>502</title></head><body><h1>Café fermé</h1></body></html>";

        var named = await Fail(Encoding.Latin1.GetBytes(page), "text/html; charset=iso-8859-1", HttpStatusCode.BadGateway);
        var plain = await Fail(Utf8.GetBytes(page), "text/html", HttpStatusCode.BadGateway);

        Assert.Equal("502 Café fermé", named.ExchangeMessage);
        Assert.Equal("502 Café fermé", plain.ExchangeMessage);
        Assert.Equal(HttpStatusCode.BadGateway, named.HttpStatus);
        Assert.True(named.OutcomeUnknown);
    }

    [Theory]
    [MemberData(nameof(WaysToSayUtf8))]
    public async Task A_refusal_is_read_from_the_bytes_with_its_code_and_its_words(string? type)
    {
        var ex = await Fail(Utf8.GetBytes("{\"code\":-4026,\"msg\":\"余额不足 — insufficient balance\"}"), type, HttpStatusCode.BadRequest);

        Assert.Equal("-4026", ex.Code);
        Assert.Equal("余额不足 — insufficient balance", ex.ExchangeMessage);
        Assert.Equal(HttpStatusCode.BadRequest, ex.HttpStatus);
        Assert.False(ex.OutcomeUnknown);
        Assert.True(ExchangeApiException.IsRefusal(ex));
    }

    [Fact]
    public async Task What_was_read_stays_as_it_was_after_the_answer_is_let_go()
    {
        var body = Utf8.GetBytes(Json(Words));
        JsonElement root;
        using (var http = new HttpClient(new Answering(() => Answer(body, "application/json"))))
            root = await new Probe(http).Get();

        // Neither the bytes the answer came in nor memory that is handed back and used again is what was read.
        Array.Fill(body, (byte)'#');
        for (var i = 0; i < 8; i++)
            Array.Fill(System.Buffers.ArrayPool<byte>.Shared.Rent(body.Length), (byte)'#');
        GC.Collect();

        IsTheAnswer(root);
    }

    /// <summary>The bytes one thread asks for while it reads one answer of this size, after a first read.</summary>
    private static async Task<long> AskedForAsync(byte[] body, string? type)
    {
        using var http = new HttpClient(new Answering(() => Answer(body, type)));
        var probe = new Probe(http);
        await probe.Get();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var root = await probe.Get();
        var asked = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        return asked;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("application/json")]
    [InlineData("application/json; charset=utf-8")]
    public async Task An_answer_in_UTF_8_is_never_held_as_text(string? type)
    {
        // Two megabytes, nearly all of it one word: the size of a long list of an exchange.
        const int size = 2 * 1024 * 1024;
        var body = Utf8.GetBytes("{\"rows\":\"" + new string('x', size) + "\"}");

        var asked = await AskedForAsync(body, type);

        // The bytes as they came and what is kept of them: twice the answer. The copy that is read from is
        // memory that is used again. As text an answer takes twice its bytes on top of that, in one block
        // that is taken back only when everything is looked through.
        Assert.InRange(asked, body.Length, body.Length * 5L / 2);
    }
}
