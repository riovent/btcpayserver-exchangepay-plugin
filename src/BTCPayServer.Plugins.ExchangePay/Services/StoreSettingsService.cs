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

    /// <summary>Saves the settings when they are valid.</summary>
    /// <returns>What is wrong with them; empty when they were saved.</returns>
    public async Task<IReadOnlyList<string>> SaveAsync(string storeId, ExchangePayStoreSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentNullException.ThrowIfNull(settings);
        var errors = settings.Validate();
        if (errors.Count > 0)
            return errors;
        var json = settings.ToJson();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.StoreSettings.FirstOrDefaultAsync(s => s.StoreId == storeId, cancellationToken);
        if (row is null)
            db.StoreSettings.Add(new StoreSettingsData { StoreId = storeId, Settings = json });
        else
            row.Settings = json;
        await db.SaveChangesAsync(cancellationToken);
        _cache[storeId] = ExchangePayStoreSettings.Parse(json);
        return [];
    }

    /// <summary>Forgets what is in memory, for when the row was changed by something else.</summary>
    public void Invalidate(string storeId) => _cache.TryRemove(storeId, out _);
}
