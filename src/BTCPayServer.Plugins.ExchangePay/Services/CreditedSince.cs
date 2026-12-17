using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// What the balance of the wallet a request takes from says about a request nobody knows the outcome of.
/// </summary>
/// <param name="Before">The balance read before the request was sent. Null when it was not read.</param>
/// <param name="Now">The balance read now.</param>
/// <param name="Credited">
/// What deposits put into that balance since it was read before the request. Null when nobody counted:
/// the balance is lower anyway, deposits are credited to another wallet than the one the request takes
/// from, or they could not be counted (<see cref="Uncounted"/>).
/// </param>
public readonly record struct BalanceReading(decimal? Before, decimal Now, decimal? Credited)
{
    /// <summary>The balance is lower than before the request, or was not read then: money left, and it may have been this request.</summary>
    public bool Lower => Before is not { } before || Now < before;

    /// <summary>
    /// The balance is not lower than before the request, but lower than the deposits credited since would
    /// have made it: something took money from the wallet, and what arrived hides it.
    /// </summary>
    public bool Hidden => Before is { } before && Now >= before && Credited is { } credited && Now < before + credited;

    /// <summary>
    /// Why what was credited since the request could not be counted, when it had to be: the balance then
    /// shows nothing either way.
    /// </summary>
    public string? Uncounted { get; init; }

    /// <summary>True when the balance does not show that the request left nothing behind.</summary>
    public bool Objects => Lower || Hidden || Uncounted is not null;

    /// <summary>What the balance would be at least, had nothing left the wallet. Null unless deposits were counted.</summary>
    public decimal? Expected => Before + Credited;
}

/// <summary>
/// What an exchange account was credited with in an asset since the balance was read before a request.
///
/// A request whose outcome nobody knows is held against the balance: if the balance is not lower than
/// before the request, the money did not leave. That holds only while nothing arrives. An account that
/// pays is one that receives payments, and a payment credited in between raises the balance by more than
/// the request took from it. So the deposits credited since the balance was read are added to it, and the
/// balance of now is held against that sum. This class is the one place that says which deposits those are.
/// </summary>
/// <remarks>
/// A deposit is in the balance read before the request when this server knew it in its credited state,
/// with the amount it has now, before the exchange was asked for that balance
/// (<see cref="DepositData.CreditedSeenAt"/> against the request's <c>BalanceBeforeAt</c>, both the
/// database's time). Every other deposit this server has seen become credited counts as credited since:
/// one credited shortly before the balance was read and seen only afterwards is counted too, which asks a
/// person once too often and never once too rarely.
/// </remarks>
public sealed class CreditedSince(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    IAccountHistoryReader reader,
    TimeProvider time,
    ILogger<CreditedSince> logger)
{
    /// <summary>
    /// How far before the request the account's deposits are read again at the exchange. A deposit the
    /// exchange first reported inside this time and credited after the request is found by this read; one
    /// it reported still earlier is found only when a read of the watcher has returned it as credited since.
    /// </summary>
    public static readonly TimeSpan Reach = TimeSpan.FromHours(2);

    /// <summary>
    /// Why nothing is counted for a request that was sent before the time of its balance read was kept:
    /// what was credited before that read cannot be told from what was credited after it.
    /// </summary>
    public const string UndatedText = "the request was sent before the time at which its balance was read was kept";

    /// <summary>
    /// Why nothing is counted on an account that has become a main account since the request: nothing that
    /// arrives on a main account is stored.
    /// </summary>
    public const string NotKeptText = "what arrives on a main account is not kept";

    /// <summary>
    /// Holds the balance of now against the balance before a request. The deposits are read only where they
    /// can change the verdict: the balance is not lower than before, and deposits are credited to the wallet
    /// the request takes from. Where they cannot be counted at all, the reading says why and objects.
    /// </summary>
    /// <param name="before">The balance read before the request was sent.</param>
    /// <param name="beforeAt">The database's time right before the exchange was asked for that balance.</param>
    /// <param name="depositsReachWallet">False for a request that takes from a wallet deposits are not credited to.</param>
    /// <remarks>Throws what the read of the deposits throws.</remarks>
    public async Task<BalanceReading> JudgeAsync(string accountKey, string asset, decimal? before, DateTimeOffset? beforeAt, decimal now,
        bool depositsReachWallet, CancellationToken cancellationToken = default)
    {
        if (before is not { } balanceBefore || now < balanceBefore)
            return new BalanceReading(before, now, null);
        // A gift card puts money into the account like a deposit does, and into which wallet is not
        // always known. One whose amount nobody can add up hides what left the wallet: the balance then
        // shows nothing, whichever wallet the request takes from.
        if (await GiftCardHidesAsync(accountKey, asset, beforeAt, depositsReachWallet, cancellationToken))
            return new BalanceReading(before, now, null) { Uncounted = GiftCardText };
        if (!depositsReachWallet)
            return new BalanceReading(before, now, null);
        if (beforeAt is not { } readAt)
            return new BalanceReading(before, now, null) { Uncounted = UndatedText };
        return await ReadAsync(accountKey, asset, readAt, cancellationToken) is { } credited
            ? new BalanceReading(before, now, credited)
            : new BalanceReading(before, now, null) { Uncounted = NotKeptText };
    }

    /// <summary>
    /// Why nothing is counted while a gift card stands open on the account: what a redeemed card put into
    /// the balance cannot be added to it.
    /// </summary>
    public const string GiftCardText = "a gift card was redeemed into the account since the balance was read, or may have been, and what it added cannot be counted";

    /// <summary>
    /// How long before the balance was read a card's code may have been sent for the card to count as
    /// possibly credited after that read: an exchange books what it redeemed a moment later.
    /// </summary>
    public static readonly TimeSpan GiftCardBookedWithin = TimeSpan.FromMinutes(5);

    /// <summary>
    /// True when a gift card of the asset, or of an asset nobody knows, may have raised the balance since
    /// it was read and its amount cannot be counted. That is a card whose outcome is open: sent, and
    /// neither turned down nor found not redeemed. It is also a card a person said was redeemed while
    /// nobody knew what it held: its money is no row among the deposits. And, for a wallet deposits are
    /// not credited to, a redeemed card of an exchange that does not say which wallet it credits. A
    /// redeemed card that is credited with deposits is a row among the deposits and is counted with them.
    /// </summary>
    private async Task<bool> GiftCardHidesAsync(string accountKey, string asset, DateTimeOffset? balanceReadAt, bool depositsReachWallet,
        CancellationToken cancellationToken)
    {
        asset = asset.ToUpperInvariant();
        var since = balanceReadAt?.ToUniversalTime();
        var sentSince = since - GiftCardBookedWithin;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (await db.GiftCardRedemptions.AsNoTracking()
                .Where(g => g.AccountKey == accountKey && (g.Asset == null || g.Asset == asset) &&
                            (g.State == GiftCardRedemptionState.Sending || g.State == GiftCardRedemptionState.Unknown ||
                             g.State == GiftCardRedemptionState.Undecided ||
                             (g.State == GiftCardRedemptionState.Redeemed && g.DepositRowId == null)) &&
                            (sentSince == null || g.SentAtByDatabase == null || g.SentAtByDatabase > sentSince))
                .AnyAsync(cancellationToken))
            return true;
        return !depositsReachWallet && await db.Deposits.AsNoTracking()
            .Where(d => d.AccountKey == accountKey && d.Asset == asset && d.OutsideLedger && (since == null || d.CreditedSeenAt > since))
            .AnyAsync(cancellationToken);
    }

    /// <summary>
    /// <see cref="JudgeAsync"/> for a person's decision: deposits that cannot be read are no error there,
    /// they are a reading that objects (<see cref="BalanceReading.Uncounted"/>), so that the person is asked
    /// to look at the exchange and is never kept from deciding by an exchange that does not answer.
    /// </summary>
    /// <param name="what">What the decision is about, for the log.</param>
    public async Task<BalanceReading> JudgeForPersonAsync(string accountKey, string asset, decimal? before, DateTimeOffset? beforeAt, decimal now,
        bool depositsReachWallet, string what, CancellationToken cancellationToken = default)
    {
        try
        {
            return await JudgeAsync(accountKey, asset, before, beforeAt, now, depositsReachWallet, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "{What}: the deposits credited since the request could not be read for a person's decision.", what);
            return new BalanceReading(before, now, null) { Uncounted = ErrorText.Describe(e) };
        }
    }

    /// <summary>
    /// Reads the account's deposits of the asset at the exchange, from <see cref="Reach"/> before the balance
    /// was read until now, acts on them as every read does, and returns what was credited since that balance.
    /// Null for an account whose deposits are not stored (<see cref="NotKeptText"/>).
    /// </summary>
    /// <remarks>Throws what <see cref="IAccountHistoryReader.ReadAsync"/> throws.</remarks>
    public async Task<decimal?> ReadAsync(string accountKey, string asset, DateTimeOffset balanceReadAt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        asset = asset.ToUpperInvariant();
        // As long as a request's own calls may take, and no longer: the worker holds a lease meanwhile.
        using var limit = new CancellationTokenSource(MoneyRequests.CallLimit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        // An exchange whose clock is ahead of this server's dates what it has just credited later than this
        // server's now. The read ends that much later, so that such a deposit is not left out.
        var until = time.GetUtcNow() + DepositAttributor.ClockSkew;
        await reader.ReadAsync(HistoryRead.Covering(accountKey, balanceReadAt - Reach, until, [asset]), linked.Token);
        await using var db = await dbFactory.CreateDbContextAsync(linked.Token);
        if (await db.Accounts.AsNoTracking().AnyAsync(a => a.AccountKey == accountKey && a.Role == AccountRole.Main, linked.Token))
            return null;
        return await StoredAsync(db, accountKey, asset, balanceReadAt, linked.Token);
    }

    /// <summary>
    /// The sum of the stored deposits of the account in the asset that are credited now and were not known
    /// in that state when the balance was read.
    /// </summary>
    internal static async Task<decimal> StoredAsync(ExchangePayDbContext db, string accountKey, string asset, DateTimeOffset balanceReadAt,
        CancellationToken cancellationToken = default)
    {
        var since = balanceReadAt.ToUniversalTime();
        return await db.Deposits.AsNoTracking()
            .Where(d => d.AccountKey == accountKey && d.Asset == asset && d.CreditedSeenAt > since &&
                        (d.State == DepositState.Processing || d.State == DepositState.Settled))
            .SumAsync(d => (decimal?)d.Amount, cancellationToken) ?? 0m;
    }
}
