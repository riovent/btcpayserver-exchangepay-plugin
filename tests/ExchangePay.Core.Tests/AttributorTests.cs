using ExchangePay.Core.Matching;
using ExchangePay.Core.Reservations;

namespace ExchangePay.Core.Tests;

public class AttributorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private const string Account = "binance:1";

    private static ReservationFacts Reserved(string id, DateTimeOffset from, DateTimeOffset? released = null,
        string? network = null, string account = Account, string asset = "USDT", DateTimeOffset? lateUntil = null) => new()
    {
        Id = id,
        Claim = new Claim { AccountKey = account, Asset = asset, NetworkId = network },
        Mode = MatchMode.ReservedAddress,
        From = from,
        ReleasedAt = released,
        LateUntil = lateUntil ?? from.AddHours(24)
    };

    private static ReservationFacts Exact(string id, decimal amount, DateTimeOffset from, DateTimeOffset? released = null,
        string? network = null, decimal tolerance = 0) => new()
    {
        Id = id,
        Claim = new Claim { AccountKey = Account, Asset = "USDT", NetworkId = network, Amount = amount },
        Mode = MatchMode.ExactAmount,
        From = from,
        ReleasedAt = released,
        LateUntil = from.AddHours(24),
        TolerancePercent = tolerance
    };

    private static DepositFacts Deposit(decimal amount, DateTimeOffset at, string? network = "tron", DateTimeOffset? seen = null,
        string account = Account, string asset = "USDT") => new()
    {
        AccountKey = account, Asset = asset, NetworkId = network, Amount = amount, Timestamp = at, FirstSeen = seen ?? at.AddSeconds(5)
    };

    [Fact]
    public void A_partial_payment_goes_to_the_invoice_that_holds_the_address()
    {
        var r = Reserved("inv1", T0);
        var a = DepositAttributor.Attribute(Deposit(5m, T0.AddMinutes(3)), [r]);
        Assert.Equal(AttributionKind.Matched, a.Kind);
        Assert.Equal("inv1", a.ReservationId);
        // Any network of the asset counts when the lock is on the asset.
        Assert.Equal("inv1", DepositAttributor.Attribute(Deposit(10m, T0.AddMinutes(4), "bsc"), [r]).ReservationId);
        // Internal transfers without a network count too.
        Assert.Equal("inv1", DepositAttributor.Attribute(Deposit(10m, T0.AddMinutes(4), null), [r]).ReservationId);
    }

    [Fact]
    public void Other_accounts_and_assets_are_never_mixed_up()
    {
        var r = Reserved("inv1", T0);
        Assert.Equal(AttributionKind.Unmatched, DepositAttributor.Attribute(Deposit(5m, T0.AddMinutes(3), account: "binance:2"), [r]).Kind);
        Assert.Equal(AttributionKind.Unmatched, DepositAttributor.Attribute(Deposit(5m, T0.AddMinutes(3), asset: "USDC"), [r]).Kind);
    }

    [Fact]
    public void A_deposit_from_before_the_reservation_is_not_taken()
    {
        var r = Reserved("inv1", T0);
        // Known to this server before the reservation began.
        Assert.Equal(AttributionKind.Unmatched, DepositAttributor.Attribute(Deposit(5m, T0.AddMinutes(-10), seen: T0.AddMinutes(-9)), [r]).Kind);
        // First seen later, but the exchange dates it well before the reservation.
        Assert.Equal(AttributionKind.Unmatched, DepositAttributor.Attribute(Deposit(5m, T0.AddMinutes(-10), seen: T0.AddMinutes(1)), [r]).Kind);
    }

    [Fact]
    public void A_small_clock_difference_does_not_lose_a_payment()
    {
        var r = Reserved("inv1", T0);
        var a = DepositAttributor.Attribute(Deposit(5m, T0.AddSeconds(-40), seen: T0.AddSeconds(20)), [r]);
        Assert.Equal(AttributionKind.Matched, a.Kind);
    }

    [Fact]
    public void The_exchange_time_decides_between_two_holders_in_a_row()
    {
        var first = Reserved("inv1", T0, T0.AddMinutes(25));
        var second = Reserved("inv2", T0.AddMinutes(25).AddSeconds(1));
        // Sent in the first holder's time, read after the second took over.
        var a = DepositAttributor.Attribute(Deposit(20m, T0.AddMinutes(24), seen: T0.AddMinutes(26)), [first, second]);
        Assert.Equal("inv1", a.ReservationId);
        Assert.Equal(AttributionKind.Matched, a.Kind);
        // Sent in the second holder's time.
        Assert.Equal("inv2", DepositAttributor.Attribute(Deposit(20m, T0.AddMinutes(27)), [first, second]).ReservationId);
    }

    [Fact]
    public void A_late_payment_goes_to_the_last_holder_while_the_invoice_is_still_watched()
    {
        var older = Reserved("inv0", T0.AddHours(-3), T0.AddHours(-2));
        var last = Reserved("inv1", T0, T0.AddMinutes(25));
        var a = DepositAttributor.Attribute(Deposit(20m, T0.AddMinutes(40)), [older, last]);
        Assert.Equal(AttributionKind.Late, a.Kind);
        Assert.Equal("inv1", a.ReservationId);

        // The last holder is no longer watched; an older invoice is not credited in its place.
        var expired = last with { LateUntil = T0.AddMinutes(30) };
        Assert.Equal(AttributionKind.Unmatched, DepositAttributor.Attribute(Deposit(20m, T0.AddMinutes(40)), [older, expired]).Kind);
    }

    [Fact]
    public void Exact_amounts_pick_their_invoice()
    {
        var a = Exact("inv1", 20.00m, T0);
        var b = Exact("inv2", 20.01m, T0);
        Assert.Equal("inv1", DepositAttributor.Attribute(Deposit(20m, T0.AddMinutes(1)), [a, b]).ReservationId);
        Assert.Equal("inv2", DepositAttributor.Attribute(Deposit(20.010m, T0.AddMinutes(1), "bsc"), [a, b]).ReservationId);
        Assert.Equal(AttributionKind.Unmatched, DepositAttributor.Attribute(Deposit(20.02m, T0.AddMinutes(1)), [a, b]).Kind);
        Assert.Equal(AttributionKind.Unmatched, DepositAttributor.Attribute(Deposit(19.5m, T0.AddMinutes(1)), [a, b]).Kind);
    }

    [Fact]
    public void A_short_amount_inside_the_tolerance_counts_only_when_one_invoice_can_be_meant()
    {
        var a = Exact("inv1", 100.00m, T0, tolerance: 1);
        Assert.Equal("inv1", DepositAttributor.Attribute(Deposit(99.20m, T0.AddMinutes(1)), [a]).ReservationId);
        Assert.Equal(AttributionKind.Unmatched, DepositAttributor.Attribute(Deposit(98.99m, T0.AddMinutes(1)), [a]).Kind);
        // Above the amount is never a near match.
        Assert.Equal(AttributionKind.Unmatched, DepositAttributor.Attribute(Deposit(100.5m, T0.AddMinutes(1)), [a]).Kind);

        var b = Exact("inv2", 100.01m, T0, tolerance: 1);
        Assert.Equal(AttributionKind.Ambiguous, DepositAttributor.Attribute(Deposit(99.20m, T0.AddMinutes(1)), [a, b]).Kind);
        // An exact hit still wins over a near one.
        Assert.Equal("inv1", DepositAttributor.Attribute(Deposit(100.00m, T0.AddMinutes(1)), [a, b]).ReservationId);
    }

    [Fact]
    public void A_late_exact_amount_goes_to_the_invoice_that_asked_for_it()
    {
        var a = Exact("inv1", 20.00m, T0, T0.AddMinutes(25));
        var b = Exact("inv2", 20.01m, T0, T0.AddMinutes(25));
        var late = DepositAttributor.Attribute(Deposit(20.01m, T0.AddMinutes(50)), [a, b]);
        Assert.Equal(AttributionKind.Late, late.Kind);
        Assert.Equal("inv2", late.ReservationId);
    }

    [Fact]
    public void With_network_locks_the_network_decides()
    {
        var tron = Reserved("inv1", T0, network: "tron");
        var bsc = Reserved("inv2", T0, network: "bsc");
        Assert.Equal("inv1", DepositAttributor.Attribute(Deposit(5m, T0.AddMinutes(1), "tron"), [tron, bsc]).ReservationId);
        Assert.Equal("inv2", DepositAttributor.Attribute(Deposit(5m, T0.AddMinutes(1), "bsc"), [tron, bsc]).ReservationId);
        Assert.Equal(AttributionKind.Unmatched, DepositAttributor.Attribute(Deposit(5m, T0.AddMinutes(1), "ethereum"), [tron, bsc]).Kind);
    }

    [Fact]
    public void A_deposit_without_a_network_is_never_guessed_between_two_network_locks()
    {
        var tron = Reserved("inv1", T0, network: "tron");
        var bsc = Reserved("inv2", T0, network: "bsc");
        var a = DepositAttributor.Attribute(Deposit(5m, T0.AddMinutes(1), null), [tron, bsc]);
        Assert.Equal(AttributionKind.Ambiguous, a.Kind);
        Assert.Null(a.ReservationId);
        // With a single invoice waiting there is nothing to guess.
        Assert.Equal("inv1", DepositAttributor.Attribute(Deposit(5m, T0.AddMinutes(1), null), [tron]).ReservationId);
    }

    [Fact]
    public void Nonsense_amounts_are_ignored()
    {
        Assert.Equal(AttributionKind.Unmatched, DepositAttributor.Attribute(Deposit(0m, T0.AddMinutes(1)), [Reserved("inv1", T0)]).Kind);
    }
}
