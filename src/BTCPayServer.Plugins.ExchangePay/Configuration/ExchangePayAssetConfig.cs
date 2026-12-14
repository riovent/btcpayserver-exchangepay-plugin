using ExchangePay.Core.Catalog;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Configuration;

/// <summary>
/// The store's configuration of one asset: <c>{ "networks": ["tron", "ethereum"] }</c>.
/// Everything else is a store-wide setting.
/// </summary>
public sealed class ExchangePayAssetConfig
{
    public const int MaxNetworks = 64;
    public const int MaxNetworkIdLength = 64;

    /// <summary>Canonical network ids the payer may use. Null means every network the accounts offer.</summary>
    [JsonProperty("networks", NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? Networks { get; set; }

    public bool Allows(string networkId) =>
        Networks is null || Networks.Contains(networkId, StringComparer.Ordinal);

    /// <summary>Reads a configuration token. Null, an empty object and a missing list all mean "every network".</summary>
    public static ExchangePayAssetConfig Parse(JToken? config)
    {
        if (config is null || config.Type is JTokenType.Null or JTokenType.Undefined)
            return new ExchangePayAssetConfig();
        if (config is not JObject obj)
            throw new FormatException("The ExchangePay configuration of an asset must be a JSON object.");
        var networks = obj.GetValue("networks", StringComparison.OrdinalIgnoreCase);
        if (networks is null || networks.Type == JTokenType.Null)
            return new ExchangePayAssetConfig();
        if (networks is not JArray array)
            throw new FormatException("\"networks\" must be a list of network ids.");
        if (array.Count > MaxNetworks)
            throw new FormatException($"At most {MaxNetworks} networks can be listed.");
        var result = new List<string>();
        foreach (var item in array)
        {
            if (item.Type != JTokenType.String)
                throw new FormatException("\"networks\" must be a list of network ids.");
            var id = NormalizeNetworkId(item.Value<string>())
                     ?? throw new FormatException($"'{Shorten(item.Value<string>())}' is not a network id.");
            if (!result.Contains(id, StringComparer.Ordinal))
                result.Add(id);
        }
        return new ExchangePayAssetConfig { Networks = result };
    }

    /// <summary>
    /// The canonical id for what was typed: a catalog id, a name every exchange uses (TRC20...), or a derived
    /// id of a network the catalog does not know. Null when it can be none of these.
    /// </summary>
    public static string? NormalizeNetworkId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = value.Trim();
        if (text.Length > MaxNetworkIdLength)
            return null;
        if (NetworkCatalog.Find(text) is { } known)
            return known.Id;
        var lower = text.ToLowerInvariant();
        if (NetworkCatalog.IsFallback(lower) && lower.Length > NetworkCatalog.FallbackPrefix.Length
            && lower.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            return lower;
        return null;
    }

    public JToken ToJson() => Networks is null
        ? new JObject()
        : new JObject { ["networks"] = new JArray(Networks.Cast<object>().ToArray()) };

    private static string Shorten(string? value) =>
        value is null ? "" : value.Length <= 32 ? value : value[..32] + "...";
}
