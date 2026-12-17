#if DEBUG
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Push;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// For the people who work on the plugin, and part of a Debug build only: sends every account of one
/// exchange to a stand-in for that exchange on this machine, so that a whole payment can be run inside a
/// server without an exchange account (the stand-in is <c>tools/ExchangePay.StandIn</c>). A release build
/// has none of this, so on a merchant's server no setting can send a key anywhere but to the exchange.
/// <para>
/// The setting <see cref="ConfigKey"/> names the exchange and the address, as in
/// <c>bitstamp=https://127.0.0.1:23443/api/v2/</c>. The address has to be on this machine: a key must not
/// leave it because of a setting that was meant for a try. The accounts of that exchange get no push
/// connection, since that one would go to the exchange itself. Prices are not part of it: a price is still
/// read from the exchanges' public addresses.
/// </para>
/// <para>
/// A setting that can't be used does not fall back to the exchanges: then no client of any exchange is
/// built at all, and the pages and the server log say why.
/// </para>
/// </summary>
public sealed record StandInExchange(ExchangeDescriptor Exchange, Uri RestBase)
{
    /// <summary>The setting's key, read the same way as the plugin's other start-up setting.</summary>
    public const string ConfigKey = "exchangepay-standin";

    /// <summary>Reads <c>exchange=address</c>. Says what is wrong with a value it can't use.</summary>
    public static StandInExchange Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var parts = value.Split('=', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
            throw new FormatException($"It has to name an exchange and an address, as in {ExchangeRegistry.All[0].Id}=https://127.0.0.1:23443/.");
        var exchange = ExchangeRegistry.Find(parts[0])
                       ?? throw new FormatException($"'{parts[0]}' is not an exchange this version knows.");
        if (!Uri.TryCreate(parts[1], UriKind.Absolute, out var address))
            throw new FormatException("The address is not a full web address.");
        // The exchange clients take no other scheme for an address of their own.
        if (address.Scheme != Uri.UriSchemeHttps)
            throw new FormatException("The address has to begin with https://.");
        if (!address.IsLoopback)
            throw new FormatException("The address has to be on this machine (127.0.0.1, ::1 or localhost).");
        if (address.UserInfo.Length > 0 || address.Query.Length > 0 || address.Fragment.Length > 0)
            throw new FormatException("The address may hold a host, a port and a path, nothing else.");
        return new StandInExchange(exchange, address);
    }

    /// <summary>The options with the stand-in's address, for an account of the stand-in's exchange.</summary>
    public ExchangeConnectionOptions Apply(ExchangeConnectionOptions options) =>
        Covers(options.Exchange) ? options with { BaseUri = RestBase } : options;

    public bool Covers(ExchangeKind exchange) => exchange == Exchange.Kind;

    /// <summary>
    /// Puts the stand-in in front of the plugin's two factories. It has to run before the plugin registers
    /// its own, which then stay out. Without a setting nothing is registered.
    /// </summary>
    internal static void Register(IServiceCollection services, string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
            return;
        StandInExchange? standIn = null;
        string? error = null;
        try
        {
            standIn = Parse(setting);
        }
        catch (FormatException ex)
        {
            error = $"The setting '{ConfigKey}' can't be used: {ex.Message}";
        }
        services.AddSingleton<IExchangeClientFactory>(provider =>
            new ClientFactory(ActivatorUtilities.CreateInstance<ExchangeClientFactory>(provider), standIn, error));
        services.AddSingleton<IPushClientFactory>(provider =>
            new PushFactory(ActivatorUtilities.CreateInstance<PushClientFactory>(provider), standIn));
        services.AddTransient<IStartupTask>(provider => new Report(standIn, error, provider.GetRequiredService<ILogger<StandInExchange>>()));
    }

    private sealed class ClientFactory(IExchangeClientFactory inner, StandInExchange? standIn, string? error) : IExchangeClientFactory
    {
        public IExchangeClient Create(ExchangeDescriptor descriptor, ExchangeConnectionOptions options) =>
            standIn is null
                ? throw new AccountUnavailableException(error ?? "No exchange is used in this run.")
                : inner.Create(descriptor, standIn.Apply(options));
    }

    private sealed class PushFactory(IPushClientFactory inner, StandInExchange? standIn) : IPushClientFactory
    {
        public IDepositPushClient? Create(ExchangeDescriptor descriptor, ExchangeConnectionOptions options) =>
            standIn is null || standIn.Covers(descriptor.Kind) ? null : inner.Create(descriptor, options);
    }

    private sealed class Report(StandInExchange? standIn, string? error, ILogger logger) : IStartupTask
    {
        public Task ExecuteAsync(CancellationToken cancellationToken = default)
        {
            if (standIn is null)
            {
                logger.LogError("ExchangePay: {Error} No exchange account is used in this run.", error);
            }
            else
            {
                logger.LogWarning(
                    "ExchangePay: this is a Debug build and '{Setting}' is set. Every {Exchange} account talks to the stand-in at {Address} and has no push connection.",
                    ConfigKey, standIn.Exchange.DisplayName, standIn.RestBase);
            }
            return Task.CompletedTask;
        }
    }
}
#endif
