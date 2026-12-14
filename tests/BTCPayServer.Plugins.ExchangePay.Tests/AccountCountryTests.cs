using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

public sealed class AccountCountryTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-country";

    [Theory]
    [InlineData("de", "DE")]
    [InlineData(" Us ", "US")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void A_country_is_two_letters_in_upper_case_or_nothing(string? typed, string? expected)
    {
        Assert.True(AccountService.TryNormalizeCountry(typed, out var country));
        Assert.Equal(expected, country);
    }

    [Theory]
    [InlineData("D")]
    [InlineData("DEU")]
    [InlineData("D1")]
    [InlineData("Ünited")]
    [InlineData("É1")]
    public void Anything_else_is_not_a_country(string typed)
    {
        Assert.False(AccountService.TryNormalizeCountry(typed, out var country));
        Assert.Null(country);
    }

    [Fact]
    public async Task The_country_is_stored_in_upper_case_and_shown_on_the_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var (result, _) = await AddAsync(host, "kraken", "de");

        Assert.True(result.Ok, string.Join(" ", result.Errors));
        Assert.Equal("DE", result.Account!.Country);
        Assert.Equal("DE", (await host.AccountRowAsync(result.Account.Id)).Country);
        Assert.Equal("DE", (await host.Accounts.GetAsync(Store, result.Account.Id))!.Country);
    }

    [Fact]
    public async Task A_wrong_country_is_refused_before_the_exchange_is_asked()
    {
        await using var host = await TestHost.CreateAsync(database);
        var (result, fake) = await AddAsync(host, "kraken", "Germany");

        Assert.False(result.Ok);
        Assert.Equal([AccountService.InvalidCountry], result.Errors);
        Assert.Equal(0, fake.AccountCalls);
        Assert.Empty(await host.Accounts.ListAsync(Store));
    }

    [Fact]
    public async Task The_key_test_sends_the_country_to_the_exchange()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Exchanges.Register("test-key", new FakeExchange { Uid = "77" });

        var test = await host.Accounts.TestKeyAsync("kraken", null, "fr", new ExchangeCredentials("test-key", "test-secret", null));

        Assert.True(test.Ok);
        Assert.Equal("FR", Assert.Single(host.Exchanges.Created).Country);
    }

    [Fact]
    public async Task A_key_test_with_a_wrong_country_asks_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        host.Exchanges.Register("test-key", new FakeExchange { Uid = "77" });

        var test = await host.Accounts.TestKeyAsync("kraken", null, "FRA", new ExchangeCredentials("test-key", "test-secret", null));

        Assert.False(test.Ok);
        Assert.Equal([AccountService.InvalidCountry], test.Errors);
        Assert.Empty(host.Exchanges.Created);
    }

    [Fact]
    public async Task Every_client_of_a_stored_account_carries_its_country()
    {
        await using var host = await TestHost.CreateAsync(database);
        var (result, _) = await AddAsync(host, "kraken", "DE");
        Assert.True(result.Ok, string.Join(" ", result.Errors));
        // Adding tests the key and reads the catalogue: both requests already carry the country.
        Assert.NotEmpty(host.Exchanges.Created);
        Assert.All(host.Exchanges.Created, options => Assert.Equal("DE", options.Country));
        host.Exchanges.Created.Clear();

        var row = await host.AccountRowAsync(result.Account!.Id);
        var clients = host.Get<ExchangeClientProvider>();
        clients.GetClient(row);
        clients.GetClient(row, out _);
        clients.GetClient(row, ["USDT"]);
        Assert.Null(await host.Accounts.RefreshCatalogueAsync(Store, row.Id));

        Assert.Equal(4, host.Exchanges.Created.Count);
        Assert.All(host.Exchanges.Created, options => Assert.Equal("DE", options.Country));
    }

    [Fact]
    public async Task An_account_without_a_country_sends_none()
    {
        await using var host = await TestHost.CreateAsync(database);
        var (result, _) = await AddAsync(host, "binance", null);

        Assert.True(result.Ok, string.Join(" ", result.Errors));
        Assert.Null(result.Account!.Country);
        Assert.All(host.Exchanges.Created, options => Assert.Null(options.Country));
    }

    [Fact]
    public async Task An_update_keeps_changes_or_removes_the_country()
    {
        await using var host = await TestHost.CreateAsync(database);
        var (added, _) = await AddAsync(host, "kraken", "DE");
        var id = added.Account!.Id;

        var kept = await host.Accounts.UpdateAsync(Store, id, new AccountUpdate { Label = "Renamed" });
        Assert.Equal("DE", kept.Account!.Country);

        var changed = await host.Accounts.UpdateAsync(Store, id, new AccountUpdate { Country = "at" });
        Assert.Equal("AT", changed.Account!.Country);

        var refused = await host.Accounts.UpdateAsync(Store, id, new AccountUpdate { Country = "Austria" });
        Assert.False(refused.Ok);
        Assert.Equal([AccountService.InvalidCountry], refused.Errors);
        Assert.Equal("AT", (await host.AccountRowAsync(id)).Country);

        var removed = await host.Accounts.UpdateAsync(Store, id, new AccountUpdate { Country = "" });
        Assert.Null(removed.Account!.Country);
        Assert.Null((await host.AccountRowAsync(id)).Country);
    }

    private static async Task<(AccountResult Result, FakeExchange Exchange)> AddAsync(TestHost host, string exchange, string? country)
    {
        var apiKey = "country-key-" + Guid.NewGuid().ToString("N");
        var fake = host.Exchanges.Register(apiKey, new FakeExchange { Uid = "uid-" + Guid.NewGuid().ToString("N")[..8] }
            .Offer("USDT", "tron", "TRX"));
        var result = await host.Accounts.AddAsync(Store, new AccountInput
        {
            Exchange = exchange,
            Country = country,
            ApiKey = apiKey,
            ApiSecret = "secret-" + Guid.NewGuid().ToString("N")
        });
        return (result, fake);
    }
}
