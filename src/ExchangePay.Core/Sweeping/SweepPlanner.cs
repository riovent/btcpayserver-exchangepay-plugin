namespace ExchangePay.Core.Sweeping;

/// <summary>One way to move an asset from an account to the main account.</summary>
/// <param name="Source">The network as the sending account knows it (withdrawal fee, minimum, precision).</param>
/// <param name="Destination">The same network as the main account knows it (deposit minimum).</param>
public sealed record SweepRoute(AssetNetwork Source, AssetNetwork Destination)
{
    public decimal Fee => Source.WithdrawFee ?? 0m;
}

/// <summary>The merchant's limits for sweeping one asset.</summary>
public sealed record SweepPolicy
{
    /// <summary>Sweep only when at least this much can be sent.</summary>
    public decimal MinAmount { get; init; }
    /// <summary>Always leave this much on the account.</summary>
    public decimal KeepAmount { get; init; }
    /// <summary>Skip the sweep while the network fee is more than this share of the amount, in percent.</summary>
    public decimal MaxFeePercent { get; init; } = 1m;
}

/// <summary>Which limit kept a sweep from being planned.</summary>
public enum SweepRefusal
{
    None,
    /// <summary>The limits themselves are wrong, or no route was given.</summary>
    Other,
    /// <summary>The fee takes all that is there.</summary>
    NothingLeft,
    /// <summary>Less than the merchant's own minimum.</summary>
    BelowMinimum,
    /// <summary>Less than the exchange withdraws on the network.</summary>
    BelowWithdrawMinimum,
    /// <summary>Less than the main account credits on the network.</summary>
    BelowDepositMinimum,
    /// <summary>The fee is a larger share of the amount than the merchant allows.</summary>
    FeeShare
}

public sealed record SweepDecision(bool ShouldSweep, decimal Amount, SweepRoute? Route, string Reason)
{
    /// <summary>The limit that refused the last route that was tried. None when a sweep is planned.</summary>
    public SweepRefusal Refusal { get; init; }

    public static SweepDecision Skip(string reason, SweepRefusal refusal = SweepRefusal.Other) => new(false, 0m, null, reason) { Refusal = refusal };
}

/// <summary>Chooses the cheapest route and the amount of a sweep. Pure, so every limit can be tested.</summary>
public static class SweepPlanner
{
    /// <summary>
    /// Every network both accounts can use for the asset, cheapest first. A network without a known fee is
    /// left out: a sweep must never be sent without knowing what it costs.
    /// </summary>
    /// <param name="sameExchange">
    /// True when both accounts are on the same exchange. Networks the catalog does not know can then be
    /// matched by the exchange's own code.
    /// </param>
    public static IReadOnlyList<SweepRoute> Routes(string asset, IEnumerable<AssetNetwork> source, IEnumerable<AssetNetwork> destination, bool sameExchange)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        var targets = destination
            .Where(n => n.DepositEnabled && string.Equals(n.Asset, asset, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return source
            .Where(n => n.WithdrawEnabled && n.WithdrawFee is >= 0 && string.Equals(n.Asset, asset, StringComparison.OrdinalIgnoreCase))
            .Select(s => (Source: s, Target: targets.FirstOrDefault(t =>
                string.Equals(t.NetworkId, s.NetworkId, StringComparison.Ordinal) &&
                (sameExchange || !Catalog.NetworkCatalog.IsFallback(s.NetworkId)))))
            .Where(x => x.Target is not null)
            .Select(x => new SweepRoute(x.Source, x.Target!))
            .OrderBy(r => r.Fee)
            .ThenBy(r => r.Source.NetworkId, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// The amount to send over the cheapest route that passes every limit. Room for the fee is always left
    /// on the account, because exchanges differ on whether the fee comes on top of the amount or out of it.
    /// </summary>
    public static SweepDecision Plan(SweepPolicy policy, decimal available, IReadOnlyList<SweepRoute> routes)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(routes);
        if (policy.MinAmount < 0 || policy.KeepAmount < 0 || policy.MaxFeePercent < 0)
            return SweepDecision.Skip("The sweep limits can't be negative.");
        if (routes.Count == 0)
            return SweepDecision.Skip("The two accounts share no network with a known withdrawal fee for this asset.");
        string? lastReason = null;
        var last = SweepRefusal.Other;
        foreach (var route in routes)
        {
            var amount = available - policy.KeepAmount - route.Fee;
            // One withdrawal takes no more than the exchange sends in one: the rest stays for the next.
            if (route.Source.WithdrawMax is > 0 and var most && amount > most)
                amount = most;
            amount = RoundDown(amount, route.Source.WithdrawPrecision ?? 8);
            if (amount <= 0)
            {
                lastReason = Invariant($"Nothing is left to send after the amount to keep and the fee of {route.Fee}.");
                last = SweepRefusal.NothingLeft;
                continue;
            }
            if (amount < policy.MinAmount)
            {
                lastReason = Invariant($"{amount} is below the sweep minimum of {policy.MinAmount}.");
                last = SweepRefusal.BelowMinimum;
                continue;
            }
            if (route.Source.WithdrawMin is { } min && amount < min)
            {
                lastReason = Invariant($"{amount} is below the exchange's withdrawal minimum of {min} on {route.Source.Chain}.");
                last = SweepRefusal.BelowWithdrawMinimum;
                continue;
            }
            // The fee may come out of the amount, so what arrives can be the amount minus the fee.
            if (route.Destination.MinDeposit is { } minDeposit && amount - route.Fee < minDeposit)
            {
                lastReason = Invariant($"What would arrive is below the main account's deposit minimum of {minDeposit} on {route.Destination.Chain}.");
                last = SweepRefusal.BelowDepositMinimum;
                continue;
            }
            if (route.Fee > 0 && route.Fee > amount * policy.MaxFeePercent / 100m)
            {
                lastReason = Invariant($"The fee of {route.Fee} on {route.Source.Chain} is more than {policy.MaxFeePercent}% of {amount}.");
                last = SweepRefusal.FeeShare;
                continue;
            }
            return new SweepDecision(true, amount, route, Invariant($"Send {amount} over {route.Source.Chain}, fee {route.Fee}."));
        }
        return SweepDecision.Skip(lastReason ?? "No route passes the limits.", last);
    }

    /// <summary>
    /// A sentence with its numbers written with a point, whatever the language of the server: the
    /// sentence is stored and shown beside others that are written that way.
    /// </summary>
    private static string Invariant(FormattableString sentence) => FormattableString.Invariant(sentence);

    public static decimal RoundDown(decimal value, int decimals)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        var factor = 1m;
        for (var i = 0; i < Math.Min(decimals, 18); i++)
            factor *= 10m;
        return Math.Floor(value * factor) / factor;
    }
}
