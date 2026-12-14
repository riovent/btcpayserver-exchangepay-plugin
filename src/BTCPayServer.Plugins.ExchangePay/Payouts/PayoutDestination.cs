using System.Diagnostics.CodeAnalysis;
using BTCPayServer.Data;
using ExchangePay.Core.Catalog;

namespace BTCPayServer.Plugins.ExchangePay.Payouts;

/// <summary>
/// Where a payout from an exchange account goes: a network, an address and, where the
/// recipient needs one, a memo, written as <c>{network}:{address}</c> or <c>{network}:{address}?memo={memo}</c>.
/// Only the shape is checked here; the exchange checks the address when the withdrawal is requested.
/// </summary>
public sealed record PayoutDestination(string NetworkId, string Address, string? Memo) : IClaimDestination
{
    public const int MaxAddressLength = 200;
    public const int MaxMemoLength = 120;
    private const string MemoMark = "?memo=";

    public const string NoNetworkText = "Write the network before the address, for example tron:T...";
    public const string UnknownNetworkText = "{0} is not a network this server knows.";
    public const string NoAddressText = "The address is empty.";
    public const string AddressTooLongText = "The address is longer than 200 characters.";
    public const string AddressCharactersText = "The address contains spaces or control characters.";
    public const string OnlyMemoText = "Only a memo can follow the address, written as ?memo=...";
    public const string NotOfNetworkText = "This is not an address on {0}.";
    public const string MemoTooLongText = "The memo is longer than 120 characters.";
    public const string MemoCharactersText = "The memo contains control characters.";

    /// <summary>The networks whose addresses are 0x and 40 hexadecimal digits, and nothing else.</summary>
    public static IReadOnlySet<string> HexNetworks { get; } =
        new HashSet<string>(["ethereum", "bsc", "arbitrum", "optimism", "base", "polygon", "avalanche-c"], StringComparer.Ordinal);

    private const string Base58 = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";

    /// <summary>BTCPay refuses a second open claim with the same id anywhere on the server; two refunds to one address are fine.</summary>
    string? IClaimDestination.Id => null;

    /// <summary>The destination names no amount.</summary>
    public decimal? Amount => null;

    /// <summary>The canonical form: parsing it gives the same destination.</summary>
    public override string ToString() =>
        string.IsNullOrEmpty(Memo) ? $"{NetworkId}:{Address}" : $"{NetworkId}:{Address}{MemoMark}{Memo}";

    /// <summary>Reads a destination, or says in one sentence why it can't be read.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out PayoutDestination? destination, [NotNullWhen(false)] out string? error)
    {
        destination = null;
        var trimmed = text?.Trim() ?? string.Empty;
        var colon = trimmed.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0)
        {
            error = NoNetworkText;
            return false;
        }
        var networkText = trimmed[..colon].Trim();
        if (NetworkCatalog.Find(networkText) is not { } network)
        {
            error = string.Format(System.Globalization.CultureInfo.InvariantCulture, UnknownNetworkText, networkText);
            return false;
        }

        var rest = trimmed[(colon + 1)..];
        string? memo = null;
        var memoAt = rest.IndexOf(MemoMark, StringComparison.OrdinalIgnoreCase);
        if (memoAt >= 0)
        {
            memo = rest[(memoAt + MemoMark.Length)..];
            rest = rest[..memoAt];
        }

        var address = rest;
        if (address.Length == 0)
        {
            error = NoAddressText;
            return false;
        }
        if (address.Length > MaxAddressLength)
        {
            error = AddressTooLongText;
            return false;
        }
        if (address.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            error = AddressCharactersText;
            return false;
        }
        if (address.Contains('?', StringComparison.Ordinal))
        {
            error = OnlyMemoText;
            return false;
        }
        if (!FitsNetwork(network.Id, address))
        {
            error = string.Format(System.Globalization.CultureInfo.InvariantCulture, NotOfNetworkText, network.DisplayName);
            return false;
        }

        if (memo is not null)
        {
            if (memo.Length > MaxMemoLength)
            {
                error = MemoTooLongText;
                return false;
            }
            if (memo.Any(char.IsControl))
            {
                error = MemoCharactersText;
                return false;
            }
            if (memo.Length == 0)
                memo = null;
        }

        destination = new PayoutDestination(network.Id, address, memo);
        error = null;
        return true;
    }

    /// <summary>False only where the shape of the network's addresses is unmistakable and the address does not have it.</summary>
    public static bool FitsNetwork(string networkId, string address)
    {
        if (HexNetworks.Contains(networkId))
            return address.Length == 42 && address.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && address[2..].All(Uri.IsHexDigit);
        if (networkId == "tron")
            return address.Length == 34 && address[0] == 'T' && address.All(c => Base58.Contains(c, StringComparison.Ordinal));
        return true;
    }
}
