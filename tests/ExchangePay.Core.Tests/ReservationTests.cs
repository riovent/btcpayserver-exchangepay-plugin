using ExchangePay.Core.Reservations;

namespace ExchangePay.Core.Tests;

public class ReservationTests
{
    private static Claim Reserved(string account, string asset, string network, LockScope scope = LockScope.Asset) =>
        Claim.Create(account, asset, network, MatchMode.ReservedAddress, scope, null);

    private static Claim Exact(string account, string asset, string network, decimal amount, LockScope scope = LockScope.Asset) =>
        Claim.Create(account, asset, network, MatchMode.ExactAmount, scope, amount);

    [Fact]
    public void A_reserved_asset_blocks_every_network_and_amount_of_that_asset_only()
    {
        var held = Reserved("binance:1", "USDT", "tron");
        Assert.True(held.Overlaps(Reserved("binance:1", "USDT", "bsc")));
        Assert.True(held.Overlaps(Exact("binance:1", "USDT", "bsc", 20.01m)));
        Assert.False(held.Overlaps(Reserved("binance:1", "USDC", "tron")));
        Assert.False(held.Overlaps(Reserved("binance:2", "USDT", "tron")));
    }

    [Fact]
    public void A_network_lock_leaves_the_other_networks_free()
    {
        var held = Reserved("binance:1", "USDT", "tron", LockScope.Network);
        Assert.True(held.Overlaps(Reserved("binance:1", "USDT", "tron", LockScope.Network)));
        Assert.False(held.Overlaps(Reserved("binance:1", "USDT", "bsc", LockScope.Network)));
        // A lock on the whole asset still collides with it.
        Assert.True(held.Overlaps(Reserved("binance:1", "USDT", "bsc")));
    }

    [Fact]
    public void Exact_amounts_collide_only_on_the_same_amount()
    {
        var held = Exact("binance:1", "USDT", "tron", 20.00m);
        Assert.True(held.Overlaps(Exact("binance:1", "USDT", "bsc", 20m)));
        Assert.False(held.Overlaps(Exact("binance:1", "USDT", "tron", 20.01m)));
        Assert.Equal(held.LockKey, Exact("binance:1", "USDT", "bsc", 20m).LockKey);
        Assert.Equal("binance:1|USDT|*|20", held.LockKey);
        Assert.Equal("binance:1|USDT|tron|*", Reserved("binance:1", "usdt", "tron", LockScope.Network).LockKey);
    }

    [Fact]
    public void An_exact_claim_needs_an_amount()
    {
        Assert.Throws<ArgumentException>(() => Claim.Create("a", "USDT", "tron", MatchMode.ExactAmount, LockScope.Asset, null));
        Assert.Throws<ArgumentException>(() => Claim.Create("a", "USDT", "tron", MatchMode.ExactAmount, LockScope.Asset, 0m));
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);

    private static SlotCandidate[] SevenAccounts() =>
    [
        new() { AccountKey = "binance:1", AccountRef = "a1", Priority = 0, NetworkScopeAllowed = true },
        new() { AccountKey = "binance:2", AccountRef = "a2", Priority = 1, NetworkScopeAllowed = true },
        new() { AccountKey = "bybit:1", AccountRef = "a3", Priority = 2 },
        new() { AccountKey = "okx:1", AccountRef = "a4", Priority = 3 },
        new() { AccountKey = "kucoin:1", AccountRef = "a5", Priority = 4 },
        new() { AccountKey = "bitget:1", AccountRef = "a6", Priority = 5 },
        new() { AccountKey = "gate:1", AccountRef = "a7", Priority = 6 },
    ];

    [Fact]
    public void Invoices_take_the_accounts_in_the_merchants_order()
    {
        var active = new List<Claim>();
        var taken = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            var choice = SlotAllocator.PickReserved(SevenAccounts(), "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority);
            Assert.NotNull(choice);
            active.Add(choice.Claim);
            taken.Add(choice.Candidate.AccountRef);
        }
        Assert.Equal(["a1", "a2", "a3", "a4", "a5", "a6", "a7"], taken);
        // Every account is busy for USDT now...
        Assert.Null(SlotAllocator.PickReserved(SevenAccounts(), "USDT", "bsc", LockScope.Asset, active, SlotOrder.Priority));
        // ...but another asset starts again at the first account.
        Assert.Equal("a1", SlotAllocator.PickReserved(SevenAccounts(), "USDC", "ethereum", LockScope.Asset, active, SlotOrder.Priority)!.Candidate.AccountRef);
    }

    [Fact]
    public void A_freed_account_is_taken_again_first_in_priority_order()
    {
        var active = new List<Claim> { Reserved("binance:2", "USDT", "tron") };
        var choice = SlotAllocator.PickReserved(SevenAccounts(), "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority);
        Assert.Equal("a1", choice!.Candidate.AccountRef);
    }

    [Fact]
    public void Rotation_takes_the_account_that_rested_longest()
    {
        var candidates = SevenAccounts();
        candidates[0] = candidates[0] with { LastUsed = T0.AddMinutes(-1) };
        candidates[1] = candidates[1] with { LastUsed = T0.AddMinutes(-30) };
        for (var i = 2; i < candidates.Length; i++)
            candidates[i] = candidates[i] with { LastUsed = T0.AddMinutes(-5 - i) };
        var choice = SlotAllocator.PickReserved(candidates, "USDT", "tron", LockScope.Asset, [], SlotOrder.Rotate);
        Assert.Equal("a2", choice!.Candidate.AccountRef);
        // An account that was never used comes before all of them.
        candidates[6] = candidates[6] with { LastUsed = null };
        Assert.Equal("a7", SlotAllocator.PickReserved(candidates, "USDT", "tron", LockScope.Asset, [], SlotOrder.Rotate)!.Candidate.AccountRef);
    }

    [Fact]
    public void A_network_lock_is_only_used_where_the_exchange_names_the_network()
    {
        var active = new List<Claim>();
        var first = SlotAllocator.PickReserved(SevenAccounts(), "USDT", "tron", LockScope.Network, active, SlotOrder.Priority)!;
        Assert.Equal("tron", first.Claim.NetworkId);
        active.Add(first.Claim);
        // Same account, other network: still free.
        var second = SlotAllocator.PickReserved(SevenAccounts(), "USDT", "bsc", LockScope.Network, active, SlotOrder.Priority)!;
        Assert.Equal("a1", second.Candidate.AccountRef);
        active.Add(second.Claim);
        // Same network again: the second Binance account, then Bybit with a lock on the whole asset.
        var third = SlotAllocator.PickReserved(SevenAccounts(), "USDT", "tron", LockScope.Network, active, SlotOrder.Priority)!;
        Assert.Equal("a2", third.Candidate.AccountRef);
        active.Add(third.Claim);
        active.Add(Reserved("binance:2", "USDT", "bsc", LockScope.Network));
        var fourth = SlotAllocator.PickReserved(SevenAccounts(), "USDT", "tron", LockScope.Network, active, SlotOrder.Priority)!;
        Assert.Equal("a3", fourth.Candidate.AccountRef);
        Assert.Null(fourth.Claim.NetworkId);
    }

    [Fact]
    public void Exact_mode_uses_the_plain_amount_on_every_account_before_adding_a_step()
    {
        var two = SevenAccounts().Take(2).ToArray();
        var active = new List<Claim>();
        decimal Amount(int slot) => 20.00m + slot * 0.01m;

        var picks = new List<(string, decimal)>();
        for (var i = 0; i < 5; i++)
        {
            var c = SlotAllocator.PickExact(two, "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority, Amount, 3)!;
            active.Add(c.Claim);
            picks.Add((c.Candidate.AccountRef, c.Claim.Amount!.Value));
        }
        Assert.Equal([("a1", 20.00m), ("a2", 20.00m), ("a1", 20.01m), ("a2", 20.01m), ("a1", 20.02m)], picks);
        active.Add(SlotAllocator.PickExact(two, "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority, Amount, 3)!.Claim);
        Assert.Null(SlotAllocator.PickExact(two, "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority, Amount, 3));
    }

    [Fact]
    public void Exact_mode_stays_away_from_a_reserved_account()
    {
        var two = SevenAccounts().Take(2).ToArray();
        var active = new List<Claim> { Reserved("binance:1", "USDT", "bsc") };
        var c = SlotAllocator.PickExact(two, "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority, s => 5m + s, 2)!;
        Assert.Equal("a2", c.Candidate.AccountRef);
        Assert.Equal(0, c.AmountSlot);
    }

    [Fact]
    public void Units()
    {
        Assert.Equal(0.01m, SlotAllocator.Unit(2));
        Assert.Equal(1m, SlotAllocator.Unit(0));
        Assert.Equal(0.0000001m, SlotAllocator.Unit(7));
    }
}
