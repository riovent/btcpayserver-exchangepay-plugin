using System.Collections.Concurrent;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// The names each store shows for assets and networks: what its owner typed, what its exchange accounts
/// call them, and the plugin's own list where neither says. Asked on every invoice and on every page, so
/// the last book of each store is kept in memory. A book is dropped when the store's accounts, their lists
/// or its settings change in this process, and is never older than <see cref="Lifetime"/>: another server
/// process on the same database changes them too, and tells nobody here.
/// </summary>
public sealed class StoreNames : IDisposable
{
    /// <summary>How long a book is used without a look at the database.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    private sealed record Kept(NameBook Book, DateTimeOffset At);

    private readonly IDbContextFactory<ExchangePayDbContext> _dbFactory;
    private readonly AccountService _accounts;
    private readonly AccountCatalogues _catalogues;
    private readonly CatalogueReader _catalogueReader;
    private readonly StoreSettingsService _settings;
    private readonly ExchangePayAssets _assets;
    private readonly RemovalState _removal;
    private readonly TimeProvider _time;
    private readonly ILogger<StoreNames> _logger;
    private readonly NameBook _fallback;
    private readonly ConcurrentDictionary<string, Kept> _books = new(StringComparer.Ordinal);
    // Counts the changes of each store, so that a book that was being built while the store changed is
    // handed to the one who asked and then forgotten.
    private readonly ConcurrentDictionary<string, long> _changes = new(StringComparer.Ordinal);

    public StoreNames(IDbContextFactory<ExchangePayDbContext> dbFactory, AccountService accounts, AccountCatalogues catalogues,
        CatalogueReader catalogueReader, StoreSettingsService settings, ExchangePayAssets assets, RemovalState removal, TimeProvider time,
        ILogger<StoreNames> logger)
    {
        _dbFactory = dbFactory;
        _accounts = accounts;
        _catalogues = catalogues;
        _catalogueReader = catalogueReader;
        _settings = settings;
        _assets = assets;
        _removal = removal;
        _time = time;
        _logger = logger;
        _fallback = Build(assets.Catalog, [], null);
        _accounts.Changed += Forget;
        _catalogueReader.Stored += Forget;
        _settings.Changed += Forget;
    }

    /// <summary>The names of a store. Never null; a store without accounts and settings gets the plugin's list.</summary>
    public async Task<NameBook> GetAsync(string storeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        var now = _time.GetUtcNow();
        if (_books.TryGetValue(storeId, out var kept) && now - kept.At < Lifetime && now >= kept.At)
            return kept.Book;

        var before = _changes.GetValueOrDefault(storeId);
        var names = (await _settings.GetAsync(storeId, cancellationToken)).Names;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        // Every account of the store, also one that is switched off: what its exchange calls a network
        // does not depend on whether payers are sent to it right now.
        var ids = await db.Accounts.AsNoTracking()
            .Where(a => a.StoreId == storeId)
            .OrderBy(a => a.Priority).ThenBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => a.Id)
            .ToListAsync(cancellationToken);
        var lists = await _catalogues.OfAsync(db, ids, cancellationToken);
        var book = Build(_assets.Catalog, ids.Select(id => lists[id]), names);
        if (_changes.GetValueOrDefault(storeId) == before)
            _books[storeId] = new Kept(book, now);
        return book;
    }

    /// <summary>The book of a store's accounts' lists and its owner's names.</summary>
    public static NameBook Build(AssetCatalog assets, IEnumerable<IReadOnlyList<AssetNetwork>> catalogues, NameSettings? names)
    {
        names ??= new NameSettings();
        return new NameBook(assets, catalogues, names.Assets, names.NetworkOverrides(), names.PreferBuiltIn);
    }

    /// <summary>Drops what is in memory for a store, so that the next question reads it again.</summary>
    public void Forget(string storeId)
    {
        _changes.AddOrUpdate(storeId, 1, (_, n) => n + 1);
        _books.TryRemove(storeId, out _);
    }

    /// <summary>
    /// The names of a store for a page that must not fail because of them: the plugin's own list, with
    /// the assets of this server, when the store is not known or its names can't be read right now. That
    /// they could not be read is written to the log, so that it does not pass unseen.
    /// </summary>
    public async Task<NameBook> GetOrBuiltInAsync(string? storeId, CancellationToken cancellationToken = default)
    {
        // BTCPay Server's invoice page asks for names until the server restarts, also once the plugin's
        // data is being removed and the store's own names are going or gone.
        if (string.IsNullOrWhiteSpace(storeId) || _removal.Begun)
            return _fallback;
        try
        {
            return await GetAsync(storeId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The names of store {StoreId} could not be read; the plugin's own names are shown instead", storeId);
            return _fallback;
        }
    }

    public void Dispose()
    {
        _accounts.Changed -= Forget;
        _catalogueReader.Stored -= Forget;
        _settings.Changed -= Forget;
    }
}
