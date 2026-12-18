using System.Net;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What an exchange said about a request it did not carry out is what the merchant reads: the exchange by
/// its name, its own words, its code and the status of its answer. The plugin is only the one who passes
/// them on, on every page that tells of the error and for every exchange.
/// </summary>
public sealed class ExchangeWordsOnPagesTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    /// <summary>Words with every sign a page has to write out and must not take for markup.</summary>
    private const string Words = "Deposits & withdrawals of <b>USDT</b> are \"suspended\" for O'Neil's account";
    private const string Code = "58-207";

    public static TheoryData<ExchangeKind> Exchanges => [.. Enum.GetValues<ExchangeKind>()];

    private static UIExchangePayAccountsController Controller(TestHost host, string store) =>
        Pages.Arm(new UIExchangePayAccountsController(host.Accounts, host.Settings, host.Assets, host.Names, host.WalletsMenu, new PlainLocalizer()), store);

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task Every_page_that_tells_of_an_error_tells_it_in_the_exchange_s_words(ExchangeKind exchange)
    {
        var store = $"store-words-{exchange}".ToLowerInvariant();
        var descriptor = ExchangeRegistry.Get(exchange);
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(store, exchange: descriptor.Id, label: "Front desk");
        account.Exchange.NetworksError = new ExchangeApiException(exchange, HttpStatusCode.ServiceUnavailable, Code, Words);
        var said = $"{descriptor.DisplayName}: {Words} (code {Code}) [HTTP 503]";

        // The answer to pressing "Read again", from the list of the account's assets and from the list of accounts.
        var fromAssets = Controller(host, store);
        Pages.Redirect(await fromAssets.RefreshAccountAssets(account.Id), "AccountAssets");
        Assert.Contains(said, Pages.StatusText(fromAssets));
        var fromAccounts = Controller(host, store);
        Pages.Redirect(await fromAccounts.RefreshAccount(account.Id), "Accounts");
        Assert.Contains(said, Pages.StatusText(fromAccounts));

        // What is kept with the account is the same text.
        var stored = (await host.Accounts.GetAsync(store, account.Id))!;
        Assert.EndsWith(said, stored.LastError);

        // The list of the account's assets and networks.
        var assets = Controller(host, store);
        var assetsPage = await ViewRenderer.Default.RenderAsync(assets, nameof(UIExchangePayAccountsController.AccountAssets),
            await assets.AccountAssets(account.Id));
        Assert.Contains(said, assetsPage.TextOf("#LastError"));
        AssertWrittenOut(assetsPage);

        // The list of accounts.
        var list = Controller(host, store);
        var listPage = await ViewRenderer.Default.RenderAsync(list, nameof(UIExchangePayAccountsController.Accounts), await list.Accounts());
        Assert.Contains(said, listPage.Text);
        AssertWrittenOut(listPage);

        // The account's own page.
        var edit = Controller(host, store);
        var editPage = await ViewRenderer.Default.RenderAsync(edit, nameof(UIExchangePayAccountsController.EditAccount),
            await edit.EditAccount(account.Id));
        Assert.Contains(said, editPage.Text);
        AssertWrittenOut(editPage);
    }

    /// <summary>The exchange's words are text on the page: its signs are written out and none of them is markup.</summary>
    private static void AssertWrittenOut(RenderedView page)
    {
        Assert.DoesNotContain("<b>USDT</b>", page.Html);
        Assert.Contains("&lt;b&gt;USDT&lt;/b&gt;", page.Html);
    }

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task A_refused_key_is_told_in_the_exchange_s_words_too(ExchangeKind exchange)
    {
        var store = $"store-words-key-{exchange}".ToLowerInvariant();
        var descriptor = ExchangeRegistry.Get(exchange);
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(store, exchange: descriptor.Id, label: "Front desk");
        // The exchange answered 200 and named the refusal in its code; the status the adapter read from the
        // code is how the plugin knows that the key was refused, and it is not shown as the exchange's.
        account.Exchange.NetworksError = new ExchangeApiException(exchange, HttpStatusCode.Unauthorized, "KEY-1", "This key was deleted.",
            outcomeUnknown: false, answeredWith: HttpStatusCode.OK);
        var said = $"{descriptor.DisplayName}: This key was deleted. (code KEY-1)";

        var refresh = Controller(host, store);
        Pages.Redirect(await refresh.RefreshAccountAssets(account.Id), "AccountAssets");
        Assert.Contains(said, Pages.StatusText(refresh));
        Assert.DoesNotContain("[HTTP", Pages.StatusText(refresh));

        var assets = Controller(host, store);
        var result = await assets.AccountAssets(account.Id);
        Assert.True(Pages.Model<AccountAssetsViewModel>(result).KeyRejected);
        var page = await ViewRenderer.Default.RenderAsync(assets, nameof(UIExchangePayAccountsController.AccountAssets), result);
        Assert.Contains(said, page.TextOf("#KeyRefusedNote"));
        Assert.DoesNotContain("[HTTP", page.TextOf("#KeyRefusedNote"));
    }

    // ---- The text itself -------------------------------------------------------------------------------

    [Fact]
    public void Long_words_are_cut_and_the_code_and_the_status_stay()
    {
        var words = string.Concat(Enumerable.Range(0, 100).Select(i => $"field{i}: is required; "));
        var error = new ExchangeApiException(ExchangeKind.WhiteBit, HttpStatusCode.UnprocessableEntity, "30", words);

        var text = ErrorText.Describe(error);

        Assert.Equal($"WhiteBIT: {words[..ErrorText.MaxLength]}... (code 30) [HTTP 422]", text);
    }

    [Fact]
    public void Words_of_several_lines_are_told_on_one()
    {
        var error = new ExchangeApiException(ExchangeKind.Bitstamp, HttpStatusCode.BadRequest, "API0020", "Enter a number.\r\nMinimum is 20.\nTry again.");

        Assert.Equal("Bitstamp: Enter a number. Minimum is 20. Try again. (code API0020) [HTTP 400]", ErrorText.Describe(error));
    }

    [Fact]
    public void No_part_of_the_key_is_told_wherever_the_exchange_put_it()
    {
        var credentials = new ExchangeCredentials("key-4f1c9a77", "s3cr3t-0a1b2c", "open-sesame-77");
        // An exchange that echoes the key in its words and in its code.
        var error = new ExchangeApiException(ExchangeKind.Gate, HttpStatusCode.Forbidden, "KEY_key-4f1c9a77", "Key key-4f1c9a77 with open-sesame-77 is not allowed.");

        var text = ErrorText.Describe(error, credentials);

        Assert.Equal("Gate: Key *** with *** is not allowed. (code KEY_***) [HTTP 403]", text);
    }

    [Fact]
    public void A_text_no_page_should_carry_is_cut_whatever_the_exchange_sent_as_its_code()
    {
        var error = new ExchangeApiException(ExchangeKind.Kraken, HttpStatusCode.BadRequest, new string('c', 5000), "No.");

        var text = ErrorText.Describe(error);

        Assert.Equal(2 * ErrorText.MaxLength + 3, text.Length);
        Assert.StartsWith("Kraken: No. (code ccc", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_cleaned_error_keeps_the_status_the_exchange_answered_with(bool outcomeUnknown)
    {
        var credentials = new ExchangeCredentials("key-4f1c9a77", "s3cr3t-0a1b2c", null);
        var dirty = new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.Unauthorized, "50111", "Invalid OK-ACCESS-KEY key-4f1c9a77", outcomeUnknown,
            answeredWith: HttpStatusCode.OK);

        var clean = Assert.IsType<ExchangeApiException>(ErrorText.Clean(dirty, credentials));

        Assert.Equal("Invalid OK-ACCESS-KEY ***", clean.ExchangeMessage);
        Assert.Equal(HttpStatusCode.Unauthorized, clean.HttpStatus);
        Assert.Equal(HttpStatusCode.OK, clean.AnsweredWith);
        Assert.Equal(outcomeUnknown, clean.OutcomeUnknown);
        Assert.True(clean.IsAuthenticationError);
        // The exchange answered 200: no status is shown as its answer's.
        Assert.Equal("OKX: Invalid OK-ACCESS-KEY *** (code 50111)", clean.Message);
        Assert.Equal(clean.Message, ErrorText.Describe(dirty, credentials));
    }

    [Fact]
    public void An_error_the_exchange_gave_no_words_for_says_so_and_names_its_code()
    {
        var error = new ExchangeApiException(ExchangeKind.CryptoCom, HttpStatusCode.BadRequest, "10001", ExchangeWords.NoMessage);

        Assert.Equal("Crypto.com Exchange: The exchange sent no message with this error. (code 10001) [HTTP 400]", ErrorText.Describe(error));
    }

    [Fact]
    public void What_is_not_an_exchange_s_answer_is_never_told_as_one()
    {
        // No exchange said any of this, so no exchange is named and nothing reads as a quotation.
        foreach (var text in new[]
                 {
                     ErrorText.Describe(new HttpRequestException("Connection refused")),
                     ErrorText.Describe(new TaskCanceledException()),
                     ErrorText.Describe(new NotSupportedException("x")),
                     ErrorText.Describe(new InvalidOperationException("x"))
                 })
        {
            Assert.DoesNotContain("(code", text);
            Assert.DoesNotContain("[HTTP", text);
            Assert.DoesNotContain(ExchangeRegistry.All, descriptor => text.Contains(descriptor.DisplayName + ":", StringComparison.Ordinal));
        }
    }
}
