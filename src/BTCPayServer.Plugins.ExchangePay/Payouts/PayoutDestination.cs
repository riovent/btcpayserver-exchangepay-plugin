using System.Diagnostics.CodeAnalysis;
using BTCPayServer.Data;
using ExchangePay.Core.Catalog;

namespace BTCPayServer.Plugins.ExchangePay.Payouts;

/// <summary>
/// Where a payout from an exchange account goes: a network, an address and, where the
/// recipient needs one, a memo, written as <c>{network}:{address}</c> or <c>{network}:{address}?memo={memo}</c>.
/// What is checked here is what can be checked without asking anybody: plain characters, the shape where a
/// network's addresses have one, and the check an address carries in itself. The exchange checks the
/// address again when the withdrawal is requested.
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
    public const string AddressCharactersText = "The address contains spaces or characters that are not plain letters, digits or signs.";
    public const string OnlyMemoText = "Only a memo can follow the address, written as ?memo=...";
    public const string NotOfNetworkText = "This is not an address on {0}.";
    public const string MemoTooLongText = "The memo is longer than 120 characters.";
    public const string MemoCharactersText = "The memo contains characters that are not plain letters, digits, signs or spaces.";
    public const string ChecksumText = "This address does not pass its own check: at least one of its characters is wrong.";
    public const string MemoAfterColonText = "A memo is written after the address as ?memo=..., not after a colon.";

    /// <summary>The networks whose addresses are 0x and 40 hexadecimal digits, and nothing else.</summary>
    public static IReadOnlySet<string> HexNetworks { get; } =
        new HashSet<string>(["ethereum", "bsc", "arbitrum", "optimism", "base", "polygon", "avalanche-c"], StringComparer.Ordinal);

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
        // Every address format of every network is plain ASCII. A letter of another alphabet, a character
        // that turns the reading direction or one that takes no room would let the page a person confirms
        // on show something else than what is sent.
        if (!address.All(c => c is > ' ' and < (char)127))
        {
            error = AddressCharactersText;
            return false;
        }
        if (address.Contains('?', StringComparison.Ordinal))
        {
            error = OnlyMemoText;
            return false;
        }
        // On a network that takes memos, at least one exchange reads what follows a colon as the memo: the
        // destination would then name a memo it does not show as one. None of these networks has a colon
        // in its addresses, but for TON's raw form.
        if (network.HasMemo && address.Contains(':', StringComparison.Ordinal) && !(network.Id == "ton" && IsRawTon(address)))
        {
            error = MemoAfterColonText;
            return false;
        }
        if (!FitsNetwork(network.Id, address))
        {
            error = string.Format(System.Globalization.CultureInfo.InvariantCulture, NotOfNetworkText, network.DisplayName);
            return false;
        }
        if (!PassesItsOwnCheck(network.Id, address))
        {
            error = ChecksumText;
            return false;
        }

        if (memo is not null)
        {
            // A memo is compared letter for letter by whoever receives the funds: a space taken along from
            // a copy is a memo nobody has.
            memo = memo.Trim();
            if (memo.Length > MaxMemoLength)
            {
                error = MemoTooLongText;
                return false;
            }
            if (!memo.All(c => c is >= ' ' and < (char)127))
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
            return AddressText.IsHex(address);
        if (networkId == "tron")
            return AddressText.IsTronShape(address);
        return true;
    }

    /// <summary>TON's raw form: the workchain, a colon and 64 hexadecimal digits.</summary>
    private static bool IsRawTon(string address)
    {
        var colon = address.IndexOf(':', StringComparison.Ordinal);
        return address.AsSpan(0, Math.Max(colon, 0)) is "0" or "-1"
               && address.Length - colon - 1 == 64
               && address.AsSpan(colon + 1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
    }

    /// <summary>
    /// False when the address carries a check in itself and does not pass it: a Tron address always does,
    /// and an address of 0x and forty hexadecimal digits does on whatever network it is written for, as
    /// soon as it mixes capital and small letters. Written in letters of one case it carries none.
    /// </summary>
    public static bool PassesItsOwnCheck(string networkId, string address)
    {
        if (networkId == "tron")
            return AddressText.TronHolds(address);
        return !AddressText.IsHex(address) || AddressText.HexHolds(address);
    }
}
