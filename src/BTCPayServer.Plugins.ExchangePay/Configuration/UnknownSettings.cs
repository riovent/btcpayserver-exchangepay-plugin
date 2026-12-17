using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Configuration;

/// <summary>
/// What a newer version wrote into a part of the settings and this version does not know. Every part keeps
/// it as it came, so that an older version's save does not lose it.
/// </summary>
internal static class UnknownSettings
{
    /// <summary>A copy that shares no value with the original. Nothing stays nothing.</summary>
    public static IDictionary<string, JToken>? Copy(IDictionary<string, JToken>? data)
    {
        if (data is null)
            return null;
        var copy = new Dictionary<string, JToken>(data.Count,
            data is Dictionary<string, JToken> known ? known.Comparer : StringComparer.Ordinal);
        foreach (var (key, value) in data)
            copy[key] = value?.DeepClone()!;
        return copy;
    }
}
