using System.Collections.Concurrent;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// What one look at an exchange account found for its payouts: what the ledger claimed there at the time
/// it gives, and what the exchange then said is available, for every asset that was asked about. Where the
/// exchange was not read, <see cref="Failure"/> says why and the figures are empty.
/// </summary>
internal sealed record PayoutBalances(DateTimeOffset Before, IReadOnlySet<string> Assets,
    IReadOnlyDictionary<string, decimal> Claimed, IReadOnlyDictionary<string, decimal> Available, PayoutPlanResult? Failure);

/// <summary>
/// What one page, or one press on it, reads at the exchanges for its payouts. Each paying account is asked
/// once for its networks and once for its balances, however many payouts the page has: every plan of the
/// page is made from those answers, the one that says an account could not be read included. A reading of
/// balances holds for as long as no request has left the account since it was taken;
/// <see cref="PayoutPlanner"/> looks, and takes it anew when one has.
/// </summary>
public sealed class PayoutReads
{
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _networks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<PayoutBalances>>> _balances = new(StringComparer.Ordinal);
    private readonly HashSet<string> _assets = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="assets">The assets of the page's payouts, where they are known before the first plan.</param>
    /// <param name="patience">See <see cref="Patience"/>.</param>
    public PayoutReads(IEnumerable<string>? assets = null, TimeSpan? patience = null)
    {
        foreach (var asset in assets ?? [])
            _assets.Add(asset);
        Patience = patience;
    }

    /// <summary>
    /// How long one exchange account is waited for. An account that has not answered by then counts as not
    /// read, and the page goes on with the others. Null: for as long as whoever asks waits.
    /// </summary>
    public TimeSpan? Patience { get; }

    /// <summary>
    /// What reading the account's networks again came to: null when they were read, otherwise what went
    /// wrong. The first plan of the page that asks starts the read; the others get its answer.
    /// </summary>
    internal Task<string?> NetworksAsync(string accountId, Func<Task<string?>> read) =>
        _networks.GetOrAdd(accountId, _ => new Lazy<Task<string?>>(() => PatientlyAsync(read))).Value;

    private async Task<string?> PatientlyAsync(Func<Task<string?>> read)
    {
        if (Patience is not { } patience)
            return await read();
        try
        {
            return await read().WaitAsync(patience);
        }
        catch (TimeoutException)
        {
            return ErrorText.Describe(new OperationCanceledException());
        }
    }

    /// <summary>
    /// The account's reading for <paramref name="asset"/>, and whether it was kept from an earlier plan of
    /// the page. An account is read for every asset the page has named so far; a reading that does not cover
    /// the asset is taken anew, for all of them.
    /// </summary>
    internal async Task<(PayoutBalances Reading, bool Kept)> BalancesAsync(string accountId, string asset,
        Func<IReadOnlyCollection<string>, Task<PayoutBalances>> read)
    {
        IReadOnlyCollection<string> assets;
        lock (_assets)
        {
            _assets.Add(asset);
            assets = [.. _assets];
        }
        while (true)
        {
            var kept = true;
            var reading = await _balances.GetOrAdd(accountId, _ => new Lazy<Task<PayoutBalances>>(() =>
            {
                kept = false;
                return read(assets);
            })).Value;
            if (reading.Assets.Contains(asset))
                return (reading, kept);
            Forget(accountId, reading);
        }
    }

    /// <summary>The reading holds no longer: the next plan that needs the account reads it again.</summary>
    internal void Forget(string accountId, PayoutBalances reading)
    {
        if (_balances.TryGetValue(accountId, out var held) && held.IsValueCreated && held.Value.IsCompletedSuccessfully &&
            ReferenceEquals(held.Value.Result, reading))
            _balances.TryRemove(new KeyValuePair<string, Lazy<Task<PayoutBalances>>>(accountId, held));
    }
}
