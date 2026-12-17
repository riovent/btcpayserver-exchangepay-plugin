using ExchangePay.Core.Security;
using ExchangePay.Core.Sweeping;

namespace ExchangePay.Core.Tests;

public class SweepAndKeyTests
{
    private static AssetNetwork Net(string network, decimal? fee, decimal? min = null, int? precision = 6,
        bool withdraw = true, bool deposit = true, decimal? minDeposit = null, string asset = "USDT") => new()
    {
        Asset = asset, Chain = network.ToUpperInvariant(), NetworkId = network, WithdrawFee = fee, WithdrawMin = min,
        WithdrawPrecision = precision, WithdrawEnabled = withdraw, DepositEnabled = deposit, MinDeposit = minDeposit
    };

    [Fact]
    public void Routes_are_the_shared_networks_cheapest_first()
    {
        var source = new[] { Net("ethereum", 4m), Net("tron", 1m), Net("bsc", 0.3m), Net("solana", null), Net("aptos", 0.1m, withdraw: false) };
        var target = new[] { Net("tron", null), Net("ethereum", null), Net("bsc", null, deposit: false), Net("solana", null), Net("aptos", null) };
        var routes = SweepPlanner.Routes("USDT", source, target, sameExchange: false);
        Assert.Equal(["tron", "ethereum"], routes.Select(r => r.Source.NetworkId));
    }

    [Fact]
    public void Unknown_networks_only_match_inside_one_exchange()
    {
        var source = new[] { Net("x-newchain", 0.1m) };
        var target = new[] { Net("x-newchain", null) };
        Assert.Empty(SweepPlanner.Routes("USDT", source, target, sameExchange: false));
        Assert.Single(SweepPlanner.Routes("USDT", source, target, sameExchange: true));
    }

    [Fact]
    public void Sends_the_balance_minus_what_to_keep_and_room_for_the_fee()
    {
        var routes = SweepPlanner.Routes("USDT", [Net("tron", 1m, min: 10m)], [Net("tron", null)], false);
        var d = SweepPlanner.Plan(new SweepPolicy { MinAmount = 50m, KeepAmount = 5m, MaxFeePercent = 2m }, 250.1234567m, routes);
        Assert.True(d.ShouldSweep);
        Assert.Equal(244.123456m, d.Amount);
        Assert.Equal("tron", d.Route!.Source.NetworkId);
    }

    [Fact]
    public void Skips_when_a_limit_is_not_met()
    {
        var policy = new SweepPolicy { MinAmount = 50m, MaxFeePercent = 1m };
        var tron = SweepPlanner.Routes("USDT", [Net("tron", 1m, min: 10m)], [Net("tron", null, minDeposit: 1m)], false);
        Assert.False(SweepPlanner.Plan(policy, 40m, tron).ShouldSweep);
        Assert.False(SweepPlanner.Plan(policy, 0.5m, tron).ShouldSweep);
        // Fee above one percent of the amount.
        Assert.False(SweepPlanner.Plan(policy, 90m, tron).ShouldSweep);
        Assert.True(SweepPlanner.Plan(policy, 150m, tron).ShouldSweep);
        Assert.False(SweepPlanner.Plan(policy, 150m, []).ShouldSweep);
        Assert.False(SweepPlanner.Plan(policy with { MinAmount = -1 }, 150m, tron).ShouldSweep);
    }

    [Fact]
    public void A_skip_names_the_limit_that_refused()
    {
        var policy = new SweepPolicy { MinAmount = 50m, MaxFeePercent = 1m };
        var tron = SweepPlanner.Routes("USDT", [Net("tron", 1m, min: 60m)], [Net("tron", null, minDeposit: 200m)], false);
        Assert.Equal(SweepRefusal.NothingLeft, SweepPlanner.Plan(policy, 1m, tron).Refusal);
        Assert.Equal(SweepRefusal.BelowMinimum, SweepPlanner.Plan(policy, 40m, tron).Refusal);
        Assert.Equal(SweepRefusal.BelowWithdrawMinimum, SweepPlanner.Plan(policy, 56m, tron).Refusal);
        Assert.Equal(SweepRefusal.BelowDepositMinimum, SweepPlanner.Plan(policy, 150m, tron).Refusal);
        Assert.Equal(SweepRefusal.FeeShare, SweepPlanner.Plan(policy with { MaxFeePercent = 0.1m }, 300m, tron).Refusal);
        Assert.Equal(SweepRefusal.None, SweepPlanner.Plan(policy, 300m, tron).Refusal);
        Assert.Equal(SweepRefusal.Other, SweepPlanner.Plan(policy, 300m, []).Refusal);
        Assert.Equal(SweepRefusal.Other, SweepPlanner.Plan(policy with { MinAmount = -1 }, 300m, tron).Refusal);
    }

    [Fact]
    public void The_sentences_write_numbers_with_a_point_whatever_the_language_of_the_server()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        var comma = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
        comma.NumberFormat.NumberDecimalSeparator = ",";
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = comma;
            var tron = SweepPlanner.Routes("USDT", [Net("tron", 1.5m, min: 10m)], [Net("tron", null)], false);
            var sent = SweepPlanner.Plan(new SweepPolicy { MaxFeePercent = 5m }, 250.75m, tron);
            Assert.Equal("Send 249.25 over TRON, fee 1.5.", sent.Reason);
            var kept = SweepPlanner.Plan(new SweepPolicy { MaxFeePercent = 0.5m }, 250.75m, tron);
            Assert.Equal("The fee of 1.5 on TRON is more than 0.5% of 249.25.", kept.Reason);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void Falls_back_to_the_next_route_when_the_cheapest_cannot_carry_the_amount()
    {
        var routes = SweepPlanner.Routes("USDT",
            [Net("bsc", 0.1m, min: 500m), Net("tron", 1m, min: 10m)], [Net("bsc", null), Net("tron", null)], false);
        var d = SweepPlanner.Plan(new SweepPolicy { MinAmount = 10m, MaxFeePercent = 5m }, 200m, routes);
        Assert.True(d.ShouldSweep);
        Assert.Equal("tron", d.Route!.Source.NetworkId);
    }

    [Fact]
    public void One_transfer_takes_no_more_than_the_exchange_sends_in_one_withdrawal()
    {
        var policy = new SweepPolicy { MinAmount = 10m, MaxFeePercent = 5m };
        var capped = SweepPlanner.Routes("USDT", [Net("tron", 1m, min: 10m) with { WithdrawMax = 500m }], [Net("tron", null)], false);

        // More than the limit is there: the limit is sent, and the rest stays for the next transfer.
        var d = SweepPlanner.Plan(policy, 1800m, capped);
        Assert.True(d.ShouldSweep);
        Assert.Equal(500m, d.Amount);

        // Exactly the limit and its fee, and less than the limit: nothing is cut.
        Assert.Equal(500m, SweepPlanner.Plan(policy, 501m, capped).Amount);
        Assert.Equal(499.5m, SweepPlanner.Plan(policy, 500.5m, capped).Amount);
        Assert.Equal(120m, SweepPlanner.Plan(policy, 121m, capped).Amount);
    }

    [Fact]
    public void A_limit_with_more_decimals_than_a_withdrawal_takes_is_rounded_down_not_up()
    {
        var routes = SweepPlanner.Routes("USDT", [Net("tron", 1m, precision: 2) with { WithdrawMax = 99.999m }], [Net("tron", null)], false);
        var d = SweepPlanner.Plan(new SweepPolicy { MaxFeePercent = 5m }, 1000m, routes);
        Assert.True(d.ShouldSweep);
        Assert.Equal(99.99m, d.Amount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    public void No_limit_and_a_limit_that_is_not_a_positive_figure_cut_nothing(int? limit)
    {
        var routes = SweepPlanner.Routes("USDT", [Net("tron", 1m) with { WithdrawMax = limit }], [Net("tron", null)], false);
        Assert.Equal(1799m, SweepPlanner.Plan(new SweepPolicy { MaxFeePercent = 5m }, 1800m, routes).Amount);
    }

    [Fact]
    public void The_other_limits_are_held_against_the_amount_the_exchange_s_limit_leaves()
    {
        // The limit leaves 40, which is below the store's own smallest transfer of 50.
        var small = SweepPlanner.Routes("USDT", [Net("tron", 1m) with { WithdrawMax = 40m }], [Net("tron", null)], false);
        var below = SweepPlanner.Plan(new SweepPolicy { MinAmount = 50m, MaxFeePercent = 5m }, 1800m, small);
        Assert.False(below.ShouldSweep);
        Assert.Equal(SweepRefusal.BelowMinimum, below.Refusal);

        // The fee is one percent of the whole pool, and five percent of what one withdrawal may take.
        var share = SweepPlanner.Plan(new SweepPolicy { MaxFeePercent = 2m }, 1800m,
            SweepPlanner.Routes("USDT", [Net("tron", 2m) with { WithdrawMax = 40m }], [Net("tron", null)], false));
        Assert.False(share.ShouldSweep);
        Assert.Equal(SweepRefusal.FeeShare, share.Refusal);

        // A network whose limit refuses is passed over for the next one, like with any other limit.
        var two = SweepPlanner.Routes("USDT",
            [Net("bsc", 0.1m) with { WithdrawMax = 40m }, Net("tron", 1m) with { WithdrawMax = 900m }], [Net("bsc", null), Net("tron", null)], false);
        var next = SweepPlanner.Plan(new SweepPolicy { MinAmount = 50m, MaxFeePercent = 5m }, 1800m, two);
        Assert.True(next.ShouldSweep);
        Assert.Equal("tron", next.Route!.Source.NetworkId);
        Assert.Equal(900m, next.Amount);
    }

    [Fact]
    public void Rounds_down()
    {
        Assert.Equal(1.23m, SweepPlanner.RoundDown(1.239m, 2));
        Assert.Equal(1m, SweepPlanner.RoundDown(1.9m, 0));
    }

    [Fact]
    public void A_receive_key_may_not_withdraw_without_an_ip_lock()
    {
        Assert.True(KeyPolicy.CheckReceiveKey(new KeyPermissionReport { CanRead = true, CanTrade = false, CanWithdraw = false }).Ok);
        Assert.False(KeyPolicy.CheckReceiveKey(new KeyPermissionReport { CanRead = true, CanWithdraw = true, IpRestricted = false }).Ok);
        Assert.False(KeyPolicy.CheckReceiveKey(new KeyPermissionReport { CanRead = false }).Ok);
        var locked = KeyPolicy.CheckReceiveKey(new KeyPermissionReport { CanRead = true, CanWithdraw = true, CanTrade = false, IpRestricted = true });
        Assert.True(locked.Ok);
        Assert.NotEmpty(locked.Warnings);
        Assert.NotEmpty(KeyPolicy.CheckReceiveKey(new KeyPermissionReport { CanRead = true }).Warnings);
    }

    [Fact]
    public void A_sweep_key_must_withdraw_and_be_ip_locked()
    {
        Assert.True(KeyPolicy.CheckSweepKey(new KeyPermissionReport { CanRead = true, CanWithdraw = true, IpRestricted = true, CanTrade = false }).Ok);
        Assert.False(KeyPolicy.CheckSweepKey(new KeyPermissionReport { CanRead = true, CanWithdraw = false, IpRestricted = true }).Ok);
        Assert.False(KeyPolicy.CheckSweepKey(new KeyPermissionReport { CanRead = true, CanWithdraw = true, IpRestricted = false }).Ok);
        Assert.NotEmpty(KeyPolicy.CheckSweepKey(new KeyPermissionReport { CanRead = true, CanWithdraw = true }).Warnings);
    }
}
