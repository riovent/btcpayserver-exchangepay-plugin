using ExchangePay.Core.Exchanges;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Configuration;

/// <summary>Whose value a setting has.</summary>
public enum SettingLayer
{
    /// <summary>The store's own value, or the default that comes with the plugin.</summary>
    Store = 0,
    /// <summary>A value for every account of the store at one exchange.</summary>
    Exchange = 1,
    /// <summary>A value for one account.</summary>
    Account = 2
}

/// <summary>Whose value each setting has, in settings that hold for one account.</summary>
internal static class SettingSources
{
    /// <summary>
    /// Whose value a setting has: the layer written down under its key. A setting that is not written down
    /// has the store's value, and so has every setting where nothing is written down at all.
    /// </summary>
    public static SettingLayer Of(IReadOnlyDictionary<string, SettingLayer>? sources, string key) =>
        sources is not null && sources.TryGetValue(key, out var layer) ? layer : SettingLayer.Store;
}

/// <summary>
/// Values that hold for the accounts at one exchange, or for one account, in place of the store's. Part of
/// the store's settings document, under <c>Overrides</c>. A value is kept as text under the key of its
/// setting (<see cref="SettingCatalog"/>). A key this version does not know, or a value it can't use, is
/// kept and ignored: the setting then has the value of the layer above. Only the page for these values
/// writes them; a save of the store's other settings keeps them as they are stored.
/// </summary>
public sealed class SettingOverrides
{
    /// <summary>How many exchanges, and how many accounts, can carry values.</summary>
    public const int MaxEntries = 256;
    public const int MaxValuesPerEntry = 64;
    public const int MaxKeyLength = 64;
    public const int MaxValueLength = 64;
    public const int MaxIdLength = 128;

    /// <summary>By the exchange's id, then by the setting's key.</summary>
    public Dictionary<string, Dictionary<string, string>> Exchanges { get; set; } = new(StringComparer.Ordinal);

    /// <summary>By the account's id, then by the setting's key.</summary>
    public Dictionary<string, Dictionary<string, string>> Accounts { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Values written by a newer version are kept when an older one saves.</summary>
    [JsonExtensionData]
    public IDictionary<string, JToken>? AdditionalData { get; set; }

    private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>A copy that shares nothing with these values: whoever has it may change it.</summary>
    internal SettingOverrides Copy()
    {
        var copy = (SettingOverrides)MemberwiseClone();
        copy.Exchanges = Copy(Exchanges);
        copy.Accounts = Copy(Accounts);
        copy.AdditionalData = UnknownSettings.Copy(AdditionalData);
        return copy;
    }

    private static Dictionary<string, Dictionary<string, string>> Copy(Dictionary<string, Dictionary<string, string>> entries)
    {
        var copy = new Dictionary<string, Dictionary<string, string>>(entries.Count, entries.Comparer);
        foreach (var (id, values) in entries)
            copy[id] = values is null ? null! : new Dictionary<string, string>(values, values.Comparer);
        return copy;
    }

    [JsonIgnore]
    public bool IsEmpty => Exchanges.Count == 0 && Accounts.Count == 0;

    /// <summary>The one spelling of an exchange's id: the registry's where it knows the exchange.</summary>
    public static string ExchangeId(string exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        var trimmed = exchange.Trim();
        return ExchangeRegistry.Find(trimmed)?.Id ?? trimmed.ToLowerInvariant();
    }

    /// <summary>The values stored for an exchange or an account, by key. Empty when it has none.</summary>
    public IReadOnlyDictionary<string, string> Of(SettingLayer layer, string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return None;
        return layer switch
        {
            SettingLayer.Exchange => Exchanges.TryGetValue(ExchangeId(id), out var values) ? values : None,
            SettingLayer.Account => Accounts.TryGetValue(id.Trim(), out var values) ? values : None,
            _ => None
        };
    }

    /// <summary>
    /// How many settings an exchange or an account has a usable value of its own for: the ones that change
    /// something, not what is only kept.
    /// </summary>
    /// <param name="only">Counts only the settings it says yes to; every setting when null.</param>
    public int UsedBy(SettingLayer layer, string? id, Func<SettingDefinition, bool>? only = null)
    {
        var used = 0;
        foreach (var (key, text) in Of(layer, id))
        {
            if (SettingCatalog.Find(key) is { } definition && definition.Allows(layer) && definition.Check(text) is null &&
                (only is null || only(definition)))
                used++;
        }
        return used;
    }

    /// <summary>
    /// How many values of an exchange or of an account do something for one account. For a main account
    /// only the settings that do something for one count: it takes no payments and sells nothing, so what
    /// else is stored for it, or for its exchange, changes nothing there.
    /// </summary>
    public int UsedFor(SettingLayer layer, string? id, bool mainAccount) =>
        UsedBy(layer, id, mainAccount ? definition => definition.ForMainAccount : null);

    /// <summary>
    /// Stores a value, or takes it away when <paramref name="value"/> is empty. The text is not judged
    /// here (<see cref="Validate"/>).
    /// </summary>
    public void Set(SettingLayer layer, string id, string key, string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var entries = layer switch
        {
            SettingLayer.Exchange => Exchanges,
            SettingLayer.Account => Accounts,
            _ => throw new ArgumentOutOfRangeException(nameof(layer), layer, "The store's own values are not kept here.")
        };
        var entry = layer == SettingLayer.Exchange ? ExchangeId(id) : id.Trim();
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            if (entries.TryGetValue(entry, out var held) && held.Remove(key.Trim()) && held.Count == 0)
                entries.Remove(entry);
            return;
        }
        if (!entries.TryGetValue(entry, out var values))
            entries[entry] = values = new Dictionary<string, string>(StringComparer.Ordinal);
        values[key.Trim()] = text;
    }

    /// <summary>Takes every value of an exchange or an account away.</summary>
    /// <returns>True when it had any.</returns>
    public bool Clear(SettingLayer layer, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return layer switch
        {
            SettingLayer.Exchange => Exchanges.Remove(ExchangeId(id)),
            SettingLayer.Account => Accounts.Remove(id.Trim()),
            _ => false
        };
    }

    /// <summary>Takes away the values of accounts that are not among <paramref name="accountIds"/>.</summary>
    /// <returns>How many accounts lost their values.</returns>
    public int Prune(IReadOnlySet<string> accountIds)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        var gone = Accounts.Keys.Where(id => !accountIds.Contains(id)).ToList();
        foreach (var id in gone)
            Accounts.Remove(id);
        return gone.Count;
    }

    /// <summary>
    /// What is wrong with the values of settings this version knows, in words a merchant can act on. A key
    /// it does not know is not judged. Empty when all is well.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (Exchanges.Count > MaxEntries || Accounts.Count > MaxEntries)
            errors.Add($"At most {MaxEntries} exchanges and {MaxEntries} accounts can have values of their own.");
        foreach (var id in Exchanges.Keys.Order(StringComparer.Ordinal))
            Judge(id, Exchanges[id], SettingLayer.Exchange, errors);
        foreach (var id in Accounts.Keys.Order(StringComparer.Ordinal))
            Judge(id, Accounts[id], SettingLayer.Account, errors);
        return errors;
    }

    /// <summary>
    /// What is wrong with the values of one exchange or one account. A save of one of them judges only
    /// that one: a value another one has kept from an earlier version must not stand in its way.
    /// </summary>
    /// <param name="keys">Only these settings are judged. Null: every one the exchange or account has a value for.</param>
    public IReadOnlyList<string> Validate(SettingLayer layer, string id, IReadOnlySet<string>? keys = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var errors = new List<string>();
        if (Exchanges.Count > MaxEntries || Accounts.Count > MaxEntries)
            errors.Add($"At most {MaxEntries} exchanges and {MaxEntries} accounts can have values of their own.");
        var entries = layer switch
        {
            SettingLayer.Exchange => Exchanges,
            SettingLayer.Account => Accounts,
            _ => null
        };
        var entry = layer == SettingLayer.Exchange ? ExchangeId(id) : id.Trim();
        if (entries is not null && entries.TryGetValue(entry, out var values))
            Judge(entry, values, layer, errors, keys);
        return errors;
    }

    private static void Judge(string id, Dictionary<string, string> values, SettingLayer layer, List<string> errors, IReadOnlySet<string>? keys = null)
    {
        if (values.Count > MaxValuesPerEntry)
            errors.Add($"{id}: too many values.");
        foreach (var key in values.Keys.Order(StringComparer.Ordinal))
        {
            if ((keys is not null && !keys.Contains(key)) || SettingCatalog.Find(key) is not { } definition)
                continue;
            var text = values[key];
            if (!definition.Allows(layer))
                errors.Add($"{definition.Label}: this can be set for an exchange, not for one account.");
            else if (text is { Length: > MaxValueLength })
                errors.Add($"{definition.Label}: the value is too long.");
            else if (definition.Check(text) is { } wrong)
                errors.Add($"{definition.Label}: {wrong}");
        }
    }

    /// <summary>
    /// Values read from the database are never trusted: ids and keys are brought to their one spelling,
    /// and what is empty or too long is dropped. A value that can't be used is not dropped here; it is
    /// ignored where the settings are resolved, so that a newer version's value survives an older one.
    /// </summary>
    public SettingOverrides Normalize()
    {
        Exchanges = Clean(Exchanges, ExchangeId);
        Accounts = Clean(Accounts, id => id.Trim());
        return this;
    }

    private static Dictionary<string, Dictionary<string, string>> Clean(Dictionary<string, Dictionary<string, string>>? entries, Func<string, string> spell)
    {
        var clean = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (entries is null)
            return clean;
        // In the order of the ids, so that what is kept of too many does not depend on how they were stored.
        foreach (var (rawId, rawValues) in entries.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(rawId) || rawId.Length > MaxIdLength || rawValues is null || clean.Count >= MaxEntries)
                continue;
            var id = spell(rawId);
            if (!clean.TryGetValue(id, out var values))
                values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (rawKey, rawText) in rawValues.OrderBy(v => v.Key, StringComparer.Ordinal))
            {
                var key = rawKey?.Trim();
                var text = rawText?.Trim();
                if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength || string.IsNullOrEmpty(text) || text.Length > MaxValueLength ||
                    values.Count >= MaxValuesPerEntry)
                    continue;
                values[key] = text;
            }
            if (values.Count > 0)
                clean[id] = values;
        }
        return clean;
    }
}
