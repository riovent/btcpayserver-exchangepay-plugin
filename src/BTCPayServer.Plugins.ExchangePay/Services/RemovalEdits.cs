using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Rates;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// What the removal takes out of the rows BTCPay Server keeps: the places where a store names the plugin,
/// and the plugin's part of an invoice. Each edit can be made again and then finds nothing to do.
/// </summary>
public static partial class RemovalEdits
{
    /// <summary>
    /// What only the store's owner may read in the details of a prompt. With the plugin its handler holds
    /// them back from everybody else; without the handler BTCPay Server hands the details out as stored.
    /// </summary>
    private static readonly string[] OwnerOnlyDetails = ["exchange", "accountId", "accountLabel", "reservationId", "giftCards"];

    private const string DefaultMethod = "defaultPaymentMethod";

    /// <summary>The rate sources of the plugin, by the ids a store's rate settings name them with.</summary>
    public static IReadOnlySet<string> RateSourceIds { get; } = ExchangePayRates.Sources
        .Select(source => ExchangePayRates.SourceId(source.Id))
        .Append(ExchangePayRates.CombinedId)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>A name followed by an opening bracket: how a rate script names a source.</summary>
    [GeneratedRegex(@"[A-Za-z0-9_]+(?=\s*\()")]
    private static partial Regex SourceInScript();

    /// <summary>
    /// Takes the plugin out of a store's settings: its payment methods, the default method when it is one of
    /// them, the limits set for them, and a rate source of the plugin the store prefers. True when
    /// something was taken out.
    /// </summary>
    public static bool CleanStore(StoreData store)
    {
        var changed = false;
        foreach (var id in store.GetPaymentMethodConfigs().Keys.Where(id => ExchangePayAssets.IsExchangePay(id)).ToList())
        {
            store.SetPaymentMethodConfig(id, null);
            changed = true;
        }
        if (ExchangePayAssets.IsExchangePay(store.GetDefaultPaymentId()))
        {
            store.SetDefaultPaymentId(null);
            changed = true;
        }
        var blob = store.GetStoreBlob();
        if (CleanBlob(blob))
        {
            store.SetStoreBlob(blob);
            changed = true;
        }
        return changed;
    }

    private static bool CleanBlob(StoreBlob blob)
    {
        var changed = false;
#pragma warning disable CS0618 // The list is what is stored; the filter BTCPay Server builds from it cannot be edited.
        if (blob.ExcludedPaymentMethods is { Length: > 0 } excluded && excluded.Any(ExchangePayAssets.IsExchangePay))
        {
            blob.ExcludedPaymentMethods = excluded.Where(id => !ExchangePayAssets.IsExchangePay(id)).ToArray();
            changed = true;
        }
#pragma warning restore CS0618
        if (blob.PaymentMethodCriteria?.RemoveAll(criteria => ExchangePayAssets.IsExchangePay(criteria.PaymentMethod)) > 0)
            changed = true;
        // Without the plugin the source does not exist, and a store that prefers a source that does not
        // exist gets no rates at all. Emptied, the store takes the source BTCPay Server recommends.
        foreach (var rates in new[] { blob.PrimaryRateSettings, blob.FallbackRateSettings })
        {
            if (rates?.PreferredExchange is { Length: > 0 } preferred && RateSourceIds.Contains(preferred))
            {
                rates.PreferredExchange = null;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// True when a rate script the store wrote itself names a source of the plugin. The script is the
    /// store's own text: it is left as it is, and the store is told.
    /// </summary>
    public static bool OwnScriptNamesPlugin(StoreData store)
    {
        var blob = store.GetStoreBlob();
        return new[] { blob.PrimaryRateSettings, blob.FallbackRateSettings }.Any(rates =>
            rates is { RateScripting: true, RateScript.Length: > 0 }
            && SourceInScript().Matches(rates.RateScript).Any(match => RateSourceIds.Contains(match.Value)));
    }

    /// <summary>The blob of an invoice after <see cref="CleanInvoice"/>, and what was done to the plugin's prompts.</summary>
    public sealed record InvoiceEdit(string Blob, int Removed, int Kept);

    /// <summary>
    /// Takes the plugin out of an invoice's blob, as far as the invoice can do without it; null when there
    /// is nothing to take out.
    /// <para>
    /// A prompt of the plugin that never received a payment is removed. A prompt that did stays, because
    /// BTCPay Server works the invoice's totals out from its prompts and its payments together; it loses
    /// what only the store's owner may read. Where such a prompt stands beside prompts of other methods,
    /// it becomes the invoice's default method: BTCPay Server's checkout page then finds no handler for
    /// the default and shows the receipt, where otherwise it would fail on the prompt without handler.
    /// </para>
    /// </summary>
    /// <param name="paidMethods">The payment methods the invoice has payments of.</param>
    public static InvoiceEdit? CleanInvoice(string blob, IReadOnlyCollection<string> paidMethods)
    {
        if (JsonNode.Parse(blob) is not JsonObject invoice || invoice["prompts"] is not JsonObject prompts)
            return null;
        var ours = prompts.Select(prompt => prompt.Key).Where(ExchangePayAssets.IsExchangePay).ToList();
        if (ours.Count == 0)
            return null;

        var changed = false;
        var removed = 0;
        var kept = new List<string>();
        foreach (var id in ours)
        {
            if (!paidMethods.Contains(id))
            {
                prompts.Remove(id);
                removed++;
                changed = true;
                continue;
            }
            kept.Add(id);
            if (prompts[id] is JsonObject prompt && prompt["details"] is JsonObject details)
            {
                foreach (var name in OwnerOnlyDetails)
                    changed |= details.Remove(name);
            }
        }

        var byDefault = invoice[DefaultMethod] is JsonValue value && value.TryGetValue<string>(out var named) ? named : null;
        if (kept.Count > 0 && prompts.Count > kept.Count)
        {
            if (byDefault is null || !kept.Contains(byDefault))
            {
                invoice[DefaultMethod] = kept.Order(StringComparer.Ordinal).First();
                changed = true;
            }
        }
        else if (byDefault is not null && ExchangePayAssets.IsExchangePay(byDefault) && !prompts.ContainsKey(byDefault))
        {
            invoice.Remove(DefaultMethod);
            changed = true;
        }
        return changed ? new InvoiceEdit(invoice.ToJsonString(), removed, kept.Count) : null;
    }
}
