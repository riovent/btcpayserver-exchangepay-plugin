using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// The assets and networks of the exchange accounts, as they are stored: each account's list is a row of
/// its own, read here, written here, and kept in memory once it was read.
/// <para>
/// A list is long (an exchange names hundreds of networks) and is asked for on every invoice, once for
/// each asset the invoice can be paid in. Reading and parsing it each time would be most of the work of a
/// checkout. So the parsed list of an account is kept with the number its row had when it was read
/// (<see cref="AccountCatalogueData.Stamp"/>), and whoever asks again is answered from memory after one
/// short question to the database: is the number still the same. Every write makes the number one higher,
/// in whichever server process it happens, so a kept list is never used after the row changed.
/// </para>
/// </summary>
public sealed class AccountCatalogues(IDbContextFactory<ExchangePayDbContext> dbFactory)
{
    /// <summary>
    /// The lists of this many accounts are kept in memory at most. Above it the ones that were not asked
    /// for the longest are forgotten, and read again when somebody asks.
    /// </summary>
    public const int MostKept = 512;

    private const string Schema = ExchangePayConstants.DatabaseSchema;

    // Writes the list of an account that exists, whether it has a row yet or not, and counts the write.
    // The account's own row is read in the same statement: for an account that is gone nothing is written.
    private const string Write =
        $"INSERT INTO \"{Schema}\".\"AccountCatalogues\" AS c (\"AccountId\", \"Networks\", \"Stamp\") " +
        $"SELECT a.\"Id\", {{1}}::jsonb, 1 FROM \"{Schema}\".\"Accounts\" a WHERE a.\"Id\" = {{0}} " +
        "ON CONFLICT (\"AccountId\") DO UPDATE SET \"Networks\" = EXCLUDED.\"Networks\", \"Stamp\" = c.\"Stamp\" + 1";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed class Kept(long stamp, IReadOnlyList<AssetNetwork> networks)
    {
        public long Stamp => stamp;
        public IReadOnlyList<AssetNetwork> Networks => networks;
        /// <summary>The place in the order of all questions at which this list was last asked for.</summary>
        public long Used;
    }

    private readonly ConcurrentDictionary<string, Kept> _kept = new(StringComparer.Ordinal);
    private long _questions;

    /// <summary>How many accounts' lists are in memory now.</summary>
    public int KeptCount => _kept.Count;

    public static string Serialize(IEnumerable<AssetNetwork> networks) =>
        JsonSerializer.Serialize(networks, Json);

    /// <summary>The list a stored text holds. A text that is missing, empty or not a list is the empty list.</summary>
    public static IReadOnlyList<AssetNetwork> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            // The same list is handed to everyone who asks, so nobody may be able to change it.
            return JsonSerializer.Deserialize<AssetNetwork[]>(json, Json) is { Length: > 0 } networks ? Array.AsReadOnly(networks) : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The list of one account. Empty when none was read yet, and for an account that does not exist.</summary>
    public async Task<IReadOnlyList<AssetNetwork>> OfAsync(string accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await OfAsync(db, accountId, cancellationToken);
    }

    /// <summary>The list of one account, asked on the caller's connection.</summary>
    public async Task<IReadOnlyList<AssetNetwork>> OfAsync(ExchangePayDbContext db, string accountId, CancellationToken cancellationToken = default) =>
        (await OfAsync(db, [accountId], cancellationToken))[accountId];

    /// <summary>The lists of some accounts, by account id. Every id that was asked for has an entry.</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<AssetNetwork>>> OfAsync(IEnumerable<string> accountIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        var ids = accountIds.Distinct(StringComparer.Ordinal).ToArray();
        // A store without accounts costs the database nothing.
        if (ids.Length == 0)
            return new Dictionary<string, IReadOnlyList<AssetNetwork>>(StringComparer.Ordinal);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await OfAsync(db, ids, cancellationToken);
    }

    /// <summary>
    /// The lists of some accounts, asked on the caller's connection: at most one question for the numbers of
    /// the lists that are in memory, and one for the lists that are not, or no longer the ones in memory.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<AssetNetwork>>> OfAsync(ExchangePayDbContext db, IEnumerable<string> accountIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(accountIds);
        var lists = new Dictionary<string, IReadOnlyList<AssetNetwork>>(StringComparer.Ordinal);
        foreach (var id in accountIds)
            lists[id] = [];
        if (lists.Count == 0)
            return lists;

        var known = lists.Keys.Where(_kept.ContainsKey).ToArray();
        var toRead = lists.Keys.Except(known, StringComparer.Ordinal).ToList();
        if (known.Length > 0)
        {
            var stamps = await db.AccountCatalogues.AsNoTracking()
                .Where(c => known.Contains(c.AccountId))
                .Select(c => new { c.AccountId, c.Stamp })
                .ToDictionaryAsync(c => c.AccountId, c => c.Stamp, StringComparer.Ordinal, cancellationToken);
            foreach (var id in known)
            {
                if (!stamps.TryGetValue(id, out var stamp))
                    // The row went with its account.
                    _kept.TryRemove(id, out _);
                else if (_kept.TryGetValue(id, out var kept) && kept.Stamp == stamp)
                {
                    Volatile.Write(ref kept.Used, Interlocked.Increment(ref _questions));
                    lists[id] = kept.Networks;
                }
                else
                    toRead.Add(id);
            }
        }
        if (toRead.Count > 0)
        {
            var rows = await db.AccountCatalogues.AsNoTracking()
                .Where(c => toRead.Contains(c.AccountId))
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
                lists[row.AccountId] = Keep(row.AccountId, row.Stamp, Parse(row.Networks));
        }
        return lists;
    }

    /// <summary>
    /// The list of one account as the caller's transaction sees it, read from its row each time. For a
    /// decision that is made inside a transaction and must hold with what that transaction can see.
    /// </summary>
    internal static async Task<IReadOnlyList<AssetNetwork>> ReadAsync(ExchangePayDbContext db, string accountId, CancellationToken cancellationToken = default) =>
        Parse(await db.AccountCatalogues.AsNoTracking()
            .Where(c => c.AccountId == accountId)
            .Select(c => c.Networks)
            .FirstOrDefaultAsync(cancellationToken));

    /// <summary>
    /// Writes the list of an account on the caller's connection, in the caller's transaction when it has
    /// one, and makes the row's number one higher.
    /// </summary>
    /// <returns>False when the account does not exist (any more): nothing was written then.</returns>
    internal static async Task<bool> WriteAsync(ExchangePayDbContext db, string accountId, IEnumerable<AssetNetwork> networks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(networks);
        try
        {
            return await db.Database.ExecuteSqlRawAsync(Write, [accountId, Serialize(networks)], cancellationToken) == 1;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // The account was removed between the look at its row and the write of its list.
            return false;
        }
    }

    private IReadOnlyList<AssetNetwork> Keep(string accountId, long stamp, IReadOnlyList<AssetNetwork> networks)
    {
        var read = new Kept(stamp, networks) { Used = Interlocked.Increment(ref _questions) };
        // A transaction that began before the last write still reads the row of before. What it read is
        // right for it, and is not kept in the place of a newer list.
        _kept.AddOrUpdate(accountId, read, (_, kept) => kept.Stamp > stamp ? kept : read);
        if (_kept.Count > MostKept)
            foreach (var old in _kept.OrderBy(k => Volatile.Read(ref k.Value.Used)).Take(_kept.Count - MostKept * 3 / 4).ToArray())
                _kept.TryRemove(old);
        return networks;
    }
}
