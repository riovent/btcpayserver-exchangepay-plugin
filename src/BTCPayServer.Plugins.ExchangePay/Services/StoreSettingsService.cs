using System.Collections.Concurrent;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// The store-wide plugin settings. Read on every invoice, so the last value of each store is kept in memory.
/// </summary>
public sealed class StoreSettingsService(IDbContextFactory<ExchangePayDbContext> dbFactory)
{
    private readonly ConcurrentDictionary<string, ExchangePayStoreSettings> _cache = new(StringComparer.Ordinal);

    /// <summary>The settings of a store; the defaults when it never saved any. The caller gets its own copy.</summary>
    public async Task<ExchangePayStoreSettings> GetAsync(string storeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        if (_cache.TryGetValue(storeId, out var cached))
            return cached.Clone();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var json = await db.StoreSettings.AsNoTracking()
            .Where(s => s.StoreId == storeId).Select(s => s.Settings)
            .FirstOrDefaultAsync(cancellationToken);
        var settings = ExchangePayStoreSettings.Parse(json);
        _cache[storeId] = settings;
        return settings.Clone();
    }

    /// <summary>
    /// Saves the settings when they are valid. The settlement part is kept as it is stored, whatever
    /// <paramref name="settings"/> holds: it has a save of its own, because switching it on also starts a new
    /// ledger, and a copy read before that save must not undo it.
    /// </summary>
    /// <returns>What is wrong with them; empty when they were saved.</returns>
    public async Task<IReadOnlyList<string>> SaveAsync(string storeId, ExchangePayStoreSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentNullException.ThrowIfNull(settings);
        var errors = settings.Validate();
        if (errors.Count > 0)
            return errors;
        var toSave = settings.Clone();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var json = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var stored = await LockAsync(db, storeId, cancellationToken);
            toSave.Settlement = stored.Settings.Settlement;
            var written = toSave.ToJson();
            await WriteAsync(db, storeId, written, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return written;
        });
        Remember(storeId, json);
        return [];
    }

    private const string InsertDefaults =
        $"INSERT INTO \"{ExchangePayConstants.DatabaseSchema}\".\"StoreSettings\" (\"StoreId\", \"Settings\") VALUES ({{0}}, CAST({{1}} AS jsonb)) " +
        "ON CONFLICT (\"StoreId\") DO NOTHING";

    private const string SelectForUpdate =
        $"SELECT \"Settings\"::text AS \"Value\" FROM \"{ExchangePayConstants.DatabaseSchema}\".\"StoreSettings\" WHERE \"StoreId\" = {{0}} FOR UPDATE";

    private const string Update =
        $"UPDATE \"{ExchangePayConstants.DatabaseSchema}\".\"StoreSettings\" SET \"Settings\" = CAST({{1}} AS jsonb) WHERE \"StoreId\" = {{0}}";

    /// <summary>
    /// The stored settings of a store, with its row held until the transaction ends: every save of the
    /// row reads, changes and writes it under this hold, so two saves never undo each other. A store
    /// that never saved gets a row with the defaults first.
    /// </summary>
    internal static async Task<(ExchangePayStoreSettings Settings, string Json)> LockAsync(ExchangePayDbContext db, string storeId,
        CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync(InsertDefaults, [storeId, new ExchangePayStoreSettings().ToJson()], cancellationToken);
        var json = await db.Database.SqlQueryRaw<string>(SelectForUpdate, storeId).SingleAsync(cancellationToken);
        return (ExchangePayStoreSettings.Parse(json), json);
    }

    /// <summary>Writes the settings row that <see cref="LockAsync"/> holds.</summary>
    internal static Task WriteAsync(ExchangePayDbContext db, string storeId, string json, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync(Update, [storeId, json], cancellationToken);

    /// <summary>Keeps what was just written, for the next read in this process.</summary>
    internal void Remember(string storeId, string json) => _cache[storeId] = ExchangePayStoreSettings.Parse(json);

    /// <summary>Forgets what is in memory, for when the row was changed by something else.</summary>
    public void Invalidate(string storeId) => _cache.TryRemove(storeId, out _);
}
