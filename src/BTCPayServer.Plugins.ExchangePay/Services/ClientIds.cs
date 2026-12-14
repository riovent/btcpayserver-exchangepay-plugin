using System.Security.Cryptography;
using BTCPayServer.Plugins.ExchangePay.Data;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// The client ids of the requests that move money. One id names one request for
/// good: it is made when the row of the request is inserted, the database refuses it for a second row, and
/// the plugin never sends a request a second time under it or under another.
/// </summary>
public static class ClientIds
{
    /// <summary>What every client id of this plugin starts with.</summary>
    public const string Prefix = "ep";
    /// <summary>How much of the installation id a client id carries.</summary>
    public const int InstallationPart = 8;
    /// <summary>Random characters: 110 bits.</summary>
    public const int RandomPart = 22;
    /// <summary>The contract of the money requests allows letters and digits, at most 32.</summary>
    public const int Length = 32;

    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    /// <summary>A new client id for a request of this installation.</summary>
    public static string New(string installationId)
    {
        if (!InstallationId.IsValid(installationId))
            throw new ArgumentException("Not an installation id.", nameof(installationId));
        Span<char> random = stackalloc char[RandomPart];
        for (var i = 0; i < random.Length; i++)
            random[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return string.Concat(Prefix, installationId.AsSpan(0, InstallationPart), random);
    }

    /// <summary>True for an id <see cref="New"/> can make.</summary>
    public static bool IsValid(string value) =>
        value.Length == Length &&
        value.StartsWith(Prefix, StringComparison.Ordinal) &&
        value.AsSpan(Prefix.Length).IndexOfAnyExcept(Alphabet) < 0;
}
