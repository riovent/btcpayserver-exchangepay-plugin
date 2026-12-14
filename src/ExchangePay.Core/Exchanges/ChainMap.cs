using ExchangePay.Core.Catalog;

namespace ExchangePay.Core.Exchanges;

/// <summary>
/// Translates the network codes of one exchange to canonical network ids. Codes the map does not know
/// still get a stable id, so a network an exchange adds tomorrow works without a new release.
/// </summary>
public sealed class ChainMap
{
    private readonly Dictionary<string, string> _aliases;
    private readonly Func<string, string, string>? _normalize;

    /// <param name="aliases">Exchange code (case-insensitive) to canonical network id.</param>
    /// <param name="normalize">
    /// Optional clean-up of a raw code before the lookup, given (asset, rawChain). OKX for example writes
    /// "USDT-TRC20" and the asset prefix has to go.
    /// </param>
    public ChainMap(IReadOnlyDictionary<string, string> aliases, Func<string, string, string>? normalize = null)
    {
        _aliases = new Dictionary<string, string>(aliases, StringComparer.OrdinalIgnoreCase);
        _normalize = normalize;
        foreach (var id in _aliases.Values)
        {
            if (!NetworkCatalog.IsKnown(id))
                throw new ArgumentException($"'{id}' is not a canonical network id.", nameof(aliases));
        }
    }

    /// <summary>The canonical network id for a code of this exchange.</summary>
    public string Resolve(string asset, string chain)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chain);
        var key = (_normalize?.Invoke(asset, chain) ?? chain).Trim();
        if (_aliases.TryGetValue(key, out var id))
            return id;
        // A code that happens to be a canonical id or one of its common names.
        return NetworkCatalog.Find(key)?.Id ?? NetworkCatalog.FallbackId(key);
    }

    /// <summary>Same as <see cref="Resolve"/> but passes null through, for records without a network.</summary>
    public string? ResolveOrNull(string asset, string? chain) =>
        string.IsNullOrWhiteSpace(chain) ? null : Resolve(asset, chain);
}
