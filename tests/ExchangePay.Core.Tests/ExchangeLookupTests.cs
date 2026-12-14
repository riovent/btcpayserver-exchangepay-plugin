using System.Reflection;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Binance;
using ExchangePay.Core.Exchanges.Bybit;
using ExchangePay.Core.Exchanges.Coinbase;
using ExchangePay.Core.Exchanges.CryptoCom;
using ExchangePay.Core.Exchanges.Gate;
using ExchangePay.Core.Exchanges.Okx;
using ExchangePay.Core.Exchanges.WhiteBit;

namespace ExchangePay.Core.Tests;

public class ExchangeLookupTests
{
    // How long a caller may take from the moment it notes as the time of sending until the request has
    // left. The number is the caller's own rule. It stands here because the adapters' waits are internal
    // to this library: only a test of this library can hold the constant against both.
    private static readonly TimeSpan CallerMayTake = TimeSpan.FromSeconds(70);

    // How long after it was sent each exchange may still take a request. Until then a lookup that finds
    // nothing is not final.
    public static TheoryData<string, TimeSpan> AdapterWaits => new()
    {
        { "Binance, a request that moves money", TimeSpan.FromMilliseconds(BinanceClient.MoneyRecvWindow) },
        { "Bybit, a signed request", TimeSpan.FromMilliseconds(BybitClient.RecvWindow) },
        { "OKX, an order", OkxClient.OrderDeadline },
        { "WhiteBIT, a signed request", WhiteBitClient.RequestLifetime },
        { "Gate, an order", GateClient.OrderDeadline },
        { "Gate, a signed request", GateClient.RequestLifetime },
        { "Crypto.com, a signed request", CryptoComClient.RequestLifetime },
        { "Coinbase, an order", CoinbaseClient.OrderRequestLifetime },
        // These two adapters have no constant for the wait. The numbers are the ones their comments give:
        // Bitget takes a signed request for 30 seconds, and OKX takes a request without a deadline of its
        // own, which a withdrawal is, while its timestamp is at most 30 seconds old.
        { "Bitget, a signed request", TimeSpan.FromSeconds(30) },
        { "OKX, a request without a deadline", TimeSpan.FromSeconds(30) }
    };

    [Fact]
    public void AbsenceWait_is_five_minutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), ExchangeLookup.AbsenceWait);
    }

    [Theory]
    [MemberData(nameof(AdapterWaits))]
    public void AbsenceWait_is_longer_than_the_callers_time_to_send_plus_the_exchanges_wait(string request, TimeSpan wait)
    {
        Assert.True(wait > TimeSpan.Zero, request);
        Assert.True(ExchangeLookup.AbsenceWait > CallerMayTake + wait, $"{request}: {wait}");
    }

    [Fact]
    public void AbsenceWait_is_longer_than_every_lifetime_and_deadline_an_adapter_declares()
    {
        // Found by name, so that a wait a later change gives an adapter is held against the constant
        // without anyone having to remember the list above: every TimeSpan of an exchange client whose
        // name ends in "Lifetime" or "Deadline".
        var waits = typeof(ExchangeLookup).Assembly.GetTypes()
            .Where(type => typeof(IExchangeClient).IsAssignableFrom(type))
            .SelectMany(type => type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(field => field.FieldType == typeof(TimeSpan)
                            && (field.Name.EndsWith("Lifetime", StringComparison.Ordinal) || field.Name.EndsWith("Deadline", StringComparison.Ordinal)))
            .Select(field => (Name: $"{field.DeclaringType!.Name}.{field.Name}", Wait: (TimeSpan)field.GetValue(null)!))
            .ToList();

        // Six adapters' constants are named so today. Fewer means this search has stopped finding them.
        Assert.True(waits.Count >= 6, $"Found only {string.Join(", ", waits.Select(w => w.Name))}");
        Assert.All(waits, w => Assert.True(ExchangeLookup.AbsenceWait > CallerMayTake + w.Wait, $"{w.Name}: {w.Wait}"));
        // The longest of them is the one the constant was sized for.
        Assert.Equal(CoinbaseClient.OrderRequestLifetime, waits.Max(w => w.Wait));
        Assert.Equal(TimeSpan.FromMinutes(2), CoinbaseClient.OrderRequestLifetime);
    }

    [Fact]
    public void A_lookup_sent_after_AbsenceWait_still_searches_back_to_the_request()
    {
        Assert.True(ExchangeLookup.AbsenceWait < ExchangeLookup.ClientIdWindow);
    }
}
