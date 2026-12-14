using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Data;

/// <summary>
/// The id of this installation: one random 128-bit value, made once and kept in the plugin's database.
/// It becomes a part of every client id, so two BTCPay servers that use the same exchange account never
/// make the same client id, and a person can tell this server's requests apart at the exchange.
/// </summary>
public static class InstallationId
{
    /// <summary>The key of the row in PluginState.</summary>
    public const string Key = "installation-id";
    /// <summary>128 bits in base32 are 26 characters.</summary>
    public const int Length = 26;

    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    /// <summary>
    /// Reads the id, and makes it when this is the first time anybody asks. It uses a connection of its
    /// own, so the id stays even when the caller's transaction is rolled back: a second, different id
    /// would let two requests of one server look like the requests of two.
    /// </summary>
    public static async Task<string> GetOrCreateAsync(
        IDbContextFactory<ExchangePayDbContext> dbFactory, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var stored = await ReadAsync(db, cancellationToken);
        if (stored is null)
        {
            // Two server processes can ask for the first time at the same moment. Both offer a value, the
            // database keeps the one that came first, and both read that one.
            const string insert =
                $"INSERT INTO \"{ExchangePayConstants.DatabaseSchema}\".\"PluginState\" (\"Key\", \"Value\") " +
                "VALUES ({0}, {1}) ON CONFLICT (\"Key\") DO NOTHING";
            await db.Database.ExecuteSqlRawAsync(insert, [Key, NewValue()], cancellationToken);
            stored = await ReadAsync(db, cancellationToken);
        }
        // A value somebody wrote by hand must not reach a client id: an exchange takes letters and digits only.
        if (stored is null || !IsValid(stored))
            throw new InvalidOperationException(
                $"The row \"{Key}\" of the plugin's table PluginState does not hold an installation id.");
        return stored;
    }

    /// <summary>True for 26 characters out of the lower-case letters and the digits 2 to 7.</summary>
    public static bool IsValid(string value) =>
        value.Length == Length && value.All(c => Alphabet.Contains(c, StringComparison.Ordinal));

    private static Task<string?> ReadAsync(ExchangePayDbContext db, CancellationToken cancellationToken) =>
        db.PluginState.AsNoTracking().Where(s => s.Key == Key).Select(s => s.Value).SingleOrDefaultAsync(cancellationToken);

    private static string NewValue()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return ToBase32(bytes);
    }

    /// <summary>Five bits per character, the first bits first. The last character carries the three bits that are left.</summary>
    internal static string ToBase32(ReadOnlySpan<byte> bytes)
    {
        var text = new char[(bytes.Length * 8 + 4) / 5];
        var buffer = 0;
        var bits = 0;
        var at = 0;
        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                text[at++] = Alphabet[(buffer >> bits) & 31];
            }
            // Only the bits not yet written are kept, so the buffer never overflows.
            buffer &= (1 << bits) - 1;
        }
        if (bits > 0)
            text[at] = Alphabet[(buffer << (5 - bits)) & 31];
        return new string(text);
    }
}
