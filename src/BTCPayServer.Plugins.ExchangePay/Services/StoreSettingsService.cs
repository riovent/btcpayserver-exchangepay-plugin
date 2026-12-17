using System.Collections.Concurrent;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// The store-wide plugin settings. Read on every invoice, so the last value of each store is kept in memory.
/// What is kept is replaced by every save in this process and is never older than <see cref="Lifetime"/>:
/// another server process on the same database saves too, and tells nobody here.
/// </summary>
public sealed class StoreSettingsService(IDbContextFactory<ExchangePayDbContext> dbFactory, TimeProvider time)
{
    /// <summary>
    /// How long what is kept of a store is used without a look at the database. A save in this process is
    /// kept at once; a save by another server process is seen after this time at the latest. The price is
    /// one read by the store's id every half minute for a store that is in use.
    /// </summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    /// <param name="Json">The settings in their one spelling, to tell whether a later read found others.</param>
    private sealed record Kept(ExchangePayStoreSettings Settings, string Json, DateTimeOffset At);

    private readonly ConcurrentDictionary<string, Kept> _cache = new(StringComparer.Ordinal);
    // Counts the saves and forgets of each store in this process, so that a read that was under way while
    // the store's settings were saved does not put its older value back over the newer one.
    private readonly Dictionary<string, long> _changes = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>
    /// Raised with the store's id after its settings were written or what is in memory was forgotten, and
    /// when a look at the database finds that another server process has saved others.
    /// </summary>
    public event Action<string>? Changed;

    /// <summary>The settings of a store; the defaults when it never saved any. The caller gets its own copy.</summary>
    public async Task<ExchangePayStoreSettings> GetAsync(string storeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        return (await CachedAsync(storeId, cancellationToken)).Copy();
    }

    /// <summary>
    /// The settings of a store as they hold for one of its accounts: the store's values, over them the
    /// values of the account's exchange, over those the account's own
    /// (<see cref="ExchangePayStoreSettings.EffectiveFor"/>). For reading: the result is never saved.
    /// </summary>
    /// <param name="exchange">The id of the account's exchange.</param>
    /// <param name="accountId">The account's id; null for the values of the exchange alone.</param>
    public async Task<ExchangePayStoreSettings> GetForAccountAsync(string storeId, string? exchange, string? accountId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        return (await CachedAsync(storeId, cancellationToken)).EffectiveFor(exchange, accountId);
    }

    /// <summary>What is kept in memory for a store. Never handed out: every caller gets a copy of its own.</summary>
    private async Task<ExchangePayStoreSettings> CachedAsync(string storeId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        _cache.TryGetValue(storeId, out var kept);
        // Also not used: something kept at a time that has not come yet, after the server's clock was set back.
        if (kept is not null && now - kept.At < Lifetime && now >= kept.At)
            return kept.Settings;

        var before = ChangesOf(storeId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var json = await db.StoreSettings.AsNoTracking()
            .Where(s => s.StoreId == storeId).Select(s => s.Settings)
            .FirstOrDefaultAsync(cancellationToken);
        var settings = ExchangePayStoreSettings.Parse(json);
        var read = new Kept(settings, settings.ToJson(), now);
        lock (_gate)
        {
            // Saved or forgotten here while the database was asked: what was read may be the older value.
            // The newer one is used when it is kept, and what was read is handed out this once otherwise.
            if (_changes.GetValueOrDefault(storeId) != before)
                return _cache.TryGetValue(storeId, out var newer) ? newer.Settings : settings;
            _cache[storeId] = read;
        }
        // Another server process saved since the last look: whoever keeps something that was built from
        // the settings is told, as after a save here.
        if (kept is not null && !string.Equals(kept.Json, read.Json, StringComparison.Ordinal))
            Changed?.Invoke(storeId);
        return settings;
    }

    private long ChangesOf(string storeId)
    {
        lock (_gate)
            return _changes.GetValueOrDefault(storeId);
    }

    /// <summary>
    /// Saves the settings when they are valid. The settlement part is kept as it is stored, whatever
    /// <paramref name="settings"/> holds: it has a save of its own, because switching it on also starts a new
    /// ledger, and a copy read before that save must not undo it. The names are kept the same way: their
    /// page saves them, and a settings page that was opened before must not bring old names back. So are
    /// the values exchanges and accounts have of their own.
    /// </summary>
    /// <returns>What is wrong with them; empty when they were saved.</returns>
    /// <exception cref="ArgumentException">The settings are the ones that hold for one account, not the store's.</exception>
    public async Task<IReadOnlyList<string>> SaveAsync(string storeId, ExchangePayStoreSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.IsEffective)
            throw new ArgumentException("The settings as they hold for one account are not the store's and can't be saved as them.", nameof(settings));
        var errors = settings.Validate();
        if (errors.Count > 0)
            return errors;
        var toSave = settings.AsStored();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var json = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var stored = await LockAsync(db, storeId, cancellationToken);
            toSave.Settlement = stored.Settings.Settlement;
            toSave.Names = stored.Settings.Names;
            toSave.Overrides = stored.Settings.Overrides;
            var written = toSave.ToJson();
            await WriteAsync(db, storeId, written, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return written;
        });
        Remember(storeId, json);
        return [];
    }

    /// <summary>
    /// Saves the names the store's owner gave assets and networks, when they are valid, and nothing else:
    /// every other setting stays as it is stored.
    /// </summary>
    /// <returns>What is wrong with them; empty when they were saved.</returns>
    public async Task<IReadOnlyList<string>> SaveNamesAsync(string storeId, NameSettings names, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentNullException.ThrowIfNull(names);
        var errors = names.Validate();
        if (errors.Count > 0)
            return errors;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var json = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var stored = await LockAsync(db, storeId, cancellationToken);
            // Through the document's own text, so that what is kept is a copy and is brought to its one
            // spelling the way a read from the database is.
            stored.Settings.Names = names;
            var written = stored.Settings.AsStored().ToJson();
            await WriteAsync(db, storeId, written, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return written;
        });
        Remember(storeId, json);
        return [];
    }

    /// <summary>
    /// Changes the stored names under the hold of the store's row and saves the result when it is valid.
    /// For a page that shows a part of the names: what it did not show stays, also when somebody else
    /// saved another part in between.
    /// </summary>
    /// <returns>What is wrong with the result; empty when it was saved.</returns>
    public async Task<IReadOnlyList<string>> ChangeNamesAsync(string storeId, Action<NameSettings> change, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var (errors, json) = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var stored = await LockAsync(db, storeId, cancellationToken);
            change(stored.Settings.Names);
            var wrong = stored.Settings.Names.Validate();
            if (wrong.Count > 0)
                return (wrong, (string?)null);
            var written = stored.Settings.AsStored().ToJson();
            await WriteAsync(db, storeId, written, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ((IReadOnlyList<string>)[], written);
        });
        if (json is not null)
            Remember(storeId, json);
        return errors;
    }

    /// <summary>
    /// Changes the values exchanges and accounts have of their own, under the hold of the store's row, and
    /// saves the result when it is valid. Nothing else of the settings changes, also when somebody else
    /// saved another part in between.
    /// </summary>
    /// <param name="change">Changes the stored values.</param>
    /// <param name="check">
    /// What is wrong with the changed values. Without it every stored value is judged
    /// (<see cref="SettingOverrides.Validate()"/>); a page that changes the values of one exchange or one
    /// account judges those, and what only this server can know, for example whether an asset exists on it.
    /// </param>
    /// <returns>What is wrong with the result; empty when it was saved.</returns>
    public async Task<IReadOnlyList<string>> ChangeOverridesAsync(string storeId, Action<SettingOverrides> change,
        Func<SettingOverrides, IReadOnlyList<string>>? check = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var (errors, json) = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var stored = await LockAsync(db, storeId, cancellationToken);
            change(stored.Settings.Overrides);
            // An account that is gone takes its values with it. The accounts are read under the hold of the
            // store's row: values for an account can only be saved after the account exists, and that save
            // waits for this one.
            var accountIds = await db.Accounts.AsNoTracking().Where(a => a.StoreId == storeId).Select(a => a.Id).ToListAsync(cancellationToken);
            stored.Settings.Overrides.Prune(accountIds.ToHashSet(StringComparer.Ordinal));
            // Judged as they were changed, before anything is tidied: what tidying drops must not get lost
            // without a word.
            var wrong = (check ?? (overrides => overrides.Validate()))(stored.Settings.Overrides).ToList();
            if (wrong.Count > 0)
                return ((IReadOnlyList<string>)wrong, (string?)null);
            stored.Settings.Overrides.Normalize();
            var written = stored.Settings.AsStored().ToJson();
            // Nothing changed: nothing is written, and nobody is told that the settings changed.
            if (written == ExchangePayStoreSettings.Parse(stored.Json).ToJson())
                return ((IReadOnlyList<string>)[], (string?)null);
            await WriteAsync(db, storeId, written, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ((IReadOnlyList<string>)[], written);
        });
        if (json is not null)
            Remember(storeId, json);
        return errors;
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
    internal void Remember(string storeId, string json)
    {
        var settings = ExchangePayStoreSettings.Parse(json);
        lock (_gate)
        {
            _changes[storeId] = _changes.GetValueOrDefault(storeId) + 1;
            _cache[storeId] = new Kept(settings, settings.ToJson(), time.GetUtcNow());
        }
        Changed?.Invoke(storeId);
    }

    /// <summary>Forgets what is in memory, for when the row was changed by something else.</summary>
    public void Invalidate(string storeId)
    {
        lock (_gate)
        {
            _changes[storeId] = _changes.GetValueOrDefault(storeId) + 1;
            _cache.TryRemove(storeId, out _);
        }
        Changed?.Invoke(storeId);
    }
}
