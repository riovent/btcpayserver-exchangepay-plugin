using System.Collections.Concurrent;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// Reads from an exchange which assets and networks an account can be paid on and can send on, and stores
/// the answer (<see cref="AccountCatalogues"/>). A read belongs to the account, not to whoever asked for
/// it: one runs at a time per account, whoever asks while it runs waits for the same read, and a caller
/// that stops waiting does not stop it.
/// </summary>
public sealed class CatalogueReader(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    SecretProtector secrets,
    ExchangePayAssets assets,
    IStoreGateway stores,
    AccountMarks marks,
    TimeProvider time,
    ILogger<CatalogueReader> logger) : IDisposable
{
    /// <summary>
    /// The longest a read may take. An exchange that describes assets one by one is read slowly on purpose
    /// when a store uses many assets.
    /// </summary>
    public static readonly TimeSpan ReadLimit = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How an account's last error starts when a read of its assets and networks wrote it. It tells the
    /// reader what failed, and lets a later read that works take exactly its own note away.
    /// </summary>
    public const string ErrorPrefix = "Its assets and networks could not be read: ";

    internal const string AccountGoneText = "The account was not found.";

    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _reads = new(StringComparer.Ordinal);
    private readonly KeyedLock _writes = new();
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>
    /// Raised with the store's id after the list of assets and networks of one of its accounts was read
    /// from the exchange and stored, whoever started the read.
    /// </summary>
    public event Action<string>? Stored;

    /// <summary>
    /// Raised with the account's id each time somebody starts to wait for a read of its list, the one
    /// whose ask starts the read included. For tests: an ask that looks the account up first reaches the
    /// read some time after it was made, and nothing else tells when.
    /// </summary>
    internal event Action<string>? Awaited;

    /// <summary>True when the exchange describes assets one by one, so that an account's list only covers the assets it was asked about.</summary>
    public static bool DescribesAssetsOneByOne(string exchange) => ExchangeRegistry.Find(exchange)?.CatalogueAssets is not null;

    /// <summary>
    /// The read a person asked for: what goes wrong is written on the account, where the person looks. A
    /// caller that stops waiting gets an <see cref="OperationCanceledException"/>; the read goes on and
    /// stores what it finds.
    /// </summary>
    /// <returns>Null on success, otherwise what went wrong.</returns>
    public Task<string?> ReadAsync(string accountId, CancellationToken cancellationToken = default) =>
        JoinAsync(accountId, null, background: false).WaitAsync(cancellationToken);

    /// <summary>
    /// The same read, started by the server itself and not by a person: a passing failure is logged and
    /// returned but not written on the account, where it would stay until somebody looks.
    /// </summary>
    public Task<string?> ReadInBackgroundAsync(string accountId, CancellationToken cancellationToken = default) =>
        JoinAsync(accountId, null, background: true).WaitAsync(cancellationToken);

    /// <summary>
    /// Asks the exchange about one asset and puts the answer into the stored list, which keeps what it says
    /// about every other asset. Of use for an exchange that describes assets one by one
    /// (<see cref="DescribesAssetsOneByOne"/>); the list of any other account already covers every asset.
    /// </summary>
    /// <param name="asset">The asset's code as this server knows it.</param>
    /// <returns>Null on success (the account may still not offer the asset), otherwise what went wrong.</returns>
    public Task<string?> ReadAssetAsync(string accountId, string asset, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asset);
        return JoinAsync(accountId, asset, background: false).WaitAsync(cancellationToken);
    }

    private Task<string?> JoinAsync(string accountId, string? onlyAsset, bool background)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var read = _reads.GetOrAdd(onlyAsset is null ? accountId : accountId + "\n" + onlyAsset,
            key => new Lazy<Task<string?>>(() => RunAsync(key, accountId, onlyAsset, background))).Value;
        Awaited?.Invoke(accountId);
        return read;
    }

    private async Task<string?> RunAsync(string key, string accountId, string? onlyAsset, bool background)
    {
        // Leave the caller's path first: the entry is in the table before this read can finish and remove it.
        await Task.Yield();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            limit.CancelAfter(ReadLimit);
            try
            {
                // One read and one write of an account's list at a time: a single asset that is added
                // must not be lost to a full read that started earlier and stores later.
                using var turn = await _writes.AcquireAsync(accountId, limit.Token);
                return await ReadAndStoreAsync(accountId, onlyAsset, background, limit.Token);
            }
            catch (OperationCanceledException ex) when (!_stopping.IsCancellationRequested)
            {
                // The read ran into its own limit. Nobody may be waiting any more, so the account says it.
                var text = ErrorText.Describe(ex);
                if (!background)
                    await marks.MarkErrorAsync(accountId, ErrorPrefix + text, false, CancellationToken.None);
                logger.LogWarning("Account {AccountId}: reading the catalogue was given up after {Limit}", accountId, ReadLimit);
                return text;
            }
        }
        catch (OperationCanceledException ex)
        {
            return ErrorText.Describe(ex);
        }
        catch (Exception ex)
        {
            logger.LogError("Account {AccountId}: reading the catalogue failed unexpectedly ({Error})", accountId, ex.GetType().Name);
            return ErrorText.Describe(ex);
        }
        finally
        {
            _reads.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// The assets a full read names to the exchange. An exchange that describes assets one by one is asked
    /// about its usual ones and every asset the store has settings for. An exchange that tells the decimals
    /// of a withdrawal one asset per call is asked about the assets the account sends on: the one its sales
    /// end in, which need not be an asset a payer pays in, and every asset it holds a pool of. Both are read
    /// from the plugin's own tables, so a store that cannot be asked about does not hold this read up. An
    /// asset whose first payment was counted after the last read is named from the next read on.
    /// Null for the other exchanges, whose list covers every asset and all there is to know about it.
    /// </summary>
    private async Task<IReadOnlyCollection<string>?> WantedAssetsAsync(AccountData account, CancellationToken cancellationToken)
    {
        var descriptor = ExchangeRegistry.Find(account.Exchange);
        if (descriptor is null || (descriptor.CatalogueAssets is null && !descriptor.WithdrawPrecisionByAsset))
            return null;
        var wanted = new List<string>();
        if (descriptor.CatalogueAssets is { } usual)
        {
            wanted.AddRange(usual);
            if (await stores.FindAsync(account.StoreId, cancellationToken) is { } store)
                wanted.AddRange(StoreAssets.Configured(store, assets.All));
        }
        if (descriptor.WithdrawPrecisionByAsset)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            wanted.Add(SettlementSql.TargetOf(account, await SettlementSql.SettingsAsync(db, account, share: false, cancellationToken)));
            wanted.AddRange(await db.SettlementPools.AsNoTracking()
                .Where(p => p.AccountKey == account.AccountKey).Select(p => p.Asset).Distinct().ToListAsync(cancellationToken));
        }
        return wanted.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task<string?> ReadAndStoreAsync(string accountId, string? onlyAsset, bool background, CancellationToken cancellationToken)
    {
        AccountData? account;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
            return AccountGoneText;
        ExchangeCredentials? credentials = null;
        try
        {
            secrets.TryUnprotectCredentials(account.Credentials, out credentials);
            var wanted = onlyAsset is null ? await WantedAssetsAsync(account, cancellationToken) : [onlyAsset];
            var client = clients.GetClient(account, wanted, unhurried: background);
            var networks = await client.GetAssetNetworksAsync(cancellationToken);
            // Only assets that have a payment method are of any use, and exchange catalogues are large.
            var read = networks.Where(n => assets.Catalog.Contains(n.Asset)).ToList();
            if (!await StoreAsync(accountId, onlyAsset, read, cancellationToken))
                return AccountGoneText;
            Stored?.Invoke(account.StoreId);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var text = ErrorText.Describe(ex, credentials);
            // A stored key that cannot be read is as final as one the exchange refuses: the account is not
            // read until its key is entered again.
            var refused = ex is ExchangeApiException { IsAuthenticationError: true } or AccountUnavailableException;
            // A refused key is a state of the account whoever found it. Anything else that the server ran
            // into by itself is tried again later and would only be stale news on the account's page.
            if (refused || !background)
                await marks.MarkErrorAsync(accountId, ErrorPrefix + text, refused, CancellationToken.None);
            logger.LogWarning("Account {AccountId}: reading the catalogue failed: {Error}", accountId, text);
            return text;
        }
    }

    /// <summary>
    /// Stores what a read found, in one transaction: the list, and after a full read its time and the end
    /// of an older note that such a read failed.
    /// </summary>
    /// <returns>False when the account was removed while the exchange was asked.</returns>
    private async Task<bool> StoreAsync(string accountId, string? onlyAsset, List<AssetNetwork> read, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // The connection retries on its own, so the transaction is one unit it can run again.
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var kept = read;
            if (onlyAsset is not null)
                // One asset was asked about: what is stored about the others stays as it is.
                kept = (await AccountCatalogues.ReadAsync(db, accountId, cancellationToken))
                    .Where(n => !string.Equals(n.Asset, onlyAsset, StringComparison.OrdinalIgnoreCase))
                    .Concat(read.Where(n => string.Equals(n.Asset, onlyAsset, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            if (!await AccountCatalogues.WriteAsync(db, accountId, kept, cancellationToken))
                return false;
            // The age of the list is the age of its last full read.
            if (onlyAsset is null)
            {
                await db.Accounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(s => s
                    .SetProperty(a => a.CatalogueAt, now), cancellationToken);
                // The read worked, so an older note that it failed is no longer true. Errors of other reads stay.
                await db.Accounts
                    .Where(a => a.Id == accountId && a.AuthFailedAt == null && a.LastError != null && a.LastError.StartsWith(ErrorPrefix))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(a => a.LastError, (string?)null)
                        .SetProperty(a => a.LastErrorAt, (DateTimeOffset?)null), cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            return true;
        });
    }

    /// <summary>Stops the reads that are still running when the server shuts down.</summary>
    public void Dispose() => _stopping.Cancel();
}
