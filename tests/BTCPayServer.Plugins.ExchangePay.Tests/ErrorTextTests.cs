using System.Net;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>What an error becomes before it is stored on an account, logged or shown to the merchant.</summary>
public sealed class ErrorTextTests
{
    private static readonly ExchangeCredentials Credentials = new("key-4f1c9a77", "s3cr3t-0a1b2c", "open-sesame-77");

    private static ExchangeApiException Echoing(bool outcomeUnknown = false) =>
        new(ExchangeKind.Okx, HttpStatusCode.TooManyRequests, "50011",
            $"Key {Credentials.ApiKey} signed with {Credentials.ApiSecret} and {Credentials.Passphrase} asked too often.", outcomeUnknown);

    [Fact]
    public void An_exchange_error_is_described_with_its_code_and_status_and_without_the_key()
    {
        var text = ErrorText.Describe(Echoing(), Credentials);

        Assert.Equal("OKX: Key *** signed with *** and *** asked too often. (code 50011) [HTTP 429]", text);
    }

    [Fact]
    public void Errors_that_may_carry_request_details_are_named_by_their_kind_only()
    {
        var withDetails = new InvalidOperationException($"POST https://example.invalid/?signature=abc&key={Credentials.ApiKey}");

        Assert.Equal("Unexpected error (InvalidOperationException).", ErrorText.Describe(withDetails));
        Assert.Equal("The exchange could not be reached.", ErrorText.Describe(new HttpRequestException($"Connection refused ({Credentials.ApiKey})")));
        Assert.Equal("The exchange did not answer in time.", ErrorText.Describe(new TaskCanceledException()));
        Assert.Equal("The exchange does not support this.", ErrorText.Describe(new NotSupportedException("anything")));
    }

    [Fact]
    public void A_long_text_is_cut_and_line_breaks_are_taken_out()
    {
        var text = ErrorText.Redact("first line\r\nsecond line\n" + new string('x', 400), null);

        Assert.StartsWith("first line second line ", text);
        Assert.Equal(ErrorText.MaxLength + 3, text.Length);
        Assert.EndsWith("...", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_cleaned_error_keeps_everything_but_the_key(bool outcomeUnknown)
    {
        var dirty = Echoing(outcomeUnknown);

        var clean = Assert.IsType<ExchangeApiException>(ErrorText.Clean(dirty, Credentials));

        Assert.NotSame(dirty, clean);
        Assert.Equal("Key *** signed with *** and *** asked too often.", clean.ExchangeMessage);
        Assert.Equal(dirty.Exchange, clean.Exchange);
        Assert.Equal(dirty.HttpStatus, clean.HttpStatus);
        Assert.Equal(dirty.Code, clean.Code);
        Assert.Equal(outcomeUnknown, clean.OutcomeUnknown);
        Assert.True(clean.IsRateLimited);
        foreach (var part in new[] { Credentials.ApiKey, Credentials.ApiSecret, Credentials.Passphrase! })
            Assert.DoesNotContain(part, clean.ToString());
    }

    [Fact]
    public void An_error_without_any_part_of_the_key_is_passed_on_as_it_is()
    {
        var api = new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.Unauthorized, "-2015", "Invalid API-key, IP, or permissions for action.");
        var other = new HttpRequestException("Connection reset by peer");

        Assert.Same(api, ErrorText.Clean(api, Credentials));
        Assert.Same(api, ErrorText.Clean(api, null));
        Assert.Same(other, ErrorText.Clean(other, Credentials));
    }
}
