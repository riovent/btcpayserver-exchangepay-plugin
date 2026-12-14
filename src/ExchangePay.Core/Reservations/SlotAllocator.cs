namespace ExchangePay.Core.Reservations;

/// <summary>An exchange account that could take the payment.</summary>
public sealed record SlotCandidate
{
    public required string AccountKey { get; init; }
    /// <summary>The caller's own id of the account.</summary>
    public required string AccountRef { get; init; }
    /// <summary>True when the exchange names the network of every deposit, so a lock per network is safe.</summary>
    public bool NetworkScopeAllowed { get; init; }
    /// <summary>Lower comes first.</summary>
    public int Priority { get; init; }
    /// <summary>When the account last held a reservation for this asset. Null when it never did.</summary>
    public DateTimeOffset? LastUsed { get; init; }
}

/// <summary>Which free account gets the next invoice.</summary>
public enum SlotOrder
{
    /// <summary>
    /// The first free account in the merchant's own order: the first invoice goes to the first account,
    /// an invoice that comes while it is busy goes to the second, and so on.
    /// </summary>
    Priority = 0,

    /// <summary>
    /// The account that has been idle the longest. Spreads invoices over all accounts and leaves the
    /// longest possible pause before an address is used again.
    /// </summary>
    Rotate = 1
}

public sealed record SlotChoice(SlotCandidate Candidate, Claim Claim, int AmountSlot);

/// <summary>Chooses the account, and in exact-amount mode the amount, for a new reservation. Pure.</summary>
public static class SlotAllocator
{
    public static IReadOnlyList<SlotCandidate> Order(IEnumerable<SlotCandidate> candidates, SlotOrder order)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        return order switch
        {
            SlotOrder.Rotate => candidates
                .OrderBy(c => c.LastUsed ?? DateTimeOffset.MinValue)
                .ThenBy(c => c.Priority)
                .ThenBy(c => c.AccountRef, StringComparer.Ordinal)
                .ToArray(),
            _ => candidates
                .OrderBy(c => c.Priority)
                .ThenBy(c => c.LastUsed ?? DateTimeOffset.MinValue)
                .ThenBy(c => c.AccountRef, StringComparer.Ordinal)
                .ToArray()
        };
    }

    /// <summary>The lock an account really gets: per network only where the exchange makes that safe.</summary>
    public static LockScope EffectiveScope(SlotCandidate candidate, LockScope wanted) =>
        wanted == LockScope.Network && candidate.NetworkScopeAllowed ? LockScope.Network : LockScope.Asset;

    /// <summary>Reserved-address mode: the first account nobody else holds for this asset (or asset and network).</summary>
    public static SlotChoice? PickReserved(
        IEnumerable<SlotCandidate> candidates, string asset, string networkId, LockScope wanted,
        IReadOnlyCollection<Claim> active, SlotOrder order)
    {
        ArgumentNullException.ThrowIfNull(active);
        foreach (var candidate in Order(candidates, order))
        {
            var claim = Claim.Create(candidate.AccountKey, asset, networkId, MatchMode.ReservedAddress,
                EffectiveScope(candidate, wanted), null);
            if (!active.Any(claim.Overlaps))
                return new SlotChoice(candidate, claim, 0);
        }
        return null;
    }

    /// <summary>
    /// Exact-amount mode: the plain amount on any account first, then the amount plus one step on any
    /// account, and so on. A customer pays the extra only when every account is busy at the plain amount.
    /// </summary>
    /// <param name="amountForSlot">What the customer would be asked to pay for slot 0, 1, 2...</param>
    public static SlotChoice? PickExact(
        IEnumerable<SlotCandidate> candidates, string asset, string networkId, LockScope wanted,
        IReadOnlyCollection<Claim> active, SlotOrder order, Func<int, decimal> amountForSlot, int maxSlots)
    {
        ArgumentNullException.ThrowIfNull(active);
        ArgumentNullException.ThrowIfNull(amountForSlot);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSlots, 1);
        var ordered = Order(candidates, order);
        if (ordered.Count == 0)
            return null;
        for (var slot = 0; slot < maxSlots; slot++)
        {
            var amount = amountForSlot(slot);
            if (amount <= 0)
                continue;
            foreach (var candidate in ordered)
            {
                var claim = Claim.Create(candidate.AccountKey, asset, networkId, MatchMode.ExactAmount,
                    EffectiveScope(candidate, wanted), amount);
                if (!active.Any(claim.Overlaps))
                    return new SlotChoice(candidate, claim, slot);
            }
        }
        return null;
    }

    /// <summary>The smallest unit for a number of decimals, for example 0.01 for 2.</summary>
    public static decimal Unit(int decimals)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 18);
        var unit = 1m;
        for (var i = 0; i < decimals; i++)
            unit /= 10m;
        return unit;
    }
}
