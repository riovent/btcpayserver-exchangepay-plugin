using ExchangePay.Core.Reservations;

namespace ExchangePay.Core.Tests;

/// <summary>
/// An account can have rules of its own for what one invoice holds on it and for how many amounts are kept
/// apart on it. The allocator takes the account's rule before the one given for all accounts, and still
/// never locks per network where the exchange does not make that safe.
/// </summary>
public class SlotRulesPerAccountTests
{
    private static SlotCandidate Account(string key, string id, int priority, bool namesNetwork = true, LockScope? scope = null, int? slots = null) =>
        new() { AccountKey = key, AccountRef = id, Priority = priority, NetworkScopeAllowed = namesNetwork, Scope = scope, MaxAmountSlots = slots };

    [Theory]
    // The rule for all accounts, where the account has none.
    [InlineData(null, LockScope.Asset, true, LockScope.Asset)]
    [InlineData(null, LockScope.Network, true, LockScope.Network)]
    [InlineData(null, LockScope.Network, false, LockScope.Asset)]
    // The account's own rule comes first, in both directions.
    [InlineData(LockScope.Network, LockScope.Asset, true, LockScope.Network)]
    [InlineData(LockScope.Asset, LockScope.Network, true, LockScope.Asset)]
    [InlineData(LockScope.Network, LockScope.Network, true, LockScope.Network)]
    [InlineData(LockScope.Asset, LockScope.Asset, true, LockScope.Asset)]
    // And is held to the same condition: per network only where the exchange names the network.
    [InlineData(LockScope.Network, LockScope.Asset, false, LockScope.Asset)]
    [InlineData(LockScope.Network, LockScope.Network, false, LockScope.Asset)]
    [InlineData(LockScope.Asset, LockScope.Network, false, LockScope.Asset)]
    public void The_lock_an_account_gets_is_its_own_rule_before_the_one_for_all_and_per_network_only_where_that_is_safe(
        LockScope? own, LockScope forAll, bool namesNetwork, LockScope expected)
    {
        Assert.Equal(expected, SlotAllocator.EffectiveScope(Account("binance:1", "a1", 0, namesNetwork, own), forAll));
    }

    [Theory]
    [InlineData(null, 50, 50)]
    [InlineData(3, 50, 3)]
    [InlineData(80, 50, 80)]
    [InlineData(1, 50, 1)]
    // A number below one is not a number of amounts: the account still takes the plain amount.
    [InlineData(0, 50, 1)]
    [InlineData(-4, 50, 1)]
    public void The_number_of_amounts_kept_apart_on_an_account_is_its_own_before_the_one_for_all(int? own, int forAll, int expected)
    {
        Assert.Equal(expected, SlotAllocator.EffectiveMaxSlots(Account("binance:1", "a1", 0, slots: own), forAll));
    }

    [Fact]
    public void An_account_with_a_rule_per_network_takes_a_second_invoice_on_another_network_while_its_neighbour_does_not()
    {
        // The store locks the whole asset; the second account has its own rule.
        SlotCandidate[] accounts = [Account("binance:1", "a1", 0), Account("binance:2", "a2", 1, scope: LockScope.Network)];
        var active = new List<Claim>();

        var first = SlotAllocator.PickReserved(accounts, "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority)!;
        Assert.Equal("a1", first.Candidate.AccountRef);
        Assert.Null(first.Claim.NetworkId);
        active.Add(first.Claim);

        var second = SlotAllocator.PickReserved(accounts, "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority)!;
        Assert.Equal("a2", second.Candidate.AccountRef);
        Assert.Equal("tron", second.Claim.NetworkId);
        active.Add(second.Claim);

        // The first account is held for the asset on every network; the second only for Tron.
        var third = SlotAllocator.PickReserved(accounts, "USDT", "bsc", LockScope.Asset, active, SlotOrder.Priority)!;
        Assert.Equal("a2", third.Candidate.AccountRef);
        Assert.Equal("bsc", third.Claim.NetworkId);
        active.Add(third.Claim);

        Assert.Null(SlotAllocator.PickReserved(accounts, "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority));
        Assert.Null(SlotAllocator.PickReserved(accounts, "USDT", "bsc", LockScope.Asset, active, SlotOrder.Priority));
    }

    [Fact]
    public void An_account_that_holds_the_whole_asset_by_its_own_rule_is_not_shared_though_the_store_locks_per_network()
    {
        SlotCandidate[] accounts = [Account("binance:1", "a1", 0, scope: LockScope.Asset), Account("binance:2", "a2", 1)];
        var active = new List<Claim>();

        var first = SlotAllocator.PickReserved(accounts, "USDT", "tron", LockScope.Network, active, SlotOrder.Priority)!;
        Assert.Equal("a1", first.Candidate.AccountRef);
        Assert.Null(first.Claim.NetworkId);
        active.Add(first.Claim);

        // Another network: the first account would be free under the store's rule, but not under its own.
        var second = SlotAllocator.PickReserved(accounts, "USDT", "bsc", LockScope.Network, active, SlotOrder.Priority)!;
        Assert.Equal("a2", second.Candidate.AccountRef);
        Assert.Equal("bsc", second.Claim.NetworkId);
    }

    [Fact]
    public void An_account_is_never_asked_for_a_step_beyond_its_own_number_of_amounts()
    {
        // One amount on the first account, three on the second; the number for all would be two.
        SlotCandidate[] accounts = [Account("binance:1", "a1", 0, slots: 1), Account("binance:2", "a2", 1, slots: 3)];
        var active = new List<Claim>();
        decimal Amount(int slot) => 20.00m + slot * 0.01m;

        var picks = new List<(string, decimal, int)>();
        while (SlotAllocator.PickExact(accounts, "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority, Amount, 2) is { } choice)
        {
            active.Add(choice.Claim);
            picks.Add((choice.Candidate.AccountRef, choice.Claim.Amount!.Value, choice.AmountSlot));
            Assert.True(picks.Count <= 10, "The allocator never runs out of amounts.");
        }

        Assert.Equal([("a1", 20.00m, 0), ("a2", 20.00m, 0), ("a2", 20.01m, 1), ("a2", 20.02m, 2)], picks);
    }

    [Fact]
    public void The_number_for_all_holds_for_the_accounts_without_one_of_their_own()
    {
        SlotCandidate[] accounts = [Account("binance:1", "a1", 0), Account("binance:2", "a2", 1, slots: 1)];
        var active = new List<Claim>();
        decimal Amount(int slot) => 5m + slot;

        var picks = new List<(string, int)>();
        while (SlotAllocator.PickExact(accounts, "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority, Amount, 3) is { } choice)
        {
            active.Add(choice.Claim);
            picks.Add((choice.Candidate.AccountRef, choice.AmountSlot));
            Assert.True(picks.Count <= 10, "The allocator never runs out of amounts.");
        }

        Assert.Equal([("a1", 0), ("a2", 0), ("a1", 1), ("a1", 2)], picks);
    }

    [Fact]
    public void An_account_with_more_amounts_of_its_own_than_the_number_for_all_is_asked_for_all_of_them()
    {
        SlotCandidate[] accounts = [Account("binance:1", "a1", 0, slots: 4)];
        var active = new List<Claim>();
        var taken = 0;
        while (SlotAllocator.PickExact(accounts, "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority, slot => 1m + slot, 1) is { } choice)
        {
            active.Add(choice.Claim);
            Assert.Equal(taken, choice.AmountSlot);
            taken++;
            Assert.True(taken <= 10, "The allocator never runs out of amounts.");
        }
        Assert.Equal(4, taken);
    }

    [Fact]
    public void In_exact_mode_an_account_s_own_rule_per_network_keeps_the_same_amount_apart_by_network()
    {
        SlotCandidate[] accounts = [Account("binance:1", "a1", 0, scope: LockScope.Network, slots: 1)];
        var active = new List<Claim>();

        var tron = SlotAllocator.PickExact(accounts, "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority, _ => 20m, 1)!;
        Assert.Equal("tron", tron.Claim.NetworkId);
        active.Add(tron.Claim);
        // The same amount on another network is another claim; on the same network it is taken.
        var bsc = SlotAllocator.PickExact(accounts, "USDT", "bsc", LockScope.Asset, active, SlotOrder.Priority, _ => 20m, 1)!;
        Assert.Equal("bsc", bsc.Claim.NetworkId);
        active.Add(bsc.Claim);
        Assert.Null(SlotAllocator.PickExact(accounts, "USDT", "tron", LockScope.Asset, active, SlotOrder.Priority, _ => 20m, 1));
    }

    [Fact]
    public void The_rules_of_the_accounts_do_not_change_the_order_the_accounts_are_taken_in()
    {
        SlotCandidate[] accounts =
        [
            Account("binance:1", "a1", 2, scope: LockScope.Network, slots: 9),
            Account("binance:2", "a2", 0, slots: 1),
            Account("binance:3", "a3", 1, scope: LockScope.Asset)
        ];
        Assert.Equal(["a2", "a3", "a1"], SlotAllocator.Order(accounts, SlotOrder.Priority).Select(c => c.AccountRef));
        Assert.Equal("a2", SlotAllocator.PickReserved(accounts, "USDT", "tron", LockScope.Asset, [], SlotOrder.Priority)!.Candidate.AccountRef);
    }
}
