using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Encodings.Web;
using System.Text.Json;
using ExchangePay.Core.Push;

namespace ExchangePay.Core.Tests;

/// <summary>What a push client keeps of an exception, and what it takes out of the text it keeps.</summary>
public class PushErrorTests
{
    private static readonly ExchangeCredentials Credentials = new("key+123/ab&c=", "secret+456/de==", "pa\"ss+789/&x");

    private static string Describe(Exception exception, params string[] connectionSecrets) =>
        PushError.Describe(exception, Credentials, connectionSecrets);

    private static string Clean(string text, params string[] connectionSecrets) =>
        PushError.Clean(text, Credentials, connectionSecrets);

    // ---- Which words are kept ---------------------------------------------------------------------------

    [Fact]
    public void The_exchange_s_own_answer_is_kept()
    {
        var text = Describe(new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.Unauthorized, "60009", "Login failed."));

        Assert.Equal("OKX: Login failed. (code 60009) [HTTP 401]", text);
    }

    [Fact]
    public void What_this_library_says_itself_is_kept()
    {
        var text = Describe(new PushStreamException("The exchange closed the connection."));

        Assert.Equal("The exchange closed the connection.", text);
    }

    [Fact]
    public void Of_what_the_framework_throws_only_the_kind_is_told()
    {
        // A framework text names the address or the request it failed on. None of it is passed on.
        const string said = "wss://host/endpoint?token=abc";
        (Exception Thrown, string Kept)[] cases =
        [
            (new TimeoutException(said), "The exchange did not answer in time."),
            (new OperationCanceledException(said), "The exchange did not answer in time."),
            (new TaskCanceledException(said), "The exchange did not answer in time."),
            (new HttpRequestException(said), "The exchange could not be reached."),
            (new SocketException((int)SocketError.ConnectionRefused), "The exchange could not be reached."),
            (new WebSocketException(WebSocketError.Faulted, said, new HttpRequestException(said)), "The exchange could not be reached."),
            (new WebSocketException(WebSocketError.Faulted, said, new SocketException((int)SocketError.HostNotFound)), "The exchange could not be reached."),
            (new WebSocketException(WebSocketError.ConnectionClosedPrematurely, said), "The connection to the exchange failed (ConnectionClosedPrematurely)."),
            (new WebSocketException(WebSocketError.NotAWebSocket, said), "The connection to the exchange failed (NotAWebSocket)."),
            (new WebSocketException(said), "The connection to the exchange failed."),
            (new IOException(said), "The connection to the exchange was lost."),
            (new IOException(said, new SocketException((int)SocketError.ConnectionReset)), "The connection to the exchange was lost."),
            (new EndOfStreamException(said), "The connection to the exchange was lost."),
            (new JsonException(said), "The exchange sent a message that could not be read."),
            (new FormatException(said), "The exchange sent a message that could not be read."),
            (new UriFormatException(said), "The exchange sent a message that could not be read."),
            (new InvalidOperationException(said), "Unexpected error (InvalidOperationException)."),
            (new ArgumentException(said, "uri"), "Unexpected error (ArgumentException)."),
            (new AggregateException(said, new IOException(said)), "Unexpected error (AggregateException)."),
            (new Exception(said), "Unexpected error (Exception).")
        ];

        foreach (var (thrown, kept) in cases)
            Assert.Equal(kept, Describe(thrown));
    }

    // ---- What is taken out of the words that are kept -----------------------------------------------------

    [Fact]
    public void The_key_the_secret_and_the_passphrase_are_taken_out()
    {
        var text = Describe(new ExchangeApiException(ExchangeKind.Bitget, null, Credentials.ApiKey,
            $"login of {Credentials.ApiKey} with {Credentials.ApiSecret} and {Credentials.Passphrase} failed"));

        Assert.Equal("Bitget: login of *** with *** and *** failed (code ***)", text);
    }

    [Fact]
    public void A_secret_of_the_connection_is_taken_out()
    {
        var text = Describe(new PushStreamException("signature 5f2b8d1c9e and token to+ken/abc== were refused"), "5f2b8d1c9e", "to+ken/abc==");

        Assert.Equal("signature *** and token *** were refused", text);
    }

    [Fact]
    public void A_secret_is_taken_out_the_way_an_address_writes_it()
    {
        var text = Clean($"no route to wss://host/endpoint?token={Uri.EscapeDataString("to+ken/abc==")}&connectId=1", "to+ken/abc==");

        Assert.Equal("no route to wss://host/endpoint?token=***&connectId=1", text);
    }

    [Fact]
    public void A_secret_is_taken_out_the_way_json_writes_it()
    {
        // The request back, once as a strict writer makes it and once as a relaxed one does.
        var strict = JsonSerializer.Serialize(new { apiKey = Credentials.ApiKey, passphrase = Credentials.Passphrase, sign = "si+gn/xyz==" });
        var relaxed = JsonSerializer.Serialize(new { apiKey = Credentials.ApiKey, passphrase = Credentials.Passphrase, sign = "si+gn/xyz==" },
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.Contains("\\u0022", strict);
        Assert.Contains("\\\"", relaxed);

        Assert.Equal("""Illegal request: {"apiKey":"***","passphrase":"***","sign":"***"}""", Clean($"Illegal request: {strict}", "si+gn/xyz=="));
        Assert.Equal("""Illegal request: {"apiKey":"***","passphrase":"***","sign":"***"}""", Clean($"Illegal request: {relaxed}", "si+gn/xyz=="));
    }

    [Fact]
    public void A_secret_is_taken_out_in_any_letter_case()
    {
        var text = Clean("signature 5F2B8D1C9E, address part TO%2bKEN%2fABC%3d%3d, json part SI\\U002BGN", "5f2b8d1c9e", "to+ken/abc==", "si+gn");

        Assert.Equal("signature ***, address part ***, json part ***", text);
    }

    [Fact]
    public void A_secret_inside_a_longer_one_does_not_leave_the_rest_of_the_longer_one_standing()
    {
        var credentials = new ExchangeCredentials("abcd", "xx-abcd-yy-long-secret", "abcd-yy");

        var text = PushError.Clean("secret xx-abcd-yy-long-secret, passphrase abcd-yy, key abcd", credentials, []);

        Assert.Equal("secret ***, passphrase ***, key ***", text);
    }

    [Fact]
    public void A_value_too_short_to_be_a_key_is_left_alone()
    {
        var credentials = new ExchangeCredentials("abc", "the-secret", "");

        var text = PushError.Clean("abc is no key, the-secret is one", credentials, ["", "xy"]);

        Assert.Equal("abc is no key, *** is one", text);
    }

    [Fact]
    public void A_secret_that_json_cannot_write_is_taken_out_as_it_is()
    {
        // Half of a character that takes two: no JSON writer accepts it.
        var broken = "to\ud800ken";
        Assert.Throws<ArgumentException>(() => JsonEncodedText.Encode(broken));

        var text = Clean($"token {broken} was refused", broken);

        Assert.Equal("token *** was refused", text);
    }

    // ---- The shape of what is kept ------------------------------------------------------------------------

    [Fact]
    public void The_text_is_put_on_one_line()
    {
        var text = Clean("first\r\nsecond\nthird\rfourth\u2028fifth\tsixth\0seventh\u001b[31m");

        Assert.Equal("first second third fourth fifth sixth seventh [31m", text);
    }

    [Fact]
    public void A_long_text_is_cut_only_after_the_secrets_were_taken_out()
    {
        // The secret lies across the place of the cut. Cut first, half of it would stay.
        var text = Clean(new string('x', PushError.MaxLength - 5) + Credentials.ApiSecret + new string('y', 500));

        Assert.Equal(new string('x', PushError.MaxLength - 5) + "***yy...", text);
        Assert.Equal(PushError.MaxLength + 3, text.Length);
    }

    [Fact]
    public void A_cut_never_leaves_half_a_character()
    {
        // U+1F600 takes two chars and lies across the place of the cut.
        var text = Clean(new string('x', PushError.MaxLength - 1) + "😀" + new string('y', 10));

        Assert.Equal(new string('x', PushError.MaxLength - 1) + "...", text);
    }

    [Fact]
    public void A_text_that_fits_is_not_cut()
    {
        var fits = new string('x', PushError.MaxLength);

        Assert.Equal(fits, Clean(fits));
    }

    [Fact]
    public void Cleaning_a_clean_text_again_changes_nothing()
    {
        var once = Clean($"login of {Credentials.ApiKey}\r\nfailed " + new string('x', 500));

        Assert.Equal(once, Clean(once));
        // The same length the plugin cuts to, so its own cleaning leaves the text as it is.
        Assert.Equal(303, once.Length);
    }
}
