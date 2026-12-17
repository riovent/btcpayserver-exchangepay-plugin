#if DEBUG
using System.Net;
using System.Text;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The setting of a Debug build that sends the accounts of one exchange to a stand-in on the same machine.
/// It takes an address on this machine and no other, it touches no other exchange, and a value it cannot
/// use keeps every account from every exchange instead of letting them through. A release build has neither
/// the setting nor these tests. The requests of these tests end in memory, not on a network.
/// </summary>
public sealed class StandInExchangeTests
{
    private const string Setting = "bitstamp=https://127.0.0.1:23443/api/v2/";

    private static ExchangeConnectionOptions OptionsOf(ExchangeKind exchange) => new()
    {
        Exchange = exchange,
        Credentials = new ExchangeCredentials("key-of-a-test", "secret-of-a-test", "passphrase-of-a-test")
    };

    /// <summary>Answers every request with an empty list and keeps where each one went.</summary>
    private sealed class Recording : HttpMessageHandler
    {
        public List<Uri> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Asked)
                Asked.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>The plugin's own services with the setting in front of them, the way the plugin starts.</summary>
    private static ServiceProvider Start(string? setting, Recording? transport = null, CapturedLogs? logs = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            if (logs is not null)
                logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs);
        });
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        StandInExchange.Register(services, setting);
        ExchangePayPlugin.AddServices(services, ExchangePayAssets.FromConfiguration(null));
        // As the plugin registers it with its background work: only where nothing took its place.
        services.TryAddSingleton<IPushClientFactory, PushClientFactory>();
        if (transport is not null)
            services.AddHttpClient(ExchangePayConstants.ExchangeHttpClient).ConfigurePrimaryHttpMessageHandler(() => transport);
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("bitstamp=https://127.0.0.1:23443/api/v2/", ExchangeKind.Bitstamp, "https://127.0.0.1:23443/api/v2/")]
    [InlineData("  Bitstamp = https://localhost:8443/ ", ExchangeKind.Bitstamp, "https://localhost:8443/")]
    [InlineData("okx=https://[::1]:9443/", ExchangeKind.Okx, "https://[::1]:9443/")]
    [InlineData("binance=https://127.0.0.2/a=b/", ExchangeKind.Binance, "https://127.0.0.2/a=b/")]
    public void The_setting_names_an_exchange_and_an_address_on_this_machine(string value, ExchangeKind exchange, string address)
    {
        var standIn = StandInExchange.Parse(value);

        Assert.Equal(exchange, standIn.Exchange.Kind);
        Assert.Equal(new Uri(address), standIn.RestBase);
    }

    [Theory]
    [InlineData("https://127.0.0.1:23443/", "an exchange and an address")]
    [InlineData("bitstamp", "an exchange and an address")]
    [InlineData("bitstamp=", "an exchange and an address")]
    [InlineData("=https://127.0.0.1:23443/", "an exchange and an address")]
    [InlineData("nowhere=https://127.0.0.1:23443/", "'nowhere' is not an exchange")]
    // On Linux a path alone reads as the address of a file.
    [InlineData("bitstamp=/api/v2/", "https://")]
    [InlineData("bitstamp=api/v2", "not a full web address")]
    [InlineData("bitstamp=127.0.0.1:23443", "not a full web address")]
    [InlineData("bitstamp=http://127.0.0.1:23443/", "https://")]
    [InlineData("bitstamp=wss://127.0.0.1:23443/", "https://")]
    [InlineData("bitstamp=https://www.bitstamp.net/api/v2/", "on this machine")]
    [InlineData("bitstamp=https://example.com/", "on this machine")]
    [InlineData("bitstamp=https://127.0.0.1.example.com/", "on this machine")]
    [InlineData("bitstamp=https://localhost.example.com/", "on this machine")]
    [InlineData("bitstamp=https://10.0.0.5/", "on this machine")]
    [InlineData("bitstamp=https://192.168.1.1:23443/", "on this machine")]
    [InlineData("bitstamp=https://0.0.0.0:23443/", "on this machine")]
    [InlineData("bitstamp=https://example.com@127.0.0.1/", "nothing else")]
    [InlineData("bitstamp=https://127.0.0.1/?to=example.com", "nothing else")]
    [InlineData("bitstamp=https://127.0.0.1/#part", "nothing else")]
    public void A_value_that_is_anything_else_is_refused_with_the_reason(string value, string reason)
    {
        var error = Assert.Throws<FormatException>(() => StandInExchange.Parse(value));

        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void The_example_in_the_reason_is_a_value_that_can_be_used()
    {
        var error = Assert.Throws<FormatException>(() => StandInExchange.Parse(""));

        // The example names an exchange of this version, whichever exchanges that version has.
        var example = System.Text.RegularExpressions.Regex.Match(error.Message, @"as in (\S+=https://\S+)\.$");
        Assert.True(example.Success, error.Message);
        var standIn = StandInExchange.Parse(example.Groups[1].Value);
        Assert.Same(global::ExchangePay.Core.Exchanges.ExchangeRegistry.All[0], standIn.Exchange);
        Assert.True(standIn.RestBase.IsLoopback);
    }

    [Fact]
    public void Only_the_named_exchange_is_given_the_address()
    {
        var standIn = StandInExchange.Parse(Setting);

        var own = standIn.Apply(OptionsOf(ExchangeKind.Bitstamp) with { Region = "global", Country = "DE" });
        Assert.Equal(new Uri("https://127.0.0.1:23443/api/v2/"), own.BaseUri);
        // Nothing else of the account changes.
        Assert.Equal(OptionsOf(ExchangeKind.Bitstamp) with { Region = "global", Country = "DE", BaseUri = own.BaseUri }, own);

        Assert.All(ExchangeRegistry.All.Where(d => d.Kind != ExchangeKind.Bitstamp), descriptor =>
        {
            var options = OptionsOf(descriptor.Kind);
            Assert.Same(options, standIn.Apply(options));
            Assert.False(standIn.Covers(descriptor.Kind));
        });
        Assert.True(standIn.Covers(ExchangeKind.Bitstamp));
    }

    [Fact]
    public async Task With_the_setting_an_account_of_that_exchange_asks_the_stand_in_and_no_other_account_does()
    {
        var transport = new Recording();
        await using var services = Start(Setting, transport);
        var clients = services.GetRequiredService<ExchangeClientProvider>();
        var credentials = OptionsOf(ExchangeKind.Bitstamp).Credentials;

        // A key that is tested before it is stored and a stored account both end here.
        await clients.GetClient(ExchangeRegistry.Get(ExchangeKind.Bitstamp), null, credentials).GetAssetNetworksAsync(TestContext.Current.CancellationToken);

        Assert.NotEmpty(transport.Asked);
        Assert.All(transport.Asked, asked =>
        {
            Assert.Equal("127.0.0.1:23443", asked.Authority);
            Assert.StartsWith("/api/v2/", asked.AbsolutePath);
            Assert.Equal(Uri.UriSchemeHttps, asked.Scheme);
        });

        // Any other exchange is asked at its own address, as without the setting.
        transport.Asked.Clear();
        var binance = ExchangeRegistry.Get(ExchangeKind.Binance);
        try
        {
            await clients.GetClient(binance, null, credentials).GetAssetNetworksAsync(TestContext.Current.CancellationToken);
        }
        catch (Exception ex) when (ex is ExchangeApiException or FormatException or InvalidOperationException)
        {
            // An empty list is not what Binance answers; where the request went is all that counts here.
        }
        Assert.NotEmpty(transport.Asked);
        Assert.All(transport.Asked, asked => Assert.Equal(binance.Regions[0].RestBase.Host, asked.Host));
    }

    [Fact]
    public async Task With_the_setting_no_account_of_that_exchange_gets_a_push_connection()
    {
        // OKX has push connections; an account that talks to a stand-in must not open one to OKX itself.
        await using var services = Start("okx=https://127.0.0.1:23443/");
        var push = services.GetRequiredService<IPushClientFactory>();
        var okx = ExchangeRegistry.Get(ExchangeKind.Okx);
        var binance = ExchangeRegistry.Get(ExchangeKind.Binance);
        Assert.NotNull(okx.CreatePushClient);
        Assert.NotNull(binance.CreatePushClient);

        Assert.Null(push.Create(okx, OptionsOf(ExchangeKind.Okx)));
        // Building a client connects nothing; that is done when it is run.
        Assert.NotNull(push.Create(binance, OptionsOf(ExchangeKind.Binance)));
    }

    [Theory]
    [InlineData("bitstamp=https://www.bitstamp.net/api/v2/", "on this machine")]
    [InlineData("bitstamp=http://127.0.0.1:23443/", "https://")]
    [InlineData("somewhere", "an exchange and an address")]
    public async Task A_setting_that_cannot_be_used_keeps_every_account_from_every_exchange(string setting, string reason)
    {
        var transport = new Recording();
        var logs = new CapturedLogs();
        await using var services = Start(setting, transport, logs);
        var clients = services.GetRequiredService<ExchangeClientProvider>();
        var push = services.GetRequiredService<IPushClientFactory>();

        Assert.All(ExchangeRegistry.All, descriptor =>
        {
            var error = Assert.Throws<AccountUnavailableException>(() =>
                clients.GetClient(descriptor, null, OptionsOf(descriptor.Kind).Credentials));
            Assert.Contains("'exchangepay-standin' can't be used", error.Message);
            Assert.Contains(reason, error.Message);
            Assert.Null(push.Create(descriptor, OptionsOf(descriptor.Kind)));
        });
        Assert.Empty(transport.Asked);

        foreach (var task in services.GetServices<IStartupTask>())
            await task.ExecuteAsync(TestContext.Current.CancellationToken);
        var line = Assert.Single(logs.At(LogLevel.Error));
        Assert.Contains(reason, line.Everything);
        Assert.Contains("No exchange account is used in this run", line.Message);
    }

    [Fact]
    public async Task The_server_log_says_at_the_start_that_a_stand_in_is_used()
    {
        var logs = new CapturedLogs();
        await using var services = Start(Setting, logs: logs);

        foreach (var task in services.GetServices<IStartupTask>())
            await task.ExecuteAsync(TestContext.Current.CancellationToken);

        var line = Assert.Single(logs.At(LogLevel.Warning));
        Assert.Contains("Debug build", line.Message);
        Assert.Contains("Bitstamp", line.Everything);
        Assert.Contains("https://127.0.0.1:23443/api/v2/", line.Everything);
        // The key of an account has no way into this line: it is written before any account is read.
        Assert.Empty(logs.At(LogLevel.Error));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Without_the_setting_nothing_stands_in_front_of_the_plugin_s_own_factories(string? setting)
    {
        var services = new ServiceCollection();
        StandInExchange.Register(services, setting);
        Assert.Empty(services);

        await using var started = Start(setting);
        Assert.IsType<ExchangeClientFactory>(started.GetRequiredService<IExchangeClientFactory>());
        Assert.IsType<PushClientFactory>(started.GetRequiredService<IPushClientFactory>());
        Assert.Empty(started.GetServices<IStartupTask>());
    }
}
#endif
