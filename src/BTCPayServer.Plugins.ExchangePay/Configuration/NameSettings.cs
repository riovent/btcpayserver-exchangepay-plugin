using ExchangePay.Core.Catalog;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Configuration;

/// <summary>What a store's owner set by hand for one network. A part that is not set is left out.</summary>
public sealed class NetworkNameSettings
{
    /// <summary>The name to show for the network.</summary>
    public string? Name { get; set; }

    /// <summary>Address of a block explorer's transaction page, with {0} where the transaction id goes.</summary>
    public string? TxUrl { get; set; }

    /// <summary>Whether a deposit needs a memo or tag, for when no exchange account says.</summary>
    public bool? Memo { get; set; }

    /// <summary>Parts written by a newer version are kept when an older one saves.</summary>
    [JsonExtensionData]
    public IDictionary<string, JToken>? AdditionalData { get; set; }

    [JsonIgnore]
    public bool IsEmpty => Name is null && TxUrl is null && Memo is null && AdditionalData is not { Count: > 0 };

    /// <summary>A copy that shares nothing with this one.</summary>
    internal NetworkNameSettings Copy()
    {
        var copy = (NetworkNameSettings)MemberwiseClone();
        copy.AdditionalData = UnknownSettings.Copy(AdditionalData);
        return copy;
    }
}

/// <summary>
/// The names a store shows for assets and networks, where its owner wants other ones than the exchanges
/// and the plugin's own list give. Part of the store's settings document, under <c>Names</c>. Empty by
/// default: then every name comes from the store's exchange accounts, and from the plugin's list where no
/// account gives one. Only the page "Names" writes them; a save of the store's other settings keeps them
/// as they are stored.
/// </summary>
public sealed class NameSettings
{
    /// <summary>How many assets and how many networks a store can name by hand.</summary>
    public const int MaxEntries = 500;
    public const int MaxNetworkIdLength = 64;

    /// <summary>True shows the plugin's own names before the names the exchanges give.</summary>
    public bool PreferBuiltIn { get; set; }

    /// <summary>The owner's name of an asset, by asset code.</summary>
    public Dictionary<string, string> Assets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the owner set for a network, by canonical network id.</summary>
    public Dictionary<string, NetworkNameSettings> Networks { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Settings written by a newer version are kept when an older one saves.</summary>
    [JsonExtensionData]
    public IDictionary<string, JToken>? AdditionalData { get; set; }

    /// <summary>A copy that shares nothing with these names: whoever has it may change it.</summary>
    internal NameSettings Copy()
    {
        var copy = (NameSettings)MemberwiseClone();
        copy.Assets = new Dictionary<string, string>(Assets, Assets.Comparer);
        var networks = new Dictionary<string, NetworkNameSettings>(Networks.Count, Networks.Comparer);
        foreach (var (id, network) in Networks)
            networks[id] = network?.Copy()!;
        copy.Networks = networks;
        copy.AdditionalData = UnknownSettings.Copy(AdditionalData);
        return copy;
    }

    internal const string NameTooLongText = "A name can have at most 60 characters.";
    internal const string TooManyAssetsText = "A store can name at most 500 assets by hand.";
    internal const string TooManyNetworksText = "A store can change at most 500 networks by hand.";

    internal static string UnknownAssetCodeText(string code) =>
        $"\"{Short(code)}\" is not an asset code: 1 to {AssetCatalog.MaxCodeLength} letters or digits, starting with a letter.";

    internal static string UnknownNetworkIdText(string id) =>
        $"\"{Short(id)}\" is not the id of a network: lower case letters, digits and dashes.";

    /// <summary>What is wrong with the values, in words a merchant can act on. Empty when all is well.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        var assets = Assets ?? [];
        var networks = Networks ?? [];
        if (assets.Count > MaxEntries)
            errors.Add(TooManyAssetsText);
        if (networks.Count > MaxEntries)
            errors.Add(TooManyNetworksText);
        foreach (var (code, name) in assets)
        {
            if (AssetCode(code) is null)
                Add(errors, UnknownAssetCodeText(code));
            if (TooLong(name))
                Add(errors, NameTooLongText);
        }
        foreach (var (id, network) in networks)
        {
            if (NetworkId(id) is null)
                Add(errors, UnknownNetworkIdText(id));
            if (network is null)
                continue;
            if (TooLong(network.Name))
                Add(errors, NameTooLongText);
            if (NameBook.TxUrlError(network.TxUrl) is { } wrong)
                Add(errors, wrong);
        }
        return errors;

        static void Add(List<string> errors, string error)
        {
            if (!errors.Contains(error))
                errors.Add(error);
        }
    }

    /// <summary>
    /// Values read from the database are never trusted: codes and ids are brought to their one spelling,
    /// names are made safe to show, and what is not usable or says nothing is dropped.
    /// </summary>
    public NameSettings Normalize()
    {
        var assets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (code, name) in Assets ?? [])
        {
            if (assets.Count >= MaxEntries)
                break;
            if (AssetCode(code) is { } key && NameBook.Clean(name) is { } clean)
                assets.TryAdd(key, clean);
        }
        Assets = assets;

        var networks = new Dictionary<string, NetworkNameSettings>(StringComparer.Ordinal);
        foreach (var (id, network) in Networks ?? [])
        {
            if (networks.Count >= MaxEntries)
                break;
            if (NetworkId(id) is not { } key || network is null)
                continue;
            network.Name = NameBook.Clean(network.Name);
            var address = network.TxUrl?.Trim();
            network.TxUrl = string.IsNullOrEmpty(address) || NameBook.TxUrlError(address) is not null ? null : address;
            if (!network.IsEmpty)
                networks.TryAdd(key, network);
        }
        Networks = networks;
        return this;
    }

    /// <summary>The network part in the form the name book reads.</summary>
    public IReadOnlyDictionary<string, NetworkNameOverride> NetworkOverrides() =>
        (Networks ?? []).Where(n => n.Value is not null)
            .ToDictionary(n => n.Key, n => new NetworkNameOverride(n.Value.Name, n.Value.TxUrl, n.Value.Memo), StringComparer.Ordinal);

    /// <summary>The one spelling of an asset code; null when the text can't be one.</summary>
    public static string? AssetCode(string? code)
    {
        var key = code?.Trim().ToUpperInvariant();
        return key is { Length: > 0 and <= AssetCatalog.MaxCodeLength }
            && key[0] is >= 'A' and <= 'Z'
            && key.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            ? key
            : null;
    }

    /// <summary>The one spelling of a network id; null when the text can't be one.</summary>
    public static string? NetworkId(string? id)
    {
        var key = id?.Trim().ToLowerInvariant();
        return key is { Length: > 0 and <= MaxNetworkIdLength }
            && key.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
            && key[0] != '-' && key[^1] != '-'
            ? key
            : null;
    }

    // Counted as typed: a name is never cut without a word about it.
    private static bool TooLong(string? name) => name is not null && name.Trim().Length > NameBook.MaxNameLength;

    /// <summary>A typed value as it can be repeated in a message: one line and not long.</summary>
    private static string Short(string? text)
    {
        var clean = NameBook.Clean(text) ?? "";
        return clean.Length <= 20 ? clean : clean[..20] + "…";
    }
}
