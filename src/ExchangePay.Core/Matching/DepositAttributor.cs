using ExchangePay.Core.Reservations;

namespace ExchangePay.Core.Matching;

/// <summary>What is known about a deposit when it is first read from an exchange.</summary>
public sealed record DepositFacts
{
    public required string AccountKey { get; init; }
    public required string Asset { get; init; }
    /// <summary>Canonical network id. Null when the exchange does not report it.</summary>
    public string? NetworkId { get; init; }
    public required decimal Amount { get; init; }
    /// <summary>The exchange's own time for the deposit.</summary>
    public required DateTimeOffset Timestamp { get; init; }
    /// <summary>When this server first read the deposit.</summary>
    public required DateTimeOffset FirstSeen { get; init; }
}

/// <summary>A reservation as the attributor needs to see it.</summary>
public sealed record ReservationFacts
{
    public required string Id { get; init; }
    public required Claim Claim { get; init; }
    public required MatchMode Mode { get; init; }
    public required DateTimeOffset From { get; init; }
    /// <summary>Null while the reservation still holds its claim.</summary>
    public DateTimeOffset? ReleasedAt { get; init; }
    /// <summary>Until when a payment that comes after the release is still credited to the invoice.</summary>
    public required DateTimeOffset LateUntil { get; init; }
    /// <summary>The store's payment tolerance in percent. Only used in exact-amount mode.</summary>
    public decimal TolerancePercent { get; init; }
}

public enum AttributionKind
{
    /// <summary>The deposit belongs to a reservation that held the claim when it arrived.</summary>
    Matched,
    /// <summary>Nobody held the claim; the deposit goes to the invoice that held it last.</summary>
    Late,
    /// <summary>More than one invoice could be meant. A person has to decide.</summary>
    Ambiguous,
    /// <summary>No invoice fits.</summary>
    Unmatched
}

public sealed record Attribution(AttributionKind Kind, string? ReservationId, string Reason)
{
    public bool HasOwner => ReservationId is not null;
}

/// <summary>
/// Decides which invoice a deposit belongs to. Pure and deterministic: the same facts always give the same
/// answer, and when the facts do not single out one invoice the answer is "ask a person", never a guess.
/// </summary>
public static class DepositAttributor
{
    /// <summary>How far the exchange's clock and this server's clock are allowed to disagree.</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

    public static Attribution Attribute(DepositFacts deposit, IEnumerable<ReservationFacts> reservations)
    {
        ArgumentNullException.ThrowIfNull(deposit);
        ArgumentNullException.ThrowIfNull(reservations);
        if (deposit.Amount <= 0)
            return new Attribution(AttributionKind.Unmatched, null, "The exchange reports no amount for this deposit.");

        var bucket = reservations
            .Where(r => string.Equals(r.Claim.AccountKey, deposit.AccountKey, StringComparison.Ordinal) &&
                        string.Equals(r.Claim.Asset, deposit.Asset, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (bucket.Length == 0)
            return new Attribution(AttributionKind.Unmatched, null, "No invoice that is open or still watched has used this account for this asset.");

        // 1. Reservations that held their claim when the deposit arrived. The exchange's own time decides
        //    first; the clock tolerance only matters when that leaves nobody.
        var strict = bucket.Where(r => HeldAt(r, deposit, TimeSpan.Zero)).ToArray();
        var holders = strict.Length > 0 ? strict : bucket.Where(r => HeldAt(r, deposit, ClockSkew)).ToArray();
        if (Decide(deposit, holders, late: false) is { } current)
            return current;

        // 2. Nobody held it: the invoice that held the claim last, as long as BTCPay still watches that
        //    invoice. When it no longer does, an older invoice is not credited in its place.
        var effective = Effective(deposit);
        var earlier = bucket
            .Where(r => r.ReleasedAt is { } released && released <= effective && !holders.Contains(r))
            .ToArray();
        var last = MostRecent(deposit, earlier);
        if (last.Length > 0 && last.All(r => effective > r.LateUntil))
            return new Attribution(AttributionKind.Unmatched, null, "The invoice that held this address last is no longer watched.");
        if (Decide(deposit, last.Where(r => effective <= r.LateUntil).ToArray(), late: true) is { } late)
            return late;

        return new Attribution(AttributionKind.Unmatched, null, "No open or recent invoice fits this deposit.");
    }

    /// <summary>The earlier of the exchange's time and the time this server first saw the deposit.</summary>
    public static DateTimeOffset Effective(DepositFacts deposit) =>
        deposit.Timestamp < deposit.FirstSeen ? deposit.Timestamp : deposit.FirstSeen;

    private static bool HeldAt(ReservationFacts r, DepositFacts d, TimeSpan skew)
    {
        // A deposit this server already knew before the reservation began cannot be meant for it.
        if (d.FirstSeen < r.From || d.Timestamp < r.From - skew)
            return false;
        return r.ReleasedAt is not { } released || Effective(d) < released;
    }

    /// <summary>
    /// Of the earlier holders only the latest one per claim can be meant: whoever held the address last.
    /// </summary>
    private static ReservationFacts[] MostRecent(DepositFacts d, ReservationFacts[] earlier)
    {
        var fitting = earlier.Where(r => Fit(r, d) != FitKind.None).ToArray();
        if (fitting.Length <= 1)
            return fitting;
        var latest = fitting.Max(r => r.ReleasedAt!.Value);
        // Reservations of one invoice on several networks end together; keep them all and let Decide judge.
        return fitting.Where(r => r.ReleasedAt!.Value == latest).ToArray();
    }

    private enum FitKind { None, Near, Possible, Definite }

    private static FitKind Fit(ReservationFacts r, DepositFacts d)
    {
        var networkKnown = r.Claim.NetworkId is null ||
                           string.Equals(r.Claim.NetworkId, d.NetworkId, StringComparison.Ordinal);
        // A deposit without a network may still belong to a reservation that is locked to one network.
        var networkPossible = networkKnown || d.NetworkId is null;
        if (!networkPossible)
            return FitKind.None;
        if (r.Mode == MatchMode.ReservedAddress || r.Claim.Amount is not { } amount)
            return networkKnown ? FitKind.Definite : FitKind.Possible;
        if (d.Amount == amount)
            return networkKnown ? FitKind.Definite : FitKind.Possible;
        // Slightly short of the amount, inside the store's tolerance.
        if (r.TolerancePercent > 0 && d.Amount < amount && d.Amount >= amount * (1m - r.TolerancePercent / 100m))
            return FitKind.Near;
        return FitKind.None;
    }

    private static Attribution? Decide(DepositFacts d, ReservationFacts[] candidates, bool late)
    {
        if (candidates.Length == 0)
            return null;
        var kind = late ? AttributionKind.Late : AttributionKind.Matched;
        var fits = candidates.Select(r => (Reservation: r, Fit: Fit(r, d))).Where(x => x.Fit != FitKind.None).ToArray();
        foreach (var level in new[] { FitKind.Definite, FitKind.Possible, FitKind.Near })
        {
            var atLevel = fits.Where(x => x.Fit == level).Select(x => x.Reservation).ToArray();
            if (atLevel.Length == 0)
                continue;
            if (atLevel.Length > 1)
                return new Attribution(AttributionKind.Ambiguous, null, level switch
                {
                    FitKind.Possible => "The exchange did not report the network and more than one invoice is waiting on this account.",
                    FitKind.Near => "The amount is close to more than one open invoice.",
                    _ => "More than one invoice claims this deposit."
                });
            return new Attribution(kind, atLevel[0].Id, level switch
            {
                FitKind.Possible => "The exchange did not report the network; only one invoice was waiting on this account.",
                FitKind.Near => "The amount is within the store's payment tolerance of the only invoice it can belong to.",
                _ => late
                    ? "The address was not held by any invoice; credited to the invoice that held it last."
                    : atLevel[0].Mode == MatchMode.ExactAmount ? "The amount matches the invoice." : "The address was held by the invoice."
            });
        }
        return null;
    }
}
