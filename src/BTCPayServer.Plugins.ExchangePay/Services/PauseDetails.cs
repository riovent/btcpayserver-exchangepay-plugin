using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// Whose the detail of a pause is. A pause of an exchange account stops every store that connected the
/// account. Where a run or a payout's withdrawal raised it, the detail names that row and its figures, and
/// they are one store's. Another store learns that the account is paused and why, and can lift the pause;
/// it is not told which row of a stranger's it was or what that row was about to move.
/// </summary>
internal static class PauseDetails
{
    /// <summary>The name a detail gives the run that raised its pause under.</summary>
    public const string Run = "runId";
    /// <summary>The name a detail gives the payout's withdrawal that raised its pause under.</summary>
    public const string PayoutWithdrawal = "payoutWithdrawalId";

    /// <summary>
    /// The ids of those pauses whose detail names a row that is not this store's. A row that is gone counts
    /// as a stranger's: nothing says whose it was.
    /// </summary>
    public static async Task<HashSet<string>> OfOtherStoresAsync(ExchangePayDbContext db, string storeId,
        IReadOnlyCollection<SettlementPauseData> pauses, CancellationToken cancellationToken)
    {
        var naming = pauses.Where(p => SettlementPauseData.AccountKeyOf(p.Scope) is not null)
            .Select(p => (p.Id, Run: Named(p.Detail, Run), Payout: Named(p.Detail, PayoutWithdrawal)))
            .Where(p => p.Run is not null || p.Payout is not null)
            .ToList();
        if (naming.Count == 0)
            return [];
        var runs = naming.Select(p => p.Run).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var payouts = naming.Select(p => p.Payout).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var ownRuns = runs.Count == 0
            ? []
            : await db.SettlementRuns.AsNoTracking().Where(r => r.StoreId == storeId && runs.Contains(r.Id)).Select(r => r.Id).ToListAsync(cancellationToken);
        var ownPayouts = payouts.Count == 0
            ? []
            : await db.PayoutWithdrawals.AsNoTracking().Where(w => w.StoreId == storeId && payouts.Contains(w.Id)).Select(w => w.Id).ToListAsync(cancellationToken);
        return naming
            .Where(p => !(p.Run is not null && ownRuns.Contains(p.Run, StringComparer.Ordinal)) &&
                        !(p.Payout is not null && ownPayouts.Contains(p.Payout, StringComparer.Ordinal)))
            .Select(p => p.Id)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The text a detail holds under a name, or null.</summary>
    private static string? Named(string? detail, string name)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return null;
        try
        {
            return JToken.Parse(detail) is JObject fields && fields[name] is { Type: JTokenType.String } token ? token.Value<string>() : null;
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }
}
