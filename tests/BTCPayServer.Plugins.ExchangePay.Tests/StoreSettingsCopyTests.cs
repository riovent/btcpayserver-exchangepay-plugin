using System.Collections;
using System.Reflection;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Reservations;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The copy of a store's settings that every reader gets. It holds what the settings hold, shares nothing
/// with them, and is made member by member: a read hands one out for every invoice and for every step of
/// a checkout, and writing the settings as text and reading them back each time bought nothing.
/// <para>
/// The tests read the fields of the settings' classes themselves, so a value that is added later is
/// either in the settings the copy is tried on or the test that guards those settings fails.
/// </para>
/// </summary>
public sealed class StoreSettingsCopyTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-settings-copy";
    private const string Exchange = "binance";
    private const string Account = "account-1";

    /// <summary>Settings in which no value is the one a store starts with, and every part holds something a newer version wrote.</summary>
    private static ExchangePayStoreSettings Full()
    {
        var settings = new ExchangePayStoreSettings
        {
            Mode = MatchMode.ExactAmount,
            LockScope = LockScope.Network,
            SlotOrder = SlotOrder.Rotate,
            ReleaseGraceMinutes = 11,
            PaidCooldownMinutes = 3,
            MaxReservationsPerInvoice = 4,
            MaxAmountSlots = 51,
            PollSeconds = 16,
            PushedPollSeconds = 61,
            LatePollSeconds = 181,
            CatalogueMaxAgeMinutes = 31,
            AddressMaxAgeMinutes = 361,
            Settlement = new SettlementSettings
            {
                Enabled = true,
                Convert = true,
                TargetAsset = "USDC",
                Forward = true,
                MainAccountId = "main-account",
                Trigger = SettlementTrigger.Interval,
                IntervalMinutes = 61,
                MinSaleValue = 5m,
                MaxSaleValue = 900m,
                MaxSaleValuePerDay = 9000m,
                MaxPriceGapPercent = 3m,
                ForwardMinAmount = 7m,
                ForwardMaxFeePercent = 2m,
                ForwardApproval = ForwardApproval.Manual,
                ForwardAddressConfirmation = AddressConfirmation.Manual,
                ForwardUnconverted = true,
                LedgerStartAt = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero),
                AdditionalData = Later("settlement")
            },
            AdditionalData = Later("store")
        };
        settings.Names.PreferBuiltIn = true;
        settings.Names.Assets["USDT"] = "Dollar";
        settings.Names.Assets["BTC"] = "Coin";
        settings.Names.Networks["tron"] = new NetworkNameSettings
        {
            Name = "My Tron",
            TxUrl = "https://explorer.example/tx/{0}",
            Memo = true,
            AdditionalData = Later("network")
        };
        settings.Names.AdditionalData = Later("names");
        settings.Overrides.Set(SettingLayer.Exchange, Exchange, SettingCatalog.PollSeconds, "40");
        settings.Overrides.Set(SettingLayer.Exchange, Exchange, SettingCatalog.TargetAsset, "DAI");
        settings.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.Convert, "false");
        settings.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.OwnSaleValuePerDay, "400");
        settings.Overrides.AdditionalData = Later("overrides");
        return settings;
    }

    /// <summary>Settings as most stores have them: a few values and names of their own, nothing from a newer version.</summary>
    private static ExchangePayStoreSettings Plain()
    {
        var settings = new ExchangePayStoreSettings { PollSeconds = 20 };
        settings.Settlement.Enabled = true;
        settings.Settlement.TargetAsset = "USDC";
        settings.Names.Assets["USDT"] = "Dollar";
        settings.Names.Networks["tron"] = new NetworkNameSettings { Name = "My Tron" };
        settings.Overrides.Set(SettingLayer.Exchange, Exchange, SettingCatalog.PollSeconds, "40");
        return settings;
    }

    /// <summary>What a newer version could have written into a part: a value and an object with a list.</summary>
    private static IDictionary<string, JToken> Later(string part) => new Dictionary<string, JToken>(StringComparer.Ordinal)
    {
        ["LaterValue"] = new JValue(part),
        ["LaterObject"] = new JObject { ["of"] = part, ["list"] = new JArray(1, 2, 3) }
    };

    // ---------------------------------------------------------------------------------------------------
    // What the copy holds
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_copy_holds_what_the_settings_hold()
    {
        var settings = Full();
        var copy = settings.Copy();

        Assert.Equal(settings.ToJson(), copy.ToJson());
        Assert.False(copy.IsEffective);
        Assert.False(copy.Settlement.IsEffective);
        // Value by value, the ones that are never written as text among them.
        Assert.Empty(Differences(settings, copy, "settings"));
        // The same for settings as they are read from the text a store keeps: those are the ones a read copies.
        var read = ExchangePayStoreSettings.Parse(settings.ToJson());
        Assert.Equal(settings.ToJson(), read.Copy().ToJson());
        Assert.Empty(Differences(read, read.Copy(), "settings"));
        Assert.Empty(Shared(read, read.Copy(), "settings"));
        // And nothing was brought into range on the way: a copy is a copy.
        var odd = new ExchangePayStoreSettings { PollSeconds = 1, MaxAmountSlots = 5000 };
        Assert.Equal(1, odd.Copy().PollSeconds);
        Assert.Equal(5000, odd.Copy().MaxAmountSlots);
        Assert.Equal(ExchangePayStoreSettings.MinPollSeconds, odd.AsStored().PollSeconds);
    }

    [Fact]
    public void A_copy_of_the_settings_as_they_hold_for_one_account_holds_for_that_account_too()
    {
        var effective = Full().EffectiveFor(Exchange, Account);
        var copy = effective.Copy();

        Assert.True(copy.IsEffective);
        Assert.True(copy.Settlement.IsEffective);
        Assert.Equal(40, copy.PollSeconds);
        Assert.False(copy.Settlement.Convert);
        Assert.Equal("DAI", copy.Settlement.TargetAsset);
        Assert.Equal(400m, copy.Settlement.OwnMaxSaleValuePerDay);
        foreach (var definition in SettingCatalog.All)
        {
            Assert.Equal(effective.SourceOf(definition.Key), copy.SourceOf(definition.Key));
            Assert.Equal(effective.Settlement.SourceOf(definition.Key), copy.Settlement.SourceOf(definition.Key));
        }
        Assert.Equal(SettingLayer.Exchange, copy.SourceOf(SettingCatalog.PollSeconds));
        Assert.Equal(SettingLayer.Account, copy.Settlement.SourceOf(SettingCatalog.Convert));
        Assert.Empty(Differences(effective, copy, "settings"));

        // Written as text and read back they are the store's again; the copy is not.
        Assert.False(effective.AsStored().IsEffective);
    }

    [Fact]
    public void The_settings_the_copy_is_tried_on_leave_no_value_as_a_store_starts_with_it()
    {
        // The guard of the tests in this class. A value that is added to the settings later and is not
        // set in Full() fails here, and so cannot be left out of what the copy is tried on.
        var untouched = new List<string>();
        Compare(JObject.Parse(new ExchangePayStoreSettings().ToJson()), JObject.Parse(Full().ToJson()), "settings");
        Assert.True(untouched.Count == 0, "Full() leaves these as a store starts with them:\n" + string.Join("\n", untouched));

        // The same for what is never written as text: every field that holds an object holds one in the
        // settings as they hold for one account, which the second test copies.
        var unset = new List<string>();
        Unset(Full().EffectiveFor(Exchange, Account), "settings", unset);
        Assert.True(unset.Count == 0, "These fields hold nothing in the settings the copy is tried on:\n" + string.Join("\n", unset));

        void Compare(JObject start, JObject full, string path)
        {
            foreach (var property in start.Properties())
            {
                var at = $"{path}.{property.Name}";
                var other = full[property.Name];
                if (property.Value is JObject inner)
                {
                    if (other is not JObject otherInner)
                        untouched.Add(at);
                    else if (inner.Count > 0)
                        Compare(inner, otherInner, at);
                    else if (otherInner.Count == 0)
                        untouched.Add(at);
                }
                else if (other is null || JToken.DeepEquals(property.Value, other))
                {
                    untouched.Add(at);
                }
            }
            // What a newer version wrote stands beside the values this one knows.
            if (!full.Properties().Any(property => property.Name == "LaterObject"))
                untouched.Add($"{path}: nothing a newer version wrote");
        }
    }

    // ---------------------------------------------------------------------------------------------------
    // What the copy shares
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_copy_shares_no_object_with_the_settings_it_was_made_from()
    {
        var settings = Full();
        Assert.Empty(Shared(settings, settings.Copy(), "settings"));

        var effective = Full().EffectiveFor(Exchange, Account);
        Assert.Empty(Shared(effective, effective.Copy(), "settings"));

        // The reading is not blind: two names for one object share all of it.
        Assert.NotEmpty(Shared(settings, settings, "settings"));
        var half = settings.Copy();
        half.Names.Networks["tron"] = settings.Names.Networks["tron"];
        Assert.Equal(["settings.Names.Networks[tron]"], Shared(settings, half, "settings").Take(1));
    }

    [Fact]
    public void Whatever_is_changed_in_a_copy_the_settings_it_was_made_from_stay_as_they_were()
    {
        var settings = Full();
        var before = settings.ToJson();
        var copy = settings.Copy();

        copy.PollSeconds = 99;
        copy.Mode = MatchMode.ReservedAddress;
        copy.Settlement.Enabled = false;
        copy.Settlement.TargetAsset = "EUR";
        copy.Settlement.AdditionalData!["LaterValue"] = new JValue("changed");
        ((JArray)copy.Settlement.AdditionalData["LaterObject"]["list"]!).Add(4);
        copy.Names.PreferBuiltIn = false;
        copy.Names.Assets["USDT"] = "Changed";
        copy.Names.Assets.Remove("BTC");
        copy.Names.Assets["ETH"] = "New";
        copy.Names.Networks["tron"].Name = "Changed";
        copy.Names.Networks["tron"].AdditionalData!.Clear();
        copy.Names.Networks["ton"] = new NetworkNameSettings { Name = "New" };
        copy.Names.AdditionalData!.Remove("LaterValue");
        copy.Overrides.Set(SettingLayer.Exchange, Exchange, SettingCatalog.PollSeconds, "50");
        copy.Overrides.Set(SettingLayer.Account, "account-2", SettingCatalog.Convert, "true");
        copy.Overrides.Clear(SettingLayer.Account, Account);
        ((JObject)copy.Overrides.AdditionalData!["LaterObject"])["of"] = "changed";
        copy.AdditionalData!["New"] = new JValue(1);
        ((JObject)copy.AdditionalData["LaterObject"])["of"] = "changed";

        Assert.Equal(before, settings.ToJson());
        Assert.NotEqual(before, copy.ToJson());
        // The letters of an asset's code still do not count in the copy, as in the settings.
        Assert.Equal("Changed", copy.Names.Assets["usdt"]);
        Assert.Equal("Dollar", settings.Names.Assets["usdt"]);
    }

    [Fact]
    public void A_copy_of_settings_without_anything_set_is_a_store_s_start()
    {
        var copy = new ExchangePayStoreSettings().Copy();

        Assert.Equal(new ExchangePayStoreSettings().ToJson(), copy.ToJson());
        Assert.Null(copy.AdditionalData);
        Assert.Null(copy.Settlement.AdditionalData);
        Assert.Null(copy.Names.AdditionalData);
        Assert.Null(copy.Overrides.AdditionalData);
        Assert.Empty(copy.Names.Assets);
        Assert.Empty(copy.Overrides.Exchanges);
        // And it can be filled like any other.
        copy.Names.Assets["usdt"] = "Dollar";
        Assert.Equal("Dollar", copy.Names.Assets["USDT"]);
    }

    // ---------------------------------------------------------------------------------------------------
    // What a read costs
    // ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_copy_is_made_without_writing_the_settings_as_text()
    {
        // Measured when this was written, in bytes for one call: settings as most stores have them
        // 1 408 for a copy and 13 864 through the text; the settings with everything set, and with what a
        // newer version wrote in every part, 9 960 and 30 768. A copy that went through the text would
        // cost what the other way costs, so the bounds below leave room on both sides.
        var plain = ExchangePayStoreSettings.Parse(Plain().ToJson());
        // Once before the count, so that what the first call of each sets up is not counted.
        plain.Copy();
        plain.AsStored();
        var copies = Allocated(() => plain.Copy());
        var throughText = Allocated(() => plain.AsStored());
        Assert.True(copies * 5 < throughText, $"A copy allocated {copies} bytes, the way through the text {throughText}.");
        Assert.True(copies < 4 * 1024, $"A copy of a store's settings allocated {copies} bytes.");

        var full = ExchangePayStoreSettings.Parse(Full().ToJson());
        full.Copy();
        full.AsStored();
        copies = Allocated(() => full.Copy());
        throughText = Allocated(() => full.AsStored());
        Assert.True(copies * 2 < throughText, $"A copy allocated {copies} bytes, the way through the text {throughText}.");
    }

    [Fact]
    public async Task A_read_of_the_settings_within_their_lifetime_writes_no_text()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 20);
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Full().Names));
        Assert.Equal(20, (await host.Settings.GetAsync(Store)).PollSeconds);
        var stored = await host.Settings.GetAsync(Store);

        var read = Allocated(() => Assert.True(host.Settings.GetAsync(Store).IsCompletedSuccessfully));
        var throughText = Allocated(() => stored.AsStored());

        // Measured when this was written: 4 776 bytes for a read, 20 360 through the text.
        Assert.True(read * 2 < throughText, $"A read allocated {read} bytes, the way through the text {throughText}.");
    }

    [Fact]
    public async Task What_a_reader_changes_in_the_settings_it_was_handed_reaches_no_other_reader()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.PollSeconds = 20);
        Assert.Empty(await host.Settings.SaveNamesAsync(Store, Full().Names));
        Assert.Empty(await host.Settings.ChangeOverridesAsync(Store,
            overrides => overrides.Set(SettingLayer.Exchange, Exchange, SettingCatalog.PollSeconds, "40")));
        var before = (await host.Settings.GetAsync(Store)).ToJson();

        var mine = await host.Settings.GetAsync(Store);
        mine.PollSeconds = 99;
        mine.Settlement.Enabled = true;
        mine.Settlement.TargetAsset = "EUR";
        mine.Names.Assets["USDT"] = "Changed";
        mine.Names.Assets.Clear();
        mine.Names.Networks["tron"].Name = "Changed";
        mine.Names.Networks.Remove("tron");
        mine.Overrides.Set(SettingLayer.Exchange, Exchange, SettingCatalog.PollSeconds, "50");
        mine.Overrides.Exchanges.Clear();
        mine.AdditionalData = Later("mine");

        // The next reader, the reader for an account and the names of the store all see what is stored.
        Assert.Equal(before, (await host.Settings.GetAsync(Store)).ToJson());
        Assert.Equal(40, (await host.Settings.GetForAccountAsync(Store, Exchange, null)).PollSeconds);
        Assert.Equal(20, (await host.Settings.GetForAccountAsync(Store, "okx", null)).PollSeconds);
        var names = (await host.Settings.GetAsync(Store)).Names;
        Assert.Equal("Dollar", names.Assets["USDT"]);
        Assert.Equal("My Tron", names.Networks["tron"].Name);
        Assert.NotSame(await host.Settings.GetAsync(Store), await host.Settings.GetAsync(Store));

        // And a copy of the settings as they hold for one account is still not the store's to save.
        var forAccount = await host.Settings.GetForAccountAsync(Store, Exchange, null);
        await Assert.ThrowsAsync<ArgumentException>(() => host.Settings.SaveAsync(Store, forAccount.Copy()));
        Assert.Equal(before, (await host.Settings.GetAsync(Store)).ToJson());
    }

    // ---------------------------------------------------------------------------------------------------
    // Reading two objects field by field
    // ---------------------------------------------------------------------------------------------------

    /// <summary>The bytes one call allocates on this thread, as the least of several rounds of a hundred calls.</summary>
    private static long Allocated(Action call)
    {
        var least = long.MaxValue;
        for (var round = 0; round < 5; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++)
                call();
            least = Math.Min(least, (GC.GetAllocatedBytesForCurrentThread() - before) / 100);
        }
        return least;
    }

    private static bool IsValue(Type type) => type.IsValueType || type == typeof(string);

    private static IEnumerable<FieldInfo> FieldsOf(Type type) =>
        type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static string NameOf(FieldInfo field) =>
        field.Name.StartsWith('<') ? field.Name[1..field.Name.IndexOf('>')] : field.Name;

    private static bool IsOwn(Type type) => type.Namespace == typeof(ExchangePayStoreSettings).Namespace;

    /// <summary>Where two objects hold something else: read field by field, entry by entry.</summary>
    private static List<string> Differences(object? a, object? b, string path)
    {
        var found = new List<string>();
        Walk(a, b, path);
        return found;

        void Walk(object? x, object? y, string at)
        {
            if (x is null || y is null)
            {
                if (x is not null || y is not null)
                    found.Add(at);
                return;
            }
            if (x.GetType() != y.GetType())
            {
                found.Add($"{at}: {x.GetType().Name} and {y.GetType().Name}");
                return;
            }
            if (x is JToken token)
            {
                if (!JToken.DeepEquals(token, (JToken)y))
                    found.Add(at);
            }
            else if (IsValue(x.GetType()))
            {
                if (!x.Equals(y))
                    found.Add(at);
            }
            else if (x is IDictionary entries)
            {
                var others = (IDictionary)y;
                if (entries.Count != others.Count || !Equals(ComparerOf(x), ComparerOf(y)))
                    found.Add(at);
                // In the same order too: the order is the order of the text that is written.
                var keys = entries.Keys.Cast<object>().ToList();
                var otherKeys = others.Keys.Cast<object>().ToList();
                for (var i = 0; i < Math.Min(keys.Count, otherKeys.Count); i++)
                {
                    if (!keys[i].Equals(otherKeys[i]))
                        found.Add($"{at}: {keys[i]} and {otherKeys[i]}");
                    else
                        Walk(entries[keys[i]], others[otherKeys[i]], $"{at}[{keys[i]}]");
                }
            }
            else if (IsOwn(x.GetType()))
            {
                foreach (var field in FieldsOf(x.GetType()))
                    Walk(field.GetValue(x), field.GetValue(y), $"{at}.{NameOf(field)}");
            }
            else
            {
                found.Add($"{at}: a {x.GetType().Name} is not read");
            }
        }
    }

    private static object? ComparerOf(object dictionary) =>
        dictionary.GetType().GetProperty("Comparer")?.GetValue(dictionary);

    /// <summary>The places where two objects hold the same object, and not two that are alike.</summary>
    private static List<string> Shared(object? a, object? b, string path)
    {
        var found = new List<string>();
        Walk(a, b, path);
        return found;

        void Walk(object? x, object? y, string at)
        {
            if (x is null || y is null || IsValue(x.GetType()))
                return;
            if (ReferenceEquals(x, y))
            {
                found.Add(at);
                return;
            }
            if (x is JToken)
                return;
            if (x is IDictionary entries && y is IDictionary others)
            {
                foreach (var key in entries.Keys)
                {
                    if (others.Contains(key))
                        Walk(entries[key], others[key], $"{at}[{key}]");
                }
            }
            else if (IsOwn(x.GetType()) && x.GetType() == y.GetType())
            {
                foreach (var field in FieldsOf(x.GetType()))
                    Walk(field.GetValue(x), field.GetValue(y), $"{at}.{NameOf(field)}");
            }
        }
    }

    /// <summary>The fields that could hold an object and hold none.</summary>
    private static void Unset(object? value, string path, List<string> found)
    {
        if (value is null)
        {
            found.Add(path);
            return;
        }
        if (IsValue(value.GetType()) || value is JToken)
            return;
        if (value is IDictionary entries)
        {
            if (entries.Count == 0)
                found.Add($"{path}: empty");
            foreach (var key in entries.Keys)
                Unset(entries[key], $"{path}[{key}]", found);
        }
        else if (IsOwn(value.GetType()))
        {
            foreach (var field in FieldsOf(value.GetType()).Where(field => !field.FieldType.IsValueType))
                Unset(field.GetValue(value), $"{path}.{NameOf(field)}", found);
        }
    }
}
