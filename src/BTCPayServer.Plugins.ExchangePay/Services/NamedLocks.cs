using System.Security.Cryptography;
using System.Text;
using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// The locks of this plugin that no row stands for. Each is a name, and whoever takes it holds it until the
/// transaction ends. The database knows such a lock by a number, and every name becomes its number here:
/// 64 bits of the name's SHA-256. The database's own hash of a text gives 32 bits: among some eighty
/// thousand names two then share a number more likely than not, and two names that share a number wait
/// for each other without having anything to do with each other.
/// </summary>
internal static class NamedLocks
{
    /// <summary>The number of a name. Only this plugin's names start the way the hashed text does.</summary>
    internal static long Id(string name) =>
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes("exchangepay|" + name)), 0);

    /// <summary>Waits for the lock and holds it until the transaction of <paramref name="db"/> ends.</summary>
    internal static Task TakeAsync(ExchangePayDbContext db, string name, CancellationToken cancellationToken)
    {
        var id = Id(name);
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({id})", cancellationToken);
    }

    /// <summary>Takes the lock when nobody holds it, and says whether it did. It does not wait.</summary>
    internal static Task<bool> TryTakeAsync(ExchangePayDbContext db, string name, CancellationToken cancellationToken)
    {
        var id = Id(name);
        return db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock({id}) AS \"Value\"").SingleAsync(cancellationToken);
    }
}
