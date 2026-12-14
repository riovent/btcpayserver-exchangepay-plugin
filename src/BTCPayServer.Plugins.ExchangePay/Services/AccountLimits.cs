using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// The row of <see cref="ExchangeAccountLimitData"/> of one hold key: the hold, the
/// back-off after "too many requests" and the spacing of withdrawal lookups by client id.
/// Every method is one statement, so it can run inside the caller's transaction, and every
/// time is the database's.
/// </summary>
public static class AccountLimits
{
    /// <summary>The first wait after "too many requests", and the one a request that succeeds sets again.</summary>
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(60);
    /// <summary>The wait doubles up to this.</summary>
    public static readonly TimeSpan LongestBackoff = TimeSpan.FromMinutes(15);
    /// <summary>A withdrawal is looked up by its client id at most once in this time for one hold key.</summary>
    public static readonly TimeSpan WithdrawalLookupSpacing = TimeSpan.FromMinutes(1);

    private const string Table = $"\"{ExchangePayConstants.DatabaseSchema}\".\"ExchangeAccountLimits\"";

    /// <summary>The holder of a run's hold.</summary>
    public static string RunHolder(string runId) => $"run:{runId}";
    /// <summary>The holder of a payout withdrawal's hold.</summary>
    public static string PayoutHolder(string payoutWithdrawalId) => $"payout:{payoutWithdrawalId}";

    /// <summary>Makes the row of a hold key, when it does not exist yet. The column has no default, so the first wait is named here.</summary>
    public static Task EnsureAsync(ExchangePayDbContext db, string holdKey, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync(
            $"INSERT INTO {Table} (\"HoldKey\", \"Backoff\") VALUES ({{0}}, {{1}}) ON CONFLICT (\"HoldKey\") DO NOTHING",
            [holdKey, FirstBackoff], cancellationToken);

    /// <summary>
    /// Takes the hold of a hold key for a holder. True when it was free and is now the holder's, or was
    /// the holder's already.
    /// </summary>
    public static async Task<bool> TakeHoldAsync(ExchangePayDbContext db, string holdKey, string holder, CancellationToken cancellationToken)
    {
        await EnsureAsync(db, holdKey, cancellationToken);
        var taken = await db.Database.ExecuteSqlRawAsync(
            $"UPDATE {Table} SET \"HeldBy\" = {{1}}, \"HeldSince\" = now() WHERE \"HoldKey\" = {{0}} AND \"HeldBy\" IS NULL",
            [holdKey, holder], cancellationToken);
        return taken == 1 || await HolderAsync(db, holdKey, cancellationToken) == holder;
    }

    /// <summary>Gives the hold up. True when the holder had it.</summary>
    public static async Task<bool> ReleaseHoldAsync(ExchangePayDbContext db, string holdKey, string holder, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlRawAsync(
            $"UPDATE {Table} SET \"HeldBy\" = NULL, \"HeldSince\" = NULL WHERE \"HoldKey\" = {{0}} AND \"HeldBy\" = {{1}}",
            [holdKey, holder], cancellationToken) == 1;

    /// <summary>Who has the hold, or null.</summary>
    public static Task<string?> HolderAsync(ExchangePayDbContext db, string holdKey, CancellationToken cancellationToken) =>
        db.ExchangeAccountLimits.AsNoTracking().Where(l => l.HoldKey == holdKey).Select(l => l.HeldBy).FirstOrDefaultAsync(cancellationToken);

    /// <summary>Until when the exchange asked for a pause, when that time has not passed yet.</summary>
    public static async Task<DateTimeOffset?> RateLimitedUntilAsync(ExchangePayDbContext db, string holdKey, CancellationToken cancellationToken) =>
        await db.Database.SqlQueryRaw<DateTimeOffset?>(
            $"SELECT \"RateLimitedUntil\" AS \"Value\" FROM {Table} WHERE \"HoldKey\" = {{0}} AND \"RateLimitedUntil\" > now()",
            holdKey).FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// The exchange answered "too many requests": nothing goes to the hold key for the current wait, and
    /// the next wait is twice as long, up to <see cref="LongestBackoff"/>.
    /// </summary>
    public static async Task NoteRateLimitedAsync(ExchangePayDbContext db, string holdKey, CancellationToken cancellationToken)
    {
        await EnsureAsync(db, holdKey, cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            $"UPDATE {Table} SET \"RateLimitedUntil\" = now() + \"Backoff\", \"Backoff\" = LEAST(\"Backoff\" * 2, {{1}}) WHERE \"HoldKey\" = {{0}}",
            [holdKey, LongestBackoff], cancellationToken);
    }

    /// <summary>A request to the hold key succeeded: the next "too many requests" waits the first wait again.</summary>
    public static Task NoteAnsweredAsync(ExchangePayDbContext db, string holdKey, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync(
            $"UPDATE {Table} SET \"Backoff\" = {{1}} WHERE \"HoldKey\" = {{0}} AND \"Backoff\" <> {{1}}",
            [holdKey, FirstBackoff], cancellationToken);

    /// <summary>
    /// Takes the turn for a withdrawal lookup by client id. Null when it was taken; otherwise the time
    /// from which the next one may go.
    /// </summary>
    public static async Task<DateTimeOffset?> TakeWithdrawalLookupAsync(ExchangePayDbContext db, string holdKey, CancellationToken cancellationToken)
    {
        await EnsureAsync(db, holdKey, cancellationToken);
        var taken = await db.Database.ExecuteSqlRawAsync(
            $"UPDATE {Table} SET \"WithdrawalLookupNotBefore\" = now() + {{1}} " +
            $"WHERE \"HoldKey\" = {{0}} AND (\"WithdrawalLookupNotBefore\" IS NULL OR \"WithdrawalLookupNotBefore\" <= now())",
            [holdKey, WithdrawalLookupSpacing], cancellationToken);
        if (taken == 1)
            return null;
        return await db.ExchangeAccountLimits.AsNoTracking().Where(l => l.HoldKey == holdKey)
            .Select(l => l.WithdrawalLookupNotBefore).FirstOrDefaultAsync(cancellationToken);
    }
}
