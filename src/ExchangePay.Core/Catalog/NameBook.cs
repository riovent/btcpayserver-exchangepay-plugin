using System.Globalization;
using System.Text;

namespace ExchangePay.Core.Catalog;

/// <summary>Where a name that is shown comes from.</summary>
public enum NameSource
{
    /// <summary>The store's owner typed it.</summary>
    Owner,
    /// <summary>The list of one of the store's exchange accounts gives it.</summary>
    Exchange,
    /// <summary>The list that comes with the plugin.</summary>
    BuiltIn,
    /// <summary>Nothing names it, so its code is shown.</summary>
    Code
}

/// <summary>A name to show and where it comes from.</summary>
public readonly record struct ResolvedName(string Text, NameSource Source);

/// <summary>What a store's owner set by hand for one network. A part that is null is left as it is.</summary>
/// <param name="Name">The name to show for the network.</param>
/// <param name="TxUrl">Address of a block explorer's transaction page, with {0} for the transaction id.</param>
/// <param name="Memo">Whether a deposit needs a memo or tag when no exchange account says.</param>
public sealed record NetworkNameOverride(string? Name = null, string? TxUrl = null, bool? Memo = null)
{
    public bool IsEmpty => Name is null && TxUrl is null && Memo is null;
}

/// <summary>
/// The names one store shows for assets and networks. A name is taken from the first of these that has one:
/// what the store's owner typed, what the store's exchange accounts call it, the list that comes with the
/// plugin, and at last the code itself. The owner can ask for the plugin's list before the exchanges' names.
/// Holds no account data and never changes after it was built.
/// </summary>
public sealed class NameBook
{
    /// <summary>No name that is kept or shown is longer.</summary>
    public const int MaxNameLength = 60;
    public const int MaxTxUrlLength = 200;
    public const string TxPlaceholder = "{0}";

    private readonly AssetCatalog? _assets;
    private readonly Dictionary<string, string> _ownerAssets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, NetworkNameOverride> _ownerNetworks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _exchangeAssets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _exchangeNetworks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _listedNetworks = new(StringComparer.Ordinal);

    /// <summary>The plugin's own list and nothing else: for places that know no store.</summary>
    public static NameBook BuiltIn { get; } = new();

    /// <param name="assets">The assets of this server, for their built-in names.</param>
    /// <param name="catalogues">
    /// What each exchange account of the store lists, in the order of the accounts: the first account that
    /// names something gives the name.
    /// </param>
    /// <param name="assetNames">The owner's names of assets, by asset code.</param>
    /// <param name="networks">What the owner set for networks, by canonical network id.</param>
    /// <param name="preferBuiltIn">True puts the plugin's list before the exchanges' names.</param>
    public NameBook(
        AssetCatalog? assets = null,
        IEnumerable<IReadOnlyList<AssetNetwork>>? catalogues = null,
        IReadOnlyDictionary<string, string>? assetNames = null,
        IReadOnlyDictionary<string, NetworkNameOverride>? networks = null,
        bool preferBuiltIn = false)
    {
        _assets = assets;
        PreferBuiltIn = preferBuiltIn;
        foreach (var (code, name) in assetNames ?? new Dictionary<string, string>())
        {
            if (!string.IsNullOrWhiteSpace(code) && Clean(name) is { } text)
                _ownerAssets[code.Trim()] = text;
        }
        foreach (var (id, set) in networks ?? new Dictionary<string, NetworkNameOverride>())
        {
            if (string.IsNullOrWhiteSpace(id) || set is null)
                continue;
            var kept = new NetworkNameOverride(Clean(set.Name), TxUrlError(set.TxUrl) is null ? NullIfBlank(set.TxUrl) : null, set.Memo);
            if (!kept.IsEmpty)
                _ownerNetworks[id.Trim()] = kept;
        }
        foreach (var catalogue in catalogues ?? [])
        {
            foreach (var entry in catalogue ?? [])
            {
                if (entry is null || string.IsNullOrEmpty(entry.Asset) || string.IsNullOrEmpty(entry.NetworkId))
                    continue;
                _listedNetworks.Add(entry.NetworkId);
                if (!_exchangeAssets.ContainsKey(entry.Asset) && AssetNameOf(entry) is { } assetName)
                    _exchangeAssets[entry.Asset] = assetName;
                if (!_exchangeNetworks.ContainsKey(entry.NetworkId) && NetworkNameOf(entry) is { } networkName)
                    _exchangeNetworks[entry.NetworkId] = networkName;
            }
        }
    }

    /// <summary>True when the plugin's list comes before the exchanges' names.</summary>
    public bool PreferBuiltIn { get; }

    // ---- Assets --------------------------------------------------------------------------------

    /// <summary>The name to show for an asset.</summary>
    public string Asset(string code) => AssetName(code).Text;

    /// <summary>The name to show for an asset, and where it comes from.</summary>
    public ResolvedName AssetName(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        var key = code.Trim();
        if (_ownerAssets.TryGetValue(key, out var own))
            return new ResolvedName(own, NameSource.Owner);
        var exchange = ExchangeAssetName(key);
        var builtIn = BuiltInAssetName(key);
        if (PreferBuiltIn && builtIn is not null)
            return new ResolvedName(builtIn, NameSource.BuiltIn);
        if (exchange is not null)
            return new ResolvedName(exchange, NameSource.Exchange);
        if (builtIn is not null)
            return new ResolvedName(builtIn, NameSource.BuiltIn);
        return new ResolvedName(key.ToUpperInvariant(), NameSource.Code);
    }

    /// <summary>The codes of the assets the store's owner named.</summary>
    public IReadOnlyCollection<string> OwnerAssetCodes => _ownerAssets.Keys;

    /// <summary>What the store's owner typed for the asset, if anything.</summary>
    public string? OwnerAssetName(string code) => _ownerAssets.GetValueOrDefault(code.Trim());

    /// <summary>What the first exchange account that names the asset calls it. Null when none does.</summary>
    public string? ExchangeAssetName(string code) => _exchangeAssets.GetValueOrDefault(code.Trim());

    /// <summary>
    /// The asset's name in the plugin's list. Null when the list has none, or only the code again. A name
    /// that differs from the code in nothing but its letters' case ("Pepe", "Dai") is the list's name all
    /// the same: that is how the asset is written.
    /// </summary>
    public string? BuiltInAssetName(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (_assets?.Find(code.Trim()) is not { } asset)
            return null;
        var name = Clean(asset.Name);
        return name is null || string.Equals(name, asset.Code, StringComparison.Ordinal) ? null : name;
    }

    /// <summary>
    /// The name an exchange's entry gives its asset, when that is a name: an exchange that repeats the code
    /// in its name field (Bybit does) has named nothing.
    /// </summary>
    public static string? AssetNameOf(AssetNetwork entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var name = Clean(entry.AssetName);
        if (name is null || SameText(name, entry.Asset) || SameText(name, entry.ExchangeAsset))
            return null;
        return name;
    }

    // ---- Networks ------------------------------------------------------------------------------

    /// <summary>The name to show for a network.</summary>
    /// <param name="networkId">Canonical network id.</param>
    /// <param name="hint">
    /// What the exchange called the network where this was recorded. Used only for a network that neither
    /// the store's accounts nor the plugin's list know any more.
    /// </param>
    public string Network(string networkId, string? hint = null) => NetworkName(networkId, hint).Text;

    /// <summary>The name to show for a network, and where it comes from.</summary>
    public ResolvedName NetworkName(string networkId, string? hint = null)
    {
        ArgumentNullException.ThrowIfNull(networkId);
        if (_ownerNetworks.TryGetValue(networkId, out var own) && own.Name is { } ownName)
            return new ResolvedName(ownName, NameSource.Owner);
        var exchange = ExchangeNetworkName(networkId);
        var builtIn = BuiltInNetworkName(networkId);
        if (PreferBuiltIn && builtIn is not null)
            return new ResolvedName(builtIn, NameSource.BuiltIn);
        if (exchange is not null)
            return new ResolvedName(exchange, NameSource.Exchange);
        if (builtIn is not null)
            return new ResolvedName(builtIn, NameSource.BuiltIn);
        if (Clean(hint) is { } hinted)
            return new ResolvedName(hinted, NameSource.Exchange);
        return new ResolvedName(NetworkCatalog.DisplayName(networkId), NameSource.Code);
    }

    /// <summary>The ids of the networks the store's exchange accounts list, named by them or not.</summary>
    public IReadOnlyCollection<string> ListedNetworkIds => _listedNetworks;

    /// <summary>The ids of the networks the store's owner set something for.</summary>
    public IReadOnlyCollection<string> OwnerNetworkIds => _ownerNetworks.Keys;

    /// <summary>What the store's owner set for the network, if anything.</summary>
    public NetworkNameOverride? OwnerNetwork(string networkId) => _ownerNetworks.GetValueOrDefault(networkId);

    /// <summary>What the first exchange account that names the network calls it. Null when none does.</summary>
    public string? ExchangeNetworkName(string networkId) => _exchangeNetworks.GetValueOrDefault(networkId);

    /// <summary>The network's name in the plugin's list. Null for a network the list does not know.</summary>
    public static string? BuiltInNetworkName(string networkId) =>
        NetworkCatalog.IsKnown(networkId) ? NetworkCatalog.DisplayName(networkId) : null;

    /// <summary>
    /// The name an exchange's entry gives its network, when that is a name of its own. For a network the
    /// plugin's list knows, an exchange that only repeats a code or a short name the list already has for
    /// that network ("ERC20", "TRX") has said nothing the fuller built-in name ("Ethereum (ERC20)") does not
    /// say better. For a network the list does not know, the exchange's word is all there is, down to its code.
    /// </summary>
    public static string? NetworkNameOf(AssetNetwork entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var name = Clean(entry.ChainName);
        if (NetworkCatalog.Find(entry.NetworkId) is not { } known || known.Id != entry.NetworkId)
            return name ?? Clean(entry.Chain);
        if (name is null || SameText(name, entry.Chain) || SameText(name, entry.Asset) || SameText(name, entry.ExchangeAsset))
            return null;
        if (SameText(name, known.Name) || SameText(name, known.Label) || SameText(name, known.DisplayName))
            return null;
        // The canonical id or a name every exchange uses for this network.
        return NetworkCatalog.Find(name)?.Id == known.Id ? null : name;
    }

    // ---- Memo ----------------------------------------------------------------------------------

    /// <summary>
    /// Whether a deposit on the network needs a memo or tag when no exchange account says: what the owner
    /// set, otherwise what the plugin's list says. An exchange that does say is always believed first.
    /// </summary>
    public bool MemoWhenExchangeIsSilent(string networkId)
    {
        if (_ownerNetworks.TryGetValue(networkId, out var own) && own.Memo is { } memo)
            return memo;
        return BuiltInMemo(networkId);
    }

    /// <summary>Whether the plugin's list says that a deposit on the network needs a memo or tag.</summary>
    public static bool BuiltInMemo(string networkId) =>
        NetworkCatalog.Find(networkId) is { } known && known.Id == networkId && known.HasMemo;

    // ---- Block explorer ------------------------------------------------------------------------

    /// <summary>The transaction page of the network's block explorer, with {0} for the id. Null when none is known.</summary>
    public string? TxUrl(string networkId)
    {
        if (_ownerNetworks.TryGetValue(networkId, out var own) && own.TxUrl is { } url)
            return url;
        return BuiltInTxUrl(networkId);
    }

    public static string? BuiltInTxUrl(string networkId) =>
        NetworkCatalog.Find(networkId) is { } known && known.Id == networkId && TxUrlError(known.TxUrl) is null ? known.TxUrl : null;

    /// <summary>
    /// The page of one transaction, or null when the network has no explorer or the id is not one a block
    /// explorer could know: exchanges also put their own words there ("Internal transfer 123").
    /// </summary>
    public string? TxLink(string? networkId, string? txId) =>
        string.IsNullOrEmpty(networkId) ? null : TxLinkOf(TxUrl(networkId), txId);

    /// <summary>
    /// The same on the explorer that comes with the plugin, for a place that has no store's book at hand.
    /// </summary>
    public static string? BuiltInTxLink(string? networkId, string? txId) =>
        string.IsNullOrEmpty(networkId) ? null : TxLinkOf(BuiltInTxUrl(networkId), txId);

    private static string? TxLinkOf(string? template, string? txId) =>
        template is null || !IsTransactionId(txId)
            ? null
            : template.Replace(TxPlaceholder, Uri.EscapeDataString(txId!.Trim()), StringComparison.Ordinal);

    /// <summary>True for text that looks like an id of a transaction on a chain: one word of letters and digits.</summary>
    public static bool IsTransactionId(string? txId)
    {
        if (txId is null)
            return false;
        var text = txId.Trim();
        return text.Length is >= 16 and <= 128 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    /// <summary>
    /// What is wrong with an explorer address, in words a merchant can act on. Null when it can be used,
    /// and also when there is none.
    /// </summary>
    public static string? TxUrlError(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
            return null;
        var text = template.Trim();
        if (text.Length > MaxTxUrlLength)
            return $"A block explorer address can have at most {MaxTxUrlLength} characters.";
        if (!text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "A block explorer address must start with https://.";
        var at = text.IndexOf(TxPlaceholder, StringComparison.Ordinal);
        if (at < 0 || text.IndexOf(TxPlaceholder, at + TxPlaceholder.Length, StringComparison.Ordinal) >= 0)
            return "A block explorer address must hold {0} once, where the transaction id goes.";
        var rest = text.Replace(TxPlaceholder, "", StringComparison.Ordinal);
        if (rest.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '{' or '}' or '"' or '\'' or '<' or '>' or '\\' or '`'))
            return "A block explorer address can't hold spaces, quotes, brackets or backslashes.";
        // The id must not be able to change which site the link goes to.
        var hostEnd = text.IndexOf('/', "https://".Length);
        if (hostEnd < 0 || at < hostEnd)
            return "A block explorer address must hold {0} after the site's name, for example https://example.com/tx/{0}.";
        if (!Uri.TryCreate(text.Replace(TxPlaceholder, "0", StringComparison.Ordinal), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
            return "This is not an address a browser can open.";
        return null;
    }

    // ---- Text ----------------------------------------------------------------------------------

    /// <summary>
    /// A name made safe to keep and to show: one line, single spaces, no control or invisible characters,
    /// at most <see cref="MaxNameLength"/> characters. Null when nothing is left.
    /// </summary>
    public static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var sb = new StringBuilder(Math.Min(text.Length, MaxNameLength));
        var gap = false;
        foreach (var c in text)
        {
            if (sb.Length >= MaxNameLength)
                break;
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                gap = sb.Length > 0;
                continue;
            }
            // Invisible and direction-changing characters, private-use and unassigned ones, and halves of
            // a pair: none of them belongs in a name, and some can make a name read as another.
            if (char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            if (gap)
            {
                if (sb.Length + 1 >= MaxNameLength)
                    break;
                sb.Append(' ');
                gap = false;
            }
            sb.Append(c);
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    /// <summary>
    /// A code, an id or an address an exchange sent, made safe to show: no spaces, no control or invisible
    /// characters, and no longer than <paramref name="max"/>. Null when nothing is left.
    /// </summary>
    public static string? Printable(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var kept = new string(text.Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c) &&
                                              char.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.Surrogate
                                                  or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                                                  or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            .Take(max).ToArray());
        return kept.Length == 0 ? null : kept;
    }

    private static bool SameText(string a, string? b) =>
        !string.IsNullOrWhiteSpace(b) && string.Equals(a, b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
