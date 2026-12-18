using System.Collections.Concurrent;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Presenters;

/// <summary>
/// A store's exchange accounts for the "Wallets" part of BTCPay Server's menu: each with a light that says
/// how it stands, and with the networks payers can be sent to it on.
/// <para>
/// The menu is drawn with every page of BTCPay Server, so reading it has to cost next to nothing. No
/// exchange is asked: the lights are made from what the server noted on the accounts while it worked.
/// What was read for a store is used again for <see cref="Lifetime"/>, and is dropped at once when the
/// store's accounts, their lists or its settings change in this process, or when the store's choice of
/// assets is not the one the menu was made from. What is noted on an account without anybody being
/// told, as a call to its exchange that failed, shows when the lifetime is over.
/// </para>
/// <para>
/// The menu is read inside BTCPay Server's own layout, and BTCPay Server takes an exception that leaves
/// a request with a plugin in its stack as that plugin's crash: it disables the plugin and restarts. So
/// a read that fails ends here, as a line in the log, and the menu is shown without the plugin's lines.
/// A read that failed is not tried again before the lifetime is over either: a database that is down
/// is not asked once more by every page.
/// </para>
/// </summary>
public sealed class WalletsMenu
{
    /// <summary>How long what was read for a store is shown without a look at the database.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);

    /// <summary>The most stores whose menu is kept. More than these were not looked at within one lifetime on any server yet.</summary>
    public const int MostKept = 256;

    /// <param name="Menu">Null when the read failed.</param>
    /// <param name="Methods">The store's settings of its payment methods, as BTCPay Server keeps them, at the time of the read.</param>
    /// <param name="Blob">The store's other settings, which hold the payment methods it switched off.</param>
    private sealed record Kept(WalletsMenuViewModel? Menu, DateTimeOffset At, string? Methods, string? Blob);

    /// <summary>What is read of an account. Its key is not: the menu has no use for it.</summary>
    private sealed record Row(string Id, string Exchange, string Label, AccountRole Role, bool Enabled, DateTimeOffset? AuthFailedAt,
        DateTimeOffset? MoneyKeyRefusedAt, bool HasError, DateTimeOffset? LastErrorAt, DateTimeOffset? LastReadAt, DateTimeOffset? CatalogueAt);

    private readonly IDbContextFactory<ExchangePayDbContext> _dbFactory;
    private readonly AccountCatalogues _catalogues;
    private readonly StoreNames _names;
    private readonly ExchangePayAssets _assets;
    private readonly IBackgroundCatalogueReads _background;
    private readonly RemovalState _removal;
    private readonly TimeProvider _time;
    private readonly ILogger<WalletsMenu> _logger;
    private readonly ConcurrentDictionary<string, Kept> _kept = new(StringComparer.Ordinal);
    // Counts the changes of each store, so that a menu that was being read while the store changed is
    // handed to the one who asked and then forgotten.
    private readonly ConcurrentDictionary<string, long> _changes = new(StringComparer.Ordinal);

    public WalletsMenu(IDbContextFactory<ExchangePayDbContext> dbFactory, StoreChanges storeChanges, AccountCatalogues catalogues,
        StoreNames names, ExchangePayAssets assets, IBackgroundCatalogueReads background, RemovalState removal, TimeProvider time,
        ILogger<WalletsMenu> logger)
    {
        _dbFactory = dbFactory;
        _catalogues = catalogues;
        _names = names;
        _assets = assets;
        _background = background;
        _removal = removal;
        _time = time;
        _logger = logger;
        // The menu and what it listens to live as long as the server process: nothing is taken back.
        storeChanges.Changed += Forget;
    }

    /// <summary>How many stores have a menu in memory right now.</summary>
    public int KeptCount => _kept.Count;

    /// <summary>
    /// The store's accounts for the menu; null when there is nothing to show: no store, the plugin's data
    /// is being removed, or the read failed. A store without accounts gets a menu without lines.
    /// </summary>
    public async Task<WalletsMenuViewModel?> ReadAsync(StoreData? store, CancellationToken cancellationToken = default)
    {
        if (store is null || string.IsNullOrWhiteSpace(store.Id) || _removal.Begun)
            return null;
        var storeId = store.Id;
        try
        {
            var now = _time.GetUtcNow();
            if (_kept.TryGetValue(storeId, out var kept) && now - kept.At < Lifetime && now >= kept.At && MadeFrom(kept, store))
                return kept.Menu;

            var before = _changes.GetValueOrDefault(storeId);
            WalletsMenuViewModel? menu;
            try
            {
                // A turn like every page takes: the removal waits for a menu that is being read.
                using var turn = _removal.Enter();
                if (turn is null)
                    return null;
                menu = await BuildAsync(store, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Whoever asked has left: nobody looks at the menu, and nothing went wrong.
                return null;
            }
            catch (Exception exception)
            {
                // The error's own text stays out of the log: nobody has checked what it holds.
                _logger.LogWarning("Store {StoreId}: its exchange accounts could not be read for the menu ({Error})", storeId, exception.GetType().Name);
                menu = null;
            }
            if (_changes.GetValueOrDefault(storeId) == before)
                Keep(storeId, new Kept(menu, now, store.DerivationStrategies, store.StoreBlob));
            return menu;
        }
        catch (Exception exception)
        {
            // Nothing above is expected to end here. It is the menu of every page, so nothing may leave it either.
            _logger.LogWarning("Store {StoreId}: the menu's lines for its exchange accounts failed ({Error})", storeId, exception.GetType().Name);
            return null;
        }
    }

    /// <summary>One account of the store as the menu has it, for the account's own page; null when the menu has nothing on it.</summary>
    public async Task<MenuAccount?> FindAsync(StoreData? store, string? accountId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(accountId))
            return null;
        var menu = await ReadAsync(store, cancellationToken);
        return menu?.Accounts.FirstOrDefault(account => string.Equals(account.Id, accountId, StringComparison.Ordinal));
    }

    /// <summary>Drops what is in memory for a store, so that the next page reads it again.</summary>
    public void Forget(string storeId)
    {
        _changes.AddOrUpdate(storeId, 1, (_, n) => n + 1);
        _kept.TryRemove(storeId, out _);
    }

    /// <summary>
    /// True when the store still has the choice of assets the menu was made from. BTCPay Server keeps
    /// that choice with the store and saves it on pages of its own too, so it is compared, not listened for.
    /// </summary>
    private static bool MadeFrom(Kept kept, StoreData store) =>
        string.Equals(kept.Methods, store.DerivationStrategies, StringComparison.Ordinal) &&
        string.Equals(kept.Blob, store.StoreBlob, StringComparison.Ordinal);

    private void Keep(string storeId, Kept kept)
    {
        if (_kept.Count >= MostKept && !_kept.ContainsKey(storeId))
        {
            // What has run out goes first, and everything where that makes no room.
            foreach (var (id, old) in _kept)
            {
                if (kept.At - old.At >= Lifetime || kept.At < old.At)
                    _kept.TryRemove(id, out _);
            }
            if (_kept.Count >= MostKept)
                _kept.Clear();
        }
        _kept[storeId] = kept;
    }

    private async Task<WalletsMenuViewModel> BuildAsync(StoreData store, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Accounts.AsNoTracking()
            .Where(a => a.StoreId == store.Id)
            .OrderBy(a => a.Priority).ThenBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => new Row(a.Id, a.Exchange, a.Label, a.Role, a.Enabled, a.AuthFailedAt, a.MoneyKeyRefusedAt, a.LastError != null,
                a.LastErrorAt, a.LastReadAt, a.CatalogueAt))
            .ToListAsync(cancellationToken);
        // Most stores of a server have no exchange account: for them this one question is all.
        if (rows.Count == 0)
            return new WalletsMenuViewModel { StoreId = store.Id };

        // Payers are sent to receiving accounts only, so only their lists say something here.
        var lists = await _catalogues.OfAsync(db, rows.Where(row => row.Role == AccountRole.Receive).Select(row => row.Id), cancellationToken);
        var names = await _names.GetOrBuiltInAsync(store.Id, cancellationToken);
        // No account is handed over: what the store chose is asked here, not what its accounts offer.
        var configured = StoreAssets.Describe(store, _assets.All, [], names);
        return new WalletsMenuViewModel
        {
            StoreId = store.Id,
            Accounts = rows.Select(row => Account(row, lists.GetValueOrDefault(row.Id) ?? [], configured, names)).ToArray()
        };
    }

    private MenuAccount Account(Row row, IReadOnlyList<AssetNetwork> list, IReadOnlyList<StoreAsset> configured, NameBook names)
    {
        var lines = row.Role == AccountRole.Receive
            ? MenuLines.Of(list, configured, names, row.Enabled, row.AuthFailedAt is not null)
            : [];
        var failures = _background.FailuresOf(row.Id);
        var signs = new AccountSigns
        {
            Enabled = row.Enabled,
            Role = row.Role,
            AuthFailedAt = row.AuthFailedAt,
            MoneyKeyRefusedAt = row.MoneyKeyRefusedAt,
            HasError = row.HasError,
            LastErrorAt = row.LastErrorAt,
            LastReadAt = row.LastReadAt,
            CatalogueAt = row.CatalogueAt,
            BackgroundFailures = failures?.Count ?? 0,
            BackgroundFailedAt = failures?.LastAt,
            Open = lines.Count(line => line.State == MenuLineState.Open),
            Closed = lines.Count(line => line.State == MenuLineState.DepositsClosed)
        };
        return new MenuAccount
        {
            Id = row.Id,
            Label = row.Label,
            ExchangeName = ExchangeRegistry.Find(row.Exchange)?.DisplayName ?? row.Exchange,
            Role = row.Role,
            State = AccountHealth.Of(signs),
            Open = signs.Open,
            Closed = signs.Closed,
            BackgroundFailures = signs.BackgroundFailures,
            Lines = MenuLines.Fitting(lines, WalletsMenuViewModel.MostLines),
            LinesInAll = lines.Count
        };
    }
}
