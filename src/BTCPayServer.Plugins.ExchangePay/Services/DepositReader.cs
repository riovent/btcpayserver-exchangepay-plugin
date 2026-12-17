using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>One read of an account's deposit history.</summary>
/// <param name="AccountKey">The exchange account, whichever store connected it.</param>
/// <param name="Assets">The assets to ask for. Some exchanges can only be asked per asset.</param>
public sealed record HistoryRead(string AccountKey, DateTimeOffset From, DateTimeOffset To, IReadOnlyCollection<string> Assets)
{
    /// <summary>
    /// How much earlier a read begins than what it has to return, beyond the difference there may be
    /// between an exchange's clock and this server's (<see cref="DepositAttributor.ClockSkew"/>).
    /// </summary>
    public static readonly TimeSpan Margin = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The read that returns what arrived on the account from <paramref name="arrivedFrom"/> on. Every
    /// read that asks for deposits it knows the time of begins here, so that the rule is written once.
    /// </summary>
    public static HistoryRead Covering(string accountKey, DateTimeOffset arrivedFrom, DateTimeOffset to, IReadOnlyCollection<string> assets) =>
        new(accountKey, arrivedFrom - DepositAttributor.ClockSkew - Margin, to, assets);
}

/// <param name="SeenAt">When the read began: the "first seen" time of every deposit it found.</param>
public sealed record HistoryReadResult(DateTimeOffset SeenAt, ProcessSummary Summary)
{
    /// <summary>The exchange's ids of the deposits its answer held.</summary>
    public IReadOnlySet<string> DepositIds { get; init; } = EmptyIds;

    private static readonly IReadOnlySet<string> EmptyIds = new HashSet<string>(StringComparer.Ordinal);
}

/// <summary>What asking the exchange about one deposit again came to.</summary>
/// <param name="SeenAt">When the read began.</param>
/// <param name="Returned">Whether the exchange's answer held the deposit.</param>
public sealed record DepositReadAgain(DateTimeOffset SeenAt, bool Returned);

/// <summary>Reads the deposit history of exchange accounts and processes what it finds.</summary>
public interface IAccountHistoryReader
{
    /// <summary>
    /// Reads and processes one window of an account's history. Reads of the same account never overlap,
    /// in this server process or between two that share the database.
    /// Throws what the exchange client throws; the error is also noted on the account.
    /// </summary>
    Task<HistoryReadResult> ReadAsync(HistoryRead read, CancellationToken cancellationToken = default);

    /// <summary>When an asset of an account was last read successfully by this process. Null when never.</summary>
    DateTimeOffset? LastRead(string accountKey, string asset);
}

public sealed class DepositReader(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    AccountMarks marks,
    DepositService deposits,
    TimeProvider time,
    ILogger<DepositReader> logger) : IAccountHistoryReader
{
    /// <summary>A read that takes longer than this is given up; the next one starts fresh.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(90);

    private readonly KeyedLock _locks = new();
    private readonly RecentReads<(string AccountKey, string Asset), DateTimeOffset> _lastRead = new(at => at);

    public DateTimeOffset? LastRead(string accountKey, string asset) =>
        _lastRead.TryGet((accountKey, asset.ToUpperInvariant()), out var at) ? at : null;

    public async Task<HistoryReadResult> ReadAsync(HistoryRead read, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        var assets = read.Assets.Select(a => a.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        if (assets.Length == 0)
            return new HistoryReadResult(time.GetUtcNow(), ProcessSummary.Empty);

        using var _ = await _locks.AcquireAsync(read.AccountKey, cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var account = await PickAccountAsync(db, read.AccountKey, cancellationToken)
                      ?? throw new AccountUnavailableException("No usable API key is saved for this exchange account.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ExchangeCredentials? credentials = null;
        try
        {
            // One read of an account at a time also across server processes, from before the exchange
            // is asked until what it said is acted on: an answer is never overtaken by an older one.
            await using var turn = await AccountTurn.TakeAsync(db, read.AccountKey, ReadTimeout, cancellationToken);
            timeout.CancelAfter(ReadTimeout);
            // Taken before the request leaves: a deposit this read returns was on the exchange by now at the latest.
            var seenAt = time.GetUtcNow();
            IDepositSource client = clients.GetClient(account, out credentials);
            var records = await client.GetDepositsAsync(new DepositQuery
            {
                From = read.From.ToUniversalTime(),
                To = read.To.ToUniversalTime(),
                Assets = assets
            }, timeout.Token);
            // The exchange may have taken its time: nothing is acted on without the turn.
            await turn.EnsureHeldAsync(timeout.Token);
            var summary = await deposits.ProcessAsync(account, assets, records, seenAt, timeout.Token);
            foreach (var asset in assets)
                _lastRead.Note((read.AccountKey, asset), seenAt, seenAt);
            await marks.MarkReadAsync(read.AccountKey, seenAt, CancellationToken.None);
            return new HistoryReadResult(seenAt, summary)
            {
                DepositIds = records.Where(r => !string.IsNullOrWhiteSpace(r.DepositId)).Select(r => r.DepositId)
                    .ToHashSet(StringComparer.Ordinal)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var text = ErrorText.Describe(ex, credentials);
            var authenticationFailed = ex is ExchangeApiException { IsAuthenticationError: true } or AccountUnavailableException;
            try
            {
                await marks.MarkErrorAsync(account.Id, text, authenticationFailed, CancellationToken.None);
            }
            catch (Exception markError)
            {
                logger.LogWarning(markError, "Account {AccountId}: the read error could not be noted", account.Id);
            }
            if (ex is AccountUnavailableException)
                // Nothing was asked of the exchange: the key stored here could not be used at all.
                logger.LogWarning("Account {AccountId} ({Exchange}): the stored API key can't be used. The account is not read until it is saved again. {Error}",
                    account.Id, account.Exchange, text);
            else if (authenticationFailed)
                logger.LogWarning("Account {AccountId} ({Exchange}): the exchange rejected the API key. The account is not read until it is saved again. {Error}",
                    account.Id, account.Exchange, text);
            // The caller logs the error and has no key to clean it with.
            var clean = ErrorText.Clean(ex, credentials);
            if (!ReferenceEquals(clean, ex))
                throw clean;
            throw;
        }
    }

    /// <summary>
    /// Asks the exchange about one stored deposit again: reads its asset on its account from before the
    /// deposit arrived until now and acts on the answer as every read does. A deposit the answer held
    /// counts as seen at that moment, whether or not anything about it changed.
    /// </summary>
    /// <remarks>Throws what <see cref="ReadAsync"/> throws.</remarks>
    public async Task<DepositReadAgain> ReadAgainAsync(DepositData deposit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deposit);
        var arrived = deposit.Timestamp < deposit.FirstSeen ? deposit.Timestamp : deposit.FirstSeen;
        var result = await ReadAsync(HistoryRead.Covering(deposit.AccountKey, arrived, time.GetUtcNow(), [deposit.Asset]), cancellationToken);
        var returned = result.DepositIds.Contains(deposit.DepositId);
        if (returned)
            await deposits.NoteSeenAsync(deposit.Id, result.SeenAt, CancellationToken.None);
        return new DepositReadAgain(result.SeenAt, returned);
    }

    /// <summary>
    /// The account row to read an exchange account through. The same exchange account can be connected
    /// more than once (two stores, two keys): any row whose key still works will do.
    /// </summary>
    private static async Task<AccountData?> PickAccountAsync(ExchangePayDbContext db, string accountKey, CancellationToken cancellationToken)
    {
        return await db.Accounts.AsNoTracking()
            .Where(a => a.AccountKey == accountKey && a.AuthFailedAt == null)
            .OrderByDescending(a => a.Enabled).ThenBy(a => a.Priority).ThenBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
