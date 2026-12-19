using System.Text.Json.Nodes;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Rates;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Rating;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What the removal takes out of a store's settings and out of an invoice, row by row: only what is the
/// plugin's, everything of it that the row can do without, and nothing a second time.
/// </summary>
public sealed class RemovalEditsTests
{
    private static readonly PaymentMethodId Usdt = ExchangePayAssets.GetPaymentMethodId("USDT");
    private static readonly PaymentMethodId Usdc = ExchangePayAssets.GetPaymentMethodId("USDC");
    private static readonly PaymentMethodId OnChain = PaymentMethodId.Parse("BTC-CHAIN");

    private static StoreData Store(Action<StoreBlob>? change = null)
    {
        var store = new StoreData { Id = "store-1", StoreName = "Shop" };
        var blob = store.GetStoreBlob();
        blob.DefaultCurrency = "USD";
        change?.Invoke(blob);
        store.SetStoreBlob(blob);
        return store;
    }

    private static string Stored(StoreData store) =>
        store.DerivationStrategies + "|" + store.StoreBlob + "|" + store.GetDefaultPaymentId();

    [Fact]
    public void A_store_loses_the_plugin_s_methods_and_keeps_every_other_setting()
    {
        var store = Store(blob =>
        {
#pragma warning disable CS0618 // The stored list, as a store that was set up long ago carries it.
            blob.ExcludedPaymentMethods = [Usdc.ToString(), OnChain.ToString()];
#pragma warning restore CS0618
            blob.PaymentMethodCriteria =
            [
                new PaymentMethodCriteria { PaymentMethod = Usdt, Above = true, Value = new CurrencyValue { Currency = "USD", Value = 5m } },
                new PaymentMethodCriteria { PaymentMethod = OnChain, Above = false, Value = new CurrencyValue { Currency = "USD", Value = 900m } }
            ];
            blob.Spread = 0.02m;
        });
        store.SetPaymentMethodConfig(Usdt, new ExchangePayAssetConfig().ToJson());
        store.SetPaymentMethodConfig(Usdc, new ExchangePayAssetConfig().ToJson());
        store.SetPaymentMethodConfig(OnChain, new JObject { ["accountDerivation"] = "xpub-of-the-store" });
        store.SetDefaultPaymentId(Usdt);

        Assert.True(RemovalEdits.CleanStore(store));

        Assert.Equal([OnChain], store.GetPaymentMethodConfigs().Keys);
        Assert.Equal("xpub-of-the-store", store.GetPaymentMethodConfigs()[OnChain]["accountDerivation"]!.Value<string>());
        Assert.Null(store.GetDefaultPaymentId());
        var after = store.GetStoreBlob();
#pragma warning disable CS0618
        Assert.Equal([OnChain.ToString()], after.ExcludedPaymentMethods);
#pragma warning restore CS0618
        var kept = Assert.Single(after.PaymentMethodCriteria);
        Assert.Equal(OnChain, kept.PaymentMethod);
        Assert.Equal(900m, kept.Value.Value);
        Assert.Equal(0.02m, after.Spread);
        Assert.Equal("USD", after.DefaultCurrency);
        Assert.Equal("Shop", store.StoreName);
    }

    [Fact]
    public void A_store_that_was_cleaned_once_has_nothing_left_to_clean()
    {
        var store = Store();
        store.SetPaymentMethodConfig(Usdt, new ExchangePayAssetConfig().ToJson());
        store.SetDefaultPaymentId(Usdt);
        Assert.True(RemovalEdits.CleanStore(store));
        var once = Stored(store);

        Assert.False(RemovalEdits.CleanStore(store));

        Assert.Equal(once, Stored(store));
    }

    [Fact]
    public void A_store_that_never_used_the_plugin_is_not_touched()
    {
        var store = Store(blob =>
        {
            blob.PaymentMethodCriteria =
                [new PaymentMethodCriteria { PaymentMethod = OnChain, Above = true, Value = new CurrencyValue { Currency = "USD", Value = 1m } }];
            blob.GetOrCreateRateSettings(false).PreferredExchange = "kraken";
        });
        store.SetPaymentMethodConfig(OnChain, new JObject { ["accountDerivation"] = "xpub-of-the-store" });
        store.SetDefaultPaymentId(OnChain);
        var before = Stored(store);

        Assert.False(RemovalEdits.CleanStore(store));

        Assert.Equal(before, Stored(store));
        Assert.Equal(OnChain, store.GetDefaultPaymentId());
    }

    [Fact]
    public void A_default_method_of_another_kind_stays_the_default()
    {
        var store = Store();
        store.SetPaymentMethodConfig(Usdt, new ExchangePayAssetConfig().ToJson());
        store.SetPaymentMethodConfig(OnChain, new JObject { ["accountDerivation"] = "xpub-of-the-store" });
        store.SetDefaultPaymentId(OnChain);

        Assert.True(RemovalEdits.CleanStore(store));

        Assert.Equal(OnChain, store.GetDefaultPaymentId());
    }

    [Fact]
    public void Every_rate_source_of_the_plugin_is_taken_out_of_the_store_s_preference_and_no_other()
    {
        Assert.Contains(ExchangePayRates.CombinedId, RemovalEdits.RateSourceIds);
        Assert.Equal(ExchangePayRates.Sources.Count + 1, RemovalEdits.RateSourceIds.Count);
        foreach (var id in RemovalEdits.RateSourceIds)
        {
            foreach (var fallback in new[] { false, true })
            {
                // The page that sets it does not care about the case of the letters, and neither does this.
                var store = Store(blob => blob.GetOrCreateRateSettings(fallback).PreferredExchange = id.ToUpperInvariant());

                Assert.True(RemovalEdits.CleanStore(store), id);

                Assert.Null(store.GetStoreBlob().GetOrCreateRateSettings(fallback).PreferredExchange);
                Assert.False(RemovalEdits.CleanStore(store));
            }
        }

        foreach (var other in new[] { "kraken", "coingecko", "binance", ExchangePayRates.CombinedId + "x-unknown", "" })
        {
            var store = Store(blob => blob.GetOrCreateRateSettings(false).PreferredExchange = other);
            Assert.False(RemovalEdits.CleanStore(store), other);
            Assert.Equal(other, store.GetStoreBlob().PrimaryRateSettings!.PreferredExchange);
        }
    }

    [Fact]
    public void A_rate_script_the_store_wrote_itself_is_reported_and_left_as_it_is()
    {
        var source = RemovalEdits.RateSourceIds.First(id => id != ExchangePayRates.CombinedId);
        var script = $"X_USD = {source}(X_USD);\nX_X = kraken(X_X);";
        var store = Store(blob =>
        {
            var rates = blob.GetOrCreateRateSettings(false);
            rates.RateScripting = true;
            rates.RateScript = script;
        });

        Assert.True(RemovalEdits.OwnScriptNamesPlugin(store));
        Assert.False(RemovalEdits.CleanStore(store));
        Assert.Equal(script, store.GetStoreBlob().PrimaryRateSettings!.RateScript);

        // The same in the fallback's script, and with a space before the bracket.
        var fallback = Store(blob =>
        {
            var rates = blob.GetOrCreateRateSettings(true);
            rates.RateScripting = true;
            rates.RateScript = $"X_X = {ExchangePayRates.CombinedId} (X_X);";
        });
        Assert.True(RemovalEdits.OwnScriptNamesPlugin(fallback));
    }

    [Fact]
    public void A_script_that_names_no_source_of_the_plugin_is_not_reported()
    {
        var source = RemovalEdits.RateSourceIds.First(id => id != ExchangePayRates.CombinedId);
        // A source whose name only starts or ends like one of the plugin's, and a script that is switched off.
        var others = Store(blob =>
        {
            var rates = blob.GetOrCreateRateSettings(false);
            rates.RateScripting = true;
            rates.RateScript = $"X_USD = {source}two(X_USD);\nX_EUR = my{source}(X_EUR);\nX_X = kraken(X_X);";
        });
        var switchedOff = Store(blob =>
        {
            var rates = blob.GetOrCreateRateSettings(false);
            rates.RateScripting = false;
            rates.RateScript = $"X_X = {source}(X_X);";
        });

        Assert.False(RemovalEdits.OwnScriptNamesPlugin(others));
        Assert.False(RemovalEdits.OwnScriptNamesPlugin(switchedOff));
        Assert.False(RemovalEdits.OwnScriptNamesPlugin(Store()));
    }

    // ---- Invoices ----------------------------------------------------------------------------------------

    private const string ShownPrompt =
        """
        {"details": {"mode": "address", "asset": "USDT", "address": "addr-1", "exchange": "binance", "networks": ["tron"],
         "accountId": "acc-1", "assetName": "Tether", "networkId": "tron", "networkName": "Tron",
         "accountLabel": "Main desk", "reservationId": "res-1", "giftCards": ["whitebit"]},
         "currency": "USDT", "destination": "addr-1", "divisibility": 6}
        """;

    private const string UnopenedPrompt = """{"currency": "USDC", "inactive": true, "divisibility": 6}""";

    private const string OnChainPrompt = """{"currency": "BTC", "destination": "bc1-of-the-store", "divisibility": 8, "details": {"keyPath": "0/7"}}""";

    private static string Invoice(string prompts, string more = "") =>
        "{\"rates\": {\"USDT\": \"1.0002\"}, \"prompts\": {" + prompts + "}, \"version\": 3, \"metadata\": {\"orderId\": \"A-17\"}" + more + "}";

    private static JsonObject Parsed(string blob) => (JsonObject)JsonNode.Parse(blob)!;

    [Fact]
    public void An_invoice_nobody_paid_through_the_plugin_loses_the_plugin_s_prompts_and_nothing_else()
    {
        var blob = Invoice($"\"USDC-EXCHANGEPAY\": {UnopenedPrompt}, \"USDT-EXCHANGEPAY\": {ShownPrompt}, \"BTC-CHAIN\": {OnChainPrompt}");

        var edit = RemovalEdits.CleanInvoice(blob, ["BTC-CHAIN"]);

        Assert.NotNull(edit);
        Assert.Equal((2, 0), (edit.Removed, edit.Kept));
        var expected = Parsed(Invoice($"\"BTC-CHAIN\": {OnChainPrompt}"));
        Assert.True(JsonNode.DeepEquals(expected, Parsed(edit.Blob)), edit.Blob);
    }

    [Fact]
    public void A_prompt_that_was_paid_stays_without_what_only_the_owner_may_read()
    {
        var blob = Invoice($"\"USDC-EXCHANGEPAY\": {UnopenedPrompt}, \"USDT-EXCHANGEPAY\": {ShownPrompt}");

        var edit = RemovalEdits.CleanInvoice(blob, ["USDT-EXCHANGEPAY"]);

        Assert.NotNull(edit);
        Assert.Equal((1, 1), (edit.Removed, edit.Kept));
        var after = Parsed(edit.Blob);
        var prompts = (JsonObject)after["prompts"]!;
        Assert.Equal(["USDT-EXCHANGEPAY"], prompts.Select(prompt => prompt.Key));
        var prompt = (JsonObject)prompts["USDT-EXCHANGEPAY"]!;
        // What BTCPay Server works the invoice's totals out from.
        Assert.Equal("USDT", (string?)prompt["currency"]);
        Assert.Equal("addr-1", (string?)prompt["destination"]);
        Assert.Equal(6, (int?)prompt["divisibility"]);
        var details = (JsonObject)prompt["details"]!;
        Assert.Equal(
            ["address", "asset", "assetName", "mode", "networkId", "networkName", "networks"],
            details.Select(detail => detail.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("binance", edit.Blob);
        Assert.DoesNotContain("acc-1", edit.Blob);
        Assert.DoesNotContain("Main desk", edit.Blob);
        Assert.DoesNotContain("res-1", edit.Blob);
        // Which exchanges' gift cards the store took: the handler holds that back as well while it is there.
        Assert.DoesNotContain("giftCards", edit.Blob);
        Assert.DoesNotContain("whitebit", edit.Blob);
        // With only the plugin's prompts on it the invoice gets no default method: its checkout page finds
        // no handler at all and shows the receipt.
        Assert.False(after.ContainsKey("defaultPaymentMethod"));
    }

    [Fact]
    public void Whether_a_prompt_was_paid_does_not_hang_on_the_case_of_the_letters_of_the_stored_method()
    {
        var blob = Invoice($"\"USDT-EXCHANGEPAY\": {ShownPrompt}");
        var paid = new HashSet<string>(["usdt-exchangepay"], StringComparer.OrdinalIgnoreCase);

        var edit = RemovalEdits.CleanInvoice(blob, paid);

        Assert.NotNull(edit);
        Assert.Equal((0, 1), (edit.Removed, edit.Kept));
    }

    [Fact]
    public void A_paid_prompt_beside_another_method_s_becomes_the_invoice_s_default_method()
    {
        // BTCPay Server's checkout page fails on a prompt without handler that stands beside one with a
        // handler, unless the default method is the one without: then it shows the receipt.
        var prompts = $"\"USDT-EXCHANGEPAY\": {ShownPrompt}, \"BTC-CHAIN\": {OnChainPrompt}";

        foreach (var more in new[] { "", ", \"defaultPaymentMethod\": \"BTC-CHAIN\"", ", \"defaultPaymentMethod\": \"USDC-EXCHANGEPAY\"" })
        {
            var edit = RemovalEdits.CleanInvoice(Invoice(prompts, more), ["USDT-EXCHANGEPAY", "BTC-CHAIN"]);

            Assert.NotNull(edit);
            Assert.Equal("USDT-EXCHANGEPAY", (string?)Parsed(edit.Blob)["defaultPaymentMethod"]);
            Assert.Equal(["BTC-CHAIN", "USDT-EXCHANGEPAY"], ((JsonObject)Parsed(edit.Blob)["prompts"]!).Select(p => p.Key).Order(StringComparer.Ordinal));
        }

        // Two of the plugin's were paid: the first by its id, the same on every run.
        var two = RemovalEdits.CleanInvoice(
            Invoice($"\"USDT-EXCHANGEPAY\": {ShownPrompt}, \"USDC-EXCHANGEPAY\": {ShownPrompt}, \"BTC-CHAIN\": {OnChainPrompt}"),
            ["USDT-EXCHANGEPAY", "USDC-EXCHANGEPAY"]);
        Assert.Equal("USDC-EXCHANGEPAY", (string?)Parsed(two!.Blob)["defaultPaymentMethod"]);

        // One of them is the default already: it stays.
        var already = RemovalEdits.CleanInvoice(
            Invoice($"\"USDT-EXCHANGEPAY\": {ShownPrompt}, \"USDC-EXCHANGEPAY\": {ShownPrompt}, \"BTC-CHAIN\": {OnChainPrompt}",
                ", \"defaultPaymentMethod\": \"USDT-EXCHANGEPAY\""),
            ["USDT-EXCHANGEPAY", "USDC-EXCHANGEPAY"]);
        Assert.Equal("USDT-EXCHANGEPAY", (string?)Parsed(already!.Blob)["defaultPaymentMethod"]);
    }

    [Fact]
    public void A_default_method_that_names_a_removed_prompt_goes_and_another_method_s_default_stays()
    {
        var prompts = $"\"USDT-EXCHANGEPAY\": {ShownPrompt}, \"BTC-CHAIN\": {OnChainPrompt}";

        var ours = RemovalEdits.CleanInvoice(Invoice(prompts, ", \"defaultPaymentMethod\": \"USDT-EXCHANGEPAY\""), []);
        var theirs = RemovalEdits.CleanInvoice(Invoice(prompts, ", \"defaultPaymentMethod\": \"BTC-CHAIN\""), []);

        Assert.False(Parsed(ours!.Blob).ContainsKey("defaultPaymentMethod"));
        Assert.Equal("BTC-CHAIN", (string?)Parsed(theirs!.Blob)["defaultPaymentMethod"]);
    }

    [Fact]
    public void An_invoice_without_a_prompt_of_the_plugin_is_left_alone()
    {
        Assert.Null(RemovalEdits.CleanInvoice(Invoice($"\"BTC-CHAIN\": {OnChainPrompt}"), ["BTC-CHAIN"]));
        Assert.Null(RemovalEdits.CleanInvoice(Invoice(""), []));
        Assert.Null(RemovalEdits.CleanInvoice("{\"version\": 3}", []));
        Assert.Null(RemovalEdits.CleanInvoice("[]", []));
    }

    [Fact]
    public void An_invoice_that_was_cleaned_once_has_nothing_left_to_clean()
    {
        var paid = new[] { "USDT-EXCHANGEPAY" };
        foreach (var blob in new[]
                 {
                     Invoice($"\"USDC-EXCHANGEPAY\": {UnopenedPrompt}, \"USDT-EXCHANGEPAY\": {ShownPrompt}"),
                     Invoice($"\"USDT-EXCHANGEPAY\": {ShownPrompt}, \"BTC-CHAIN\": {OnChainPrompt}", ", \"defaultPaymentMethod\": \"BTC-CHAIN\"")
                 })
        {
            var once = RemovalEdits.CleanInvoice(blob, paid);
            Assert.NotNull(once);

            Assert.Null(RemovalEdits.CleanInvoice(once.Blob, paid));
        }
    }

    [Fact]
    public void What_the_invoice_carries_besides_comes_out_as_it_went_in()
    {
        // Numbers no machine number holds, text that looks like a date, and letters outside of ASCII: the
        // edit must not round, reformat or lose any of it.
        const string more =
            ", \"metadata2\": {\"big\": 123456789012345678901234567890.000000000000000001, \"small\": 1e-30, " +
            "\"when\": \"2026-12-16T22:10:00+03:00\", \"text\": \"Çay \\\"bahçesi\\\" ₺ <b>&\", \"nothing\": null, \"list\": [1, 2.50, \"3\"]}";
        var blob = Invoice($"\"USDC-EXCHANGEPAY\": {UnopenedPrompt}, \"BTC-CHAIN\": {OnChainPrompt}", more);

        var edit = RemovalEdits.CleanInvoice(blob, []);

        Assert.NotNull(edit);
        var before = Parsed(blob);
        ((JsonObject)before["prompts"]!).Remove("USDC-EXCHANGEPAY");
        Assert.True(JsonNode.DeepEquals(before, Parsed(edit.Blob)), edit.Blob);
        // Digit for digit, not only equal as numbers.
        Assert.Contains("123456789012345678901234567890.000000000000000001", edit.Blob);
        Assert.Contains("2.50", edit.Blob);
        Assert.Contains("1.0002", edit.Blob);
        var text = (string?)Parsed(edit.Blob)["metadata2"]!["text"];
        Assert.Equal("Çay \"bahçesi\" ₺ <b>&", text);
        Assert.Equal("2026-12-16T22:10:00+03:00", (string?)Parsed(edit.Blob)["metadata2"]!["when"]);
    }
}
