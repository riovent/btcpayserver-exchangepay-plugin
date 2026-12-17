using BTCPayServer.Plugins.ExchangePay.Configuration;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Reservations;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The settings in three layers: the store's value, over it the value of an exchange, over that the value
/// of one account. Every setting of the catalog is taken through every layer here, with values that can
/// be used and values that can't, without a database: this is the rule the services read.
/// </summary>
public sealed class SettingLayersTests
{
    private const string Exchange = "okx";
    private const string OtherExchange = "binance";
    private const string Account = "account-one";
    private const string OtherAccount = "account-two";

    /// <summary>For every setting: two values that can be used, each with how it reads back, and texts that can't be used.</summary>
    private static readonly Dictionary<string, (string First, string FirstRead, string Second, string SecondRead, string[] Unusable)> Samples = new(StringComparer.Ordinal)
    {
        [SettingCatalog.LockScope] = ("Network", "Network", "Asset", "Asset", ["network", "1", "Both", "Asset,Network"]),
        [SettingCatalog.MaxAmountSlots] = ("7", "7", "003", "3", ["0", "1001", "abc", "1.5", "-1", "+4", "4 5"]),
        [SettingCatalog.ReleaseGraceMinutes] = ("33", "33", "0", "0", ["-1", "1441", "x", "1e2"]),
        [SettingCatalog.PaidCooldownMinutes] = ("9", "9", "0", "0", ["-1", "1441", "two"]),
        [SettingCatalog.PollSeconds] = ("40", "40", "5", "5", ["4", "601", "0", "5s"]),
        [SettingCatalog.PushedPollSeconds] = ("120", "120", "15", "15", ["14", "3601", "0"]),
        [SettingCatalog.LatePollSeconds] = ("600", "600", "30", "30", ["29", "3601", "0"]),
        [SettingCatalog.CatalogueMaxAgeMinutes] = ("90", "90", "5", "5", ["4", "1441", "0"]),
        [SettingCatalog.AddressMaxAgeMinutes] = ("0", "0", "10080", "10080", ["-1", "10081", "never"]),
        [SettingCatalog.Convert] = ("true", "true", "false", "false", ["yes", "1", "True", "TRUE", "on"]),
        [SettingCatalog.TargetAsset] = ("usdc", "USDC", "DAI", "DAI", ["US DT", "USD-T", "ABCDEFGHIJKLMNOPQRSTU", "$"]),
        [SettingCatalog.MinSaleValue] = ("12.50", "12.5", "0", "0", ["-1", "1,5", "abc", "1e3", "-0.01"]),
        [SettingCatalog.MaxSaleValue] = ("250", "250", "0.5", "0.5", ["0", "-3", "0.0", "ten"]),
        [SettingCatalog.OwnSaleValuePerDay] = ("400", "400", "75.25", "75.25", ["0", "-1", "1 000"]),
        [SettingCatalog.MaxPriceGapPercent] = ("2.5", "2.5", "0.1", "0.1", ["0.09", "20.01", "0", "2%"]),
        [SettingCatalog.Forward] = ("true", "true", "false", "false", ["on", "0", "False"]),
        [SettingCatalog.ForwardMinAmount] = ("30", "30", "0", "0", ["-0.01", "thirty"]),
        [SettingCatalog.ForwardMaxFeePercent] = ("1.5", "1.5", "0", "0", ["-1", "1,5"]),
        [SettingCatalog.ForwardApproval] = ("Manual", "Manual", "Automatic", "Automatic", ["manual", "1", "Both"]),
        [SettingCatalog.ForwardUnconverted] = ("true", "true", "false", "false", ["no", "y"])
    };

    public static TheoryData<string> Keys() => new(SettingCatalog.All.Select(d => d.Key));

    public static TheoryData<string> AccountKeys() => new(SettingCatalog.All.Where(d => d.PerAccount).Select(d => d.Key));

    public static TheoryData<string, string> UnusableValues()
    {
        var data = new TheoryData<string, string>();
        foreach (var (key, sample) in Samples)
            foreach (var text in sample.Unusable)
                data.Add(key, text);
        return data;
    }

    private static SettingDefinition Definition(string key) => SettingCatalog.Find(key) ?? throw new Xunit.Sdk.XunitException("No setting " + key);

    /// <summary>What the store holds for a setting when nobody changed anything.</summary>
    private static string Default(string key) => Definition(key).Read(new ExchangePayStoreSettings());

    private static ExchangePayStoreSettings StoreWith(SettingLayer layer, string id, string key, string value)
    {
        var store = new ExchangePayStoreSettings();
        store.Overrides.Set(layer, id, key, value);
        return store;
    }

    // ---- The catalog ----------------------------------------------------------------------------

    [Fact]
    public void The_samples_of_this_file_cover_every_setting_of_the_catalog()
    {
        Assert.Equal(SettingCatalog.All.Select(d => d.Key).Order(StringComparer.Ordinal), Samples.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(20, SettingCatalog.All.Count);
    }

    [Fact]
    public void Every_setting_has_a_key_of_its_own_that_fits_into_the_document_and_is_found_by_it()
    {
        Assert.Equal(SettingCatalog.All.Count, SettingCatalog.All.Select(d => d.Key).Distinct(StringComparer.Ordinal).Count());
        foreach (var definition in SettingCatalog.All)
        {
            Assert.InRange(definition.Key.Length, 1, SettingOverrides.MaxKeyLength);
            Assert.Equal(definition.Key, definition.Key.Trim());
            Assert.Same(definition, SettingCatalog.Find(definition.Key));
            Assert.Same(definition, SettingCatalog.Find(" " + definition.Key + " "));
            Assert.False(string.IsNullOrWhiteSpace(definition.Label));
            Assert.False(string.IsNullOrWhiteSpace(definition.Help));
        }
        Assert.Null(SettingCatalog.Find(null));
        Assert.Null(SettingCatalog.Find(""));
        Assert.Null(SettingCatalog.Find("Mode"));
        // A key is found as it is written: the stored document is not searched without regard to case.
        Assert.Null(SettingCatalog.Find("lockscope"));
    }

    [Fact]
    public void The_keys_are_the_ones_released_and_never_change()
    {
        // A value is stored under its key. A key that changed would silently drop every stored value.
        Assert.Equal(
        [
            "LockScope", "MaxAmountSlots", "ReleaseGraceMinutes", "PaidCooldownMinutes",
            "PollSeconds", "PushedPollSeconds", "LatePollSeconds", "CatalogueMaxAgeMinutes", "AddressMaxAgeMinutes",
            "Settlement.Convert", "Settlement.TargetAsset", "Settlement.MinSaleValue", "Settlement.MaxSaleValue",
            "Settlement.OwnSaleValuePerDay", "Settlement.MaxPriceGapPercent",
            "Settlement.Forward", "Settlement.ForwardMinAmount", "Settlement.ForwardMaxFeePercent", "Settlement.ForwardApproval",
            "Settlement.ForwardUnconverted"
        ], SettingCatalog.All.Select(d => d.Key));
    }

    [Fact]
    public void Every_setting_can_have_a_value_for_an_exchange_and_all_but_the_asset_to_sell_for_can_have_one_for_an_account()
    {
        foreach (var definition in SettingCatalog.All)
        {
            Assert.True(definition.Allows(SettingLayer.Exchange), definition.Key);
            Assert.False(definition.Allows(SettingLayer.Store), definition.Key);
            Assert.Equal(definition.Key != SettingCatalog.TargetAsset, definition.Allows(SettingLayer.Account));
        }
    }

    [Fact]
    public void Only_the_time_after_which_assets_are_read_again_does_something_for_a_main_account()
    {
        Assert.Equal([SettingCatalog.CatalogueMaxAgeMinutes], SettingCatalog.All.Where(d => d.ForMainAccount).Select(d => d.Key));
    }

    [Fact]
    public void The_settings_are_laid_out_in_four_parts_that_do_not_mix()
    {
        // The page starts a new part where the group changes: a group that came back would be shown twice.
        var groups = SettingCatalog.All.Select(d => d.Group).ToList();
        var parts = groups.Where((group, i) => i == 0 || groups[i - 1] != group).ToList();
        Assert.Equal([SettingGroup.Receiving, SettingGroup.Reading, SettingGroup.Conversion, SettingGroup.Forwarding], parts);
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public void What_a_store_holds_by_default_is_a_value_the_setting_takes(string key)
    {
        var definition = Definition(key);
        var text = Default(key);
        if (key == SettingCatalog.OwnSaleValuePerDay)
        {
            // The one setting a store has no value for: an account is not limited by itself until it is given a limit.
            Assert.Equal("", text);
            Assert.Equal("No limit of its own", definition.WithoutValue);
            return;
        }
        Assert.Null(definition.Check(text));
        Assert.Null(definition.WithoutValue);
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public void A_choice_names_its_values_and_a_number_its_range(string key)
    {
        var definition = Definition(key);
        switch (definition.Kind)
        {
            case SettingKind.YesNo:
                Assert.Equal(["true", "false"], definition.Choices.Select(c => c.Value));
                break;
            case SettingKind.Choice when key == SettingCatalog.TargetAsset:
                // The assets are the server's, so the page fills them in.
                Assert.Empty(definition.Choices);
                break;
            case SettingKind.Choice:
                Assert.True(definition.Choices.Count >= 2);
                Assert.All(definition.Choices, choice => Assert.Null(definition.Check(choice.Value)));
                break;
            default:
                Assert.False(string.IsNullOrWhiteSpace(definition.Range));
                Assert.Empty(definition.Choices);
                break;
        }
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public void An_empty_text_is_not_a_value(string key)
    {
        var definition = Definition(key);
        Assert.Equal("Enter a value.", definition.Check(null));
        Assert.Equal("Enter a value.", definition.Check(""));
        Assert.Equal("Enter a value.", definition.Check("   "));
        Assert.False(definition.TryApply(new ExchangePayStoreSettings(), ""));
        Assert.False(definition.TryApply(new ExchangePayStoreSettings(), null));
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public void A_value_is_read_back_in_one_spelling_whatever_was_typed(string key)
    {
        var definition = Definition(key);
        var (first, firstRead, second, secondRead, _) = Samples[key];
        foreach (var (typed, read) in new[] { (first, firstRead), (second, secondRead), ("  " + first + " ", firstRead) })
        {
            Assert.Null(definition.Check(typed));
            var settings = new ExchangePayStoreSettings();
            Assert.True(definition.TryApply(settings, typed));
            Assert.Equal(read, definition.Read(settings));
            // What was read back is itself a value, and reads back as itself.
            var again = new ExchangePayStoreSettings();
            Assert.True(definition.TryApply(again, read));
            Assert.Equal(read, definition.Read(again));
        }
    }

    [Theory]
    [MemberData(nameof(UnusableValues))]
    public void A_text_that_is_not_a_value_is_refused_with_words_and_changes_nothing(string key, string text)
    {
        var definition = Definition(key);
        var wrong = definition.Check(text);
        Assert.False(string.IsNullOrWhiteSpace(wrong));
        var settings = new ExchangePayStoreSettings();
        var before = settings.ToJson();
        Assert.False(definition.TryApply(settings, text));
        Assert.Equal(before, settings.ToJson());
    }

    [Fact]
    public void A_number_is_written_plain_with_a_point_and_without_what_does_not_change_it()
    {
        Assert.Equal("0", Digits.Plain(0m));
        Assert.Equal("12.5", Digits.Plain(12.50m));
        Assert.Equal("1000", Digits.Plain(1000.000m));
        Assert.Equal("0.00000001", Digits.Plain(0.00000001m));
        Assert.Equal("123456789.123456789", Digits.Plain(123456789.123456789m));
    }

    [Fact]
    public void The_page_is_told_what_holds_for_the_whole_store_and_why()
    {
        Assert.Equal(5, SettingCatalog.StoreWide.Count);
        Assert.All(SettingCatalog.StoreWide, setting =>
        {
            Assert.False(string.IsNullOrWhiteSpace(setting.Label));
            Assert.False(string.IsNullOrWhiteSpace(setting.Why));
        });
    }

    // ---- One layer at a time -------------------------------------------------------------------

    [Fact]
    public void Without_a_value_of_its_own_an_account_has_the_store_s_settings_value_for_value()
    {
        var store = new ExchangePayStoreSettings
        {
            Mode = MatchMode.ExactAmount,
            LockScope = LockScope.Network,
            ReleaseGraceMinutes = 44,
            PollSeconds = 77,
            Settlement = { Enabled = true, Convert = true, TargetAsset = "USDC", MaxSaleValue = 321m, MainAccountId = "main", Forward = true }
        };

        var effective = store.EffectiveFor(Exchange, Account);

        Assert.Equal(store.ToJson(), effective.ToJson());
        Assert.NotSame(store, effective);
        Assert.NotSame(store.Settlement, effective.Settlement);
        foreach (var definition in SettingCatalog.All)
        {
            Assert.Equal(definition.Read(store), definition.Read(effective));
            Assert.Equal(SettingLayer.Store, effective.SourceOf(definition.Key));
            Assert.Equal(SettingLayer.Store, effective.Settlement.SourceOf(definition.Key));
        }
        Assert.Null(effective.Settlement.OwnMaxSaleValuePerDay);
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public void A_value_of_an_exchange_holds_for_every_account_there_and_for_no_other_exchange(string key)
    {
        var definition = Definition(key);
        var (value, read, _, _, _) = Samples[key];
        var store = StoreWith(SettingLayer.Exchange, Exchange, key, value);

        foreach (var account in new[] { Account, OtherAccount, null })
        {
            var there = store.EffectiveFor(Exchange, account);
            Assert.Equal(read, definition.Read(there));
            Assert.Equal(SettingLayer.Exchange, there.SourceOf(key));
            Assert.Equal(SettingLayer.Exchange, there.Settlement.SourceOf(key));
        }

        foreach (var elsewhere in new[] { store.EffectiveFor(OtherExchange, Account), store.EffectiveFor(null, Account), store.EffectiveFor("no-such-exchange", null) })
        {
            Assert.Equal(Default(key), definition.Read(elsewhere));
            Assert.Equal(SettingLayer.Store, elsewhere.SourceOf(key));
        }
        // The store's own value is what it was.
        Assert.Equal(Default(key), definition.Read(store));
        Assert.Equal(1, store.Overrides.UsedBy(SettingLayer.Exchange, Exchange));
        Assert.Equal(0, store.Overrides.UsedBy(SettingLayer.Exchange, OtherExchange));
    }

    [Theory]
    [MemberData(nameof(AccountKeys))]
    public void A_value_of_an_account_holds_for_that_account_alone(string key)
    {
        var definition = Definition(key);
        var (value, read, _, _, _) = Samples[key];
        var store = StoreWith(SettingLayer.Account, Account, key, value);

        // Whatever its exchange is: the account's id is what the value is stored under.
        foreach (var exchange in new[] { Exchange, OtherExchange, null })
        {
            var own = store.EffectiveFor(exchange, Account);
            Assert.Equal(read, definition.Read(own));
            Assert.Equal(SettingLayer.Account, own.SourceOf(key));
            Assert.Equal(SettingLayer.Account, own.Settlement.SourceOf(key));
        }

        foreach (var other in new[] { store.EffectiveFor(Exchange, OtherAccount), store.EffectiveFor(Exchange, null) })
        {
            Assert.Equal(Default(key), definition.Read(other));
            Assert.Equal(SettingLayer.Store, other.SourceOf(key));
        }
        Assert.Equal(Default(key), definition.Read(store));
        Assert.Equal(1, store.Overrides.UsedBy(SettingLayer.Account, Account));
        Assert.Equal(0, store.Overrides.UsedBy(SettingLayer.Account, OtherAccount));
    }

    [Theory]
    [MemberData(nameof(AccountKeys))]
    public void An_account_s_value_comes_before_its_exchange_s_and_that_before_the_store_s(string key)
    {
        var definition = Definition(key);
        var (first, firstRead, second, secondRead, _) = Samples[key];
        var store = new ExchangePayStoreSettings();
        store.Overrides.Set(SettingLayer.Exchange, Exchange, key, first);
        store.Overrides.Set(SettingLayer.Account, Account, key, second);

        var account = store.EffectiveFor(Exchange, Account);
        Assert.Equal(secondRead, definition.Read(account));
        Assert.Equal(SettingLayer.Account, account.SourceOf(key));

        var neighbour = store.EffectiveFor(Exchange, OtherAccount);
        Assert.Equal(firstRead, definition.Read(neighbour));
        Assert.Equal(SettingLayer.Exchange, neighbour.SourceOf(key));

        var elsewhere = store.EffectiveFor(OtherExchange, OtherAccount);
        Assert.Equal(Default(key), definition.Read(elsewhere));
        Assert.Equal(SettingLayer.Store, elsewhere.SourceOf(key));

        // The other way round as well: which of the two values is which does not matter.
        var turned = new ExchangePayStoreSettings();
        turned.Overrides.Set(SettingLayer.Exchange, Exchange, key, second);
        turned.Overrides.Set(SettingLayer.Account, Account, key, first);
        Assert.Equal(firstRead, definition.Read(turned.EffectiveFor(Exchange, Account)));
        Assert.Equal(secondRead, definition.Read(turned.EffectiveFor(Exchange, OtherAccount)));
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public void The_store_s_own_value_is_what_holds_where_nobody_has_another(string key)
    {
        // The store is given the first value as its own; an exchange has the second.
        var definition = Definition(key);
        var (first, firstRead, second, secondRead, _) = Samples[key];
        var store = new ExchangePayStoreSettings();
        if (key != SettingCatalog.OwnSaleValuePerDay)
            Assert.True(definition.TryApply(store, first));
        store.Overrides.Set(SettingLayer.Exchange, Exchange, key, second);

        var there = store.EffectiveFor(Exchange, Account);
        var elsewhere = store.EffectiveFor(OtherExchange, Account);

        Assert.Equal(secondRead, definition.Read(there));
        Assert.Equal(key == SettingCatalog.OwnSaleValuePerDay ? "" : firstRead, definition.Read(elsewhere));
    }

    // ---- Values that can't be used -------------------------------------------------------------

    [Theory]
    [MemberData(nameof(UnusableValues))]
    public void A_stored_value_that_cannot_be_used_counts_as_not_there(string key, string text)
    {
        var definition = Definition(key);
        var (value, read, _, _, _) = Samples[key];

        // For an exchange: the store's value holds.
        var store = StoreWith(SettingLayer.Exchange, Exchange, key, text);
        var there = store.EffectiveFor(Exchange, Account);
        Assert.Equal(Default(key), definition.Read(there));
        Assert.Equal(SettingLayer.Store, there.SourceOf(key));
        Assert.Equal(0, store.Overrides.UsedBy(SettingLayer.Exchange, Exchange));
        // It is kept, so that a newer version that wrote it finds it again.
        Assert.Equal(text.Trim(), store.Overrides.Of(SettingLayer.Exchange, Exchange)[key]);
        Assert.Contains(store.Overrides.Validate(), error => error.StartsWith(definition.Label + ": ", StringComparison.Ordinal));

        if (!definition.PerAccount)
            return;
        // For an account: the value of its exchange holds.
        var layered = StoreWith(SettingLayer.Exchange, Exchange, key, value);
        layered.Overrides.Set(SettingLayer.Account, Account, key, text);
        var own = layered.EffectiveFor(Exchange, Account);
        Assert.Equal(read, definition.Read(own));
        Assert.Equal(SettingLayer.Exchange, own.SourceOf(key));
        Assert.Equal(0, layered.Overrides.UsedBy(SettingLayer.Account, Account));
    }

    [Fact]
    public void A_key_this_version_does_not_know_is_kept_and_ignored_and_not_judged()
    {
        var store = new ExchangePayStoreSettings();
        store.Overrides.Set(SettingLayer.Exchange, Exchange, "SomethingNewer", "42");
        store.Overrides.Set(SettingLayer.Account, Account, "Settlement.SomethingNewer", "whatever");

        var effective = store.EffectiveFor(Exchange, Account);

        foreach (var definition in SettingCatalog.All)
            Assert.Equal(Default(definition.Key), definition.Read(effective));
        Assert.Empty(store.Overrides.Validate());
        Assert.Empty(store.Overrides.Validate(SettingLayer.Exchange, Exchange));
        Assert.Equal(0, store.Overrides.UsedBy(SettingLayer.Exchange, Exchange));
        Assert.Equal(0, store.Overrides.UsedBy(SettingLayer.Account, Account));

        // It survives being read from the database and written again.
        var again = ExchangePayStoreSettings.Parse(store.ToJson());
        Assert.Equal("42", again.Overrides.Of(SettingLayer.Exchange, Exchange)["SomethingNewer"]);
        Assert.Equal("whatever", again.Overrides.Of(SettingLayer.Account, Account)["Settlement.SomethingNewer"]);
    }

    [Fact]
    public void An_asset_to_sell_for_stored_for_one_account_is_ignored_and_named_when_the_values_are_judged()
    {
        var store = StoreWith(SettingLayer.Exchange, Exchange, SettingCatalog.TargetAsset, "USDC");
        store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.TargetAsset, "DAI");

        var effective = store.EffectiveFor(Exchange, Account);

        // The account's own asset is the one on its page; here its exchange's holds.
        Assert.Equal("USDC", effective.Settlement.TargetAsset);
        Assert.Equal(SettingLayer.Exchange, effective.Settlement.SourceOf(SettingCatalog.TargetAsset));
        Assert.Equal(0, store.Overrides.UsedBy(SettingLayer.Account, Account));
        Assert.Equal(["Sell for: this can be set for an exchange, not for one account."], store.Overrides.Validate(SettingLayer.Account, Account));
        Assert.Equal(["Sell for: this can be set for an exchange, not for one account."], store.Overrides.Validate());
    }

    // ---- Settings that bound one another -------------------------------------------------------

    [Theory]
    // largest sale of its own, the store's day total, the account's own day total: what a single sale may be.
    [InlineData(null, 10000, null, "1000")]
    [InlineData("250", 10000, null, "250")]
    [InlineData("5000", 10000, null, "5000")]
    // A single sale is never more than the store sells in a day,
    [InlineData("5000", 3000, null, "3000")]
    [InlineData(null, 600, null, "600")]
    // nor more than the account may sell in a day by itself.
    [InlineData("5000", 10000, "400", "400")]
    [InlineData(null, 10000, "75.25", "75.25")]
    [InlineData("250", 10000, "400", "250")]
    // The smaller of the two day totals bounds it.
    [InlineData("5000", 300, "400", "300")]
    [InlineData("5000", 400, "300", "300")]
    public void The_largest_sale_is_never_more_than_a_day_s_total_of_the_store_or_of_the_account(string? ownLargest, int storePerDay, string? ownPerDay, string largest)
    {
        var expected = decimal.Parse(largest, System.Globalization.CultureInfo.InvariantCulture);
        var store = new ExchangePayStoreSettings { Settlement = { MaxSaleValue = 1000m, MaxSaleValuePerDay = storePerDay } };
        if (ownLargest is not null)
            store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.MaxSaleValue, ownLargest);
        if (ownPerDay is not null)
            store.Overrides.Set(SettingLayer.Exchange, Exchange, SettingCatalog.OwnSaleValuePerDay, ownPerDay);

        var effective = store.EffectiveFor(Exchange, Account).Settlement;

        Assert.Equal(expected, effective.MaxSaleValue);
        // The store's day total stays the store's: no exchange or account lifts it.
        Assert.Equal(storePerDay, effective.MaxSaleValuePerDay);
        Assert.Equal(ownPerDay is null ? null : decimal.Parse(ownPerDay, System.Globalization.CultureInfo.InvariantCulture), effective.OwnMaxSaleValuePerDay);
        // The store's own settings are untouched by all of it.
        Assert.Equal(1000m, store.Settlement.MaxSaleValue);
        Assert.Null(store.Settlement.OwnMaxSaleValuePerDay);
    }

    [Fact]
    public void A_day_total_of_its_own_is_the_account_s_before_its_exchange_s()
    {
        var store = new ExchangePayStoreSettings();
        store.Overrides.Set(SettingLayer.Exchange, Exchange, SettingCatalog.OwnSaleValuePerDay, "400");
        store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.OwnSaleValuePerDay, "900");

        Assert.Equal(900m, store.EffectiveFor(Exchange, Account).Settlement.OwnMaxSaleValuePerDay);
        Assert.Equal(400m, store.EffectiveFor(Exchange, OtherAccount).Settlement.OwnMaxSaleValuePerDay);
        Assert.Null(store.EffectiveFor(OtherExchange, OtherAccount).Settlement.OwnMaxSaleValuePerDay);
    }

    [Fact]
    public void Every_setting_can_have_a_value_of_its_own_at_the_same_time_and_each_holds()
    {
        var store = new ExchangePayStoreSettings();
        foreach (var definition in SettingCatalog.All)
        {
            var (first, _, second, _, _) = Samples[definition.Key];
            store.Overrides.Set(SettingLayer.Exchange, Exchange, definition.Key, first);
            if (definition.PerAccount)
                store.Overrides.Set(SettingLayer.Account, Account, definition.Key, second);
        }

        var account = store.EffectiveFor(Exchange, Account);
        var neighbour = store.EffectiveFor(Exchange, OtherAccount);

        foreach (var definition in SettingCatalog.All)
        {
            var (_, firstRead, _, secondRead, _) = Samples[definition.Key];
            Assert.Equal(definition.PerAccount ? secondRead : firstRead, definition.Read(account));
            Assert.Equal(firstRead, definition.Read(neighbour));
            Assert.Equal(definition.PerAccount ? SettingLayer.Account : SettingLayer.Exchange, account.SourceOf(definition.Key));
            Assert.Equal(SettingLayer.Exchange, neighbour.SourceOf(definition.Key));
        }
        Assert.Equal(20, store.Overrides.UsedBy(SettingLayer.Exchange, Exchange));
        Assert.Equal(19, store.Overrides.UsedBy(SettingLayer.Account, Account));
        Assert.Empty(store.Overrides.Validate());
    }

    // ---- What the settings for one account are -------------------------------------------------

    [Fact]
    public void The_settings_as_they_hold_for_an_account_are_marked_and_share_nothing_that_is_written_with_the_store_s()
    {
        var store = StoreWith(SettingLayer.Account, Account, SettingCatalog.PollSeconds, "40");
        Assert.False(store.IsEffective);
        Assert.False(store.Settlement.IsEffective);

        var effective = store.EffectiveFor(Exchange, Account);
        Assert.True(effective.IsEffective);
        Assert.True(effective.Settlement.IsEffective);
        // Also where the account has no value of its own at all.
        var plain = new ExchangePayStoreSettings().EffectiveFor(Exchange, Account);
        Assert.True(plain.IsEffective);
        Assert.True(plain.Settlement.IsEffective);

        effective.PollSeconds = 99;
        effective.Settlement.Convert = true;
        effective.Settlement.MaxSaleValue = 5m;
        Assert.Equal(15, store.PollSeconds);
        Assert.False(store.Settlement.Convert);
        Assert.Equal(1000m, store.Settlement.MaxSaleValue);
        // And the next reader gets the stored values, not what the first one wrote.
        Assert.Equal(40, store.EffectiveFor(Exchange, Account).PollSeconds);
    }

    [Fact]
    public void What_holds_for_one_account_never_gets_into_the_stored_document()
    {
        var store = new ExchangePayStoreSettings();
        store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.OwnSaleValuePerDay, "400");
        store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.Convert, "true");

        var written = JObject.Parse(store.EffectiveFor(Exchange, Account).ToJson());

        Assert.Null(written["IsEffective"]);
        Assert.Null(written["Sources"]);
        var settlement = Assert.IsType<JObject>(written["Settlement"]);
        Assert.Null(settlement["OwnMaxSaleValuePerDay"]);
        Assert.Null(settlement["IsEffective"]);
        Assert.Null(settlement["Sources"]);
        // A copy made by reading what was written is the store's again.
        var parsed = ExchangePayStoreSettings.Parse(store.ToJson());
        Assert.False(parsed.IsEffective);
        Assert.False(parsed.Settlement.IsEffective);
        Assert.False(store.EffectiveFor(Exchange, Account).AsStored().IsEffective);
    }

    [Fact]
    public void The_times_follow_the_values()
    {
        var store = new ExchangePayStoreSettings();
        store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.ReleaseGraceMinutes, "33");
        store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.PaidCooldownMinutes, "9");
        store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.PollSeconds, "40");
        store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.PushedPollSeconds, "120");
        store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.LatePollSeconds, "600");
        store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.CatalogueMaxAgeMinutes, "90");
        store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.AddressMaxAgeMinutes, "0");

        var own = store.EffectiveFor(Exchange, Account);

        Assert.Equal(TimeSpan.FromMinutes(33), own.ReleaseGrace);
        Assert.Equal(TimeSpan.FromMinutes(9), own.PaidCooldown);
        Assert.Equal(TimeSpan.FromSeconds(40), own.PollInterval);
        Assert.Equal(TimeSpan.FromSeconds(120), own.PushedPollInterval);
        Assert.Equal(TimeSpan.FromSeconds(600), own.LatePollInterval);
        Assert.Equal(TimeSpan.FromMinutes(90), own.CatalogueMaxAge);
        Assert.Equal(TimeSpan.Zero, own.AddressMaxAge);

        var storeWide = store.EffectiveFor(Exchange, OtherAccount);
        Assert.Equal(TimeSpan.FromMinutes(10), storeWide.ReleaseGrace);
        Assert.Equal(TimeSpan.FromMinutes(2), storeWide.PaidCooldown);
        Assert.Equal(TimeSpan.FromSeconds(15), storeWide.PollInterval);
        Assert.Equal(TimeSpan.FromSeconds(60), storeWide.PushedPollInterval);
        Assert.Equal(TimeSpan.FromSeconds(180), storeWide.LatePollInterval);
        Assert.Equal(TimeSpan.FromMinutes(30), storeWide.CatalogueMaxAge);
        Assert.Equal(TimeSpan.FromHours(6), storeWide.AddressMaxAge);
    }

    // ---- The stored values themselves ----------------------------------------------------------

    [Fact]
    public void A_value_is_stored_trimmed_and_an_empty_one_takes_it_away_again()
    {
        var own = new SettingOverrides();
        Assert.True(own.IsEmpty);

        own.Set(SettingLayer.Account, "  " + Account + " ", " " + SettingCatalog.PollSeconds + " ", "  40 ");
        own.Set(SettingLayer.Account, Account, SettingCatalog.LatePollSeconds, "600");
        Assert.False(own.IsEmpty);
        Assert.Equal("40", own.Of(SettingLayer.Account, Account)[SettingCatalog.PollSeconds]);
        Assert.Equal(2, own.Of(SettingLayer.Account, " " + Account + " ").Count);

        own.Set(SettingLayer.Account, Account, SettingCatalog.PollSeconds, "   ");
        Assert.Equal([SettingCatalog.LatePollSeconds], own.Of(SettingLayer.Account, Account).Keys);
        own.Set(SettingLayer.Account, Account, SettingCatalog.LatePollSeconds, null);
        // The account that has no value left is not kept as an empty entry.
        Assert.True(own.IsEmpty);
        Assert.Empty(own.Accounts);

        // Taking away what is not there changes nothing.
        own.Set(SettingLayer.Account, Account, SettingCatalog.PollSeconds, "");
        own.Set(SettingLayer.Exchange, Exchange, SettingCatalog.PollSeconds, null);
        Assert.True(own.IsEmpty);
    }

    [Theory]
    [InlineData("okx", "okx")]
    [InlineData("OKX", "okx")]
    [InlineData("  Okx ", "okx")]
    [InlineData("BINANCE", "binance")]
    [InlineData("Some-Exchange-Of-Later", "some-exchange-of-later")]
    public void An_exchange_has_one_spelling_whatever_is_asked_for(string asked, string stored)
    {
        Assert.Equal(stored, SettingOverrides.ExchangeId(asked));
        var own = new SettingOverrides();
        own.Set(SettingLayer.Exchange, asked, SettingCatalog.PollSeconds, "40");
        Assert.Equal([stored], own.Exchanges.Keys);
        Assert.Equal("40", own.Of(SettingLayer.Exchange, stored.ToUpperInvariant())[SettingCatalog.PollSeconds]);
        Assert.Equal(1, own.UsedBy(SettingLayer.Exchange, " " + asked + " "));
        Assert.True(own.Clear(SettingLayer.Exchange, asked.ToLowerInvariant()));
        Assert.True(own.IsEmpty);
    }

    [Fact]
    public void Every_exchange_of_the_registry_is_stored_under_its_own_id()
    {
        foreach (var descriptor in ExchangeRegistry.All)
        {
            Assert.Equal(descriptor.Id, SettingOverrides.ExchangeId(descriptor.Id));
            Assert.Equal(descriptor.Id, SettingOverrides.ExchangeId(descriptor.Id.ToUpperInvariant()));
        }
    }

    [Fact]
    public void An_account_s_id_is_taken_as_it_is_written()
    {
        // Account ids are the plugin's own and are compared exactly, as the database compares them.
        var own = new SettingOverrides();
        own.Set(SettingLayer.Account, "AbC", SettingCatalog.PollSeconds, "40");
        Assert.Empty(own.Of(SettingLayer.Account, "abc"));
        Assert.Single(own.Of(SettingLayer.Account, "AbC"));
    }

    [Fact]
    public void The_store_s_own_values_are_not_kept_among_the_values_of_exchanges_and_accounts()
    {
        var own = new SettingOverrides();
        Assert.Throws<ArgumentOutOfRangeException>(() => own.Set(SettingLayer.Store, "store", SettingCatalog.PollSeconds, "40"));
        Assert.Throws<ArgumentException>(() => own.Set(SettingLayer.Account, " ", SettingCatalog.PollSeconds, "40"));
        Assert.Throws<ArgumentException>(() => own.Set(SettingLayer.Account, Account, " ", "40"));
        Assert.Empty(own.Of(SettingLayer.Store, "store"));
        Assert.Empty(own.Of(SettingLayer.Account, null));
        Assert.Empty(own.Of(SettingLayer.Exchange, "  "));
        Assert.Equal(0, own.UsedBy(SettingLayer.Store, "store"));
        Assert.False(own.Clear(SettingLayer.Store, "store"));
        Assert.True(own.IsEmpty);
    }

    [Fact]
    public void Clearing_takes_every_value_of_one_exchange_or_one_account_and_says_whether_there_was_any()
    {
        var own = new SettingOverrides();
        own.Set(SettingLayer.Exchange, Exchange, SettingCatalog.PollSeconds, "40");
        own.Set(SettingLayer.Exchange, Exchange, SettingCatalog.Convert, "true");
        own.Set(SettingLayer.Exchange, OtherExchange, SettingCatalog.PollSeconds, "50");
        own.Set(SettingLayer.Account, Account, SettingCatalog.PollSeconds, "60");

        Assert.True(own.Clear(SettingLayer.Exchange, Exchange));
        Assert.False(own.Clear(SettingLayer.Exchange, Exchange));
        Assert.False(own.Clear(SettingLayer.Account, OtherAccount));

        Assert.Equal([OtherExchange], own.Exchanges.Keys);
        Assert.Equal([Account], own.Accounts.Keys);
        // An exchange and an account that happen to share an id are two things.
        own.Set(SettingLayer.Account, OtherExchange, SettingCatalog.PollSeconds, "70");
        Assert.True(own.Clear(SettingLayer.Account, OtherExchange));
        Assert.Equal([OtherExchange], own.Exchanges.Keys);
    }

    [Fact]
    public void The_values_of_accounts_that_are_gone_are_taken_away_and_nothing_else()
    {
        var own = new SettingOverrides();
        own.Set(SettingLayer.Exchange, Exchange, SettingCatalog.PollSeconds, "40");
        own.Set(SettingLayer.Account, Account, SettingCatalog.PollSeconds, "60");
        own.Set(SettingLayer.Account, OtherAccount, SettingCatalog.PollSeconds, "70");
        own.Set(SettingLayer.Account, "gone", SettingCatalog.PollSeconds, "80");

        Assert.Equal(2, own.Prune(new HashSet<string>([Account], StringComparer.Ordinal)));
        Assert.Equal([Account], own.Accounts.Keys);
        Assert.Equal([Exchange], own.Exchanges.Keys);
        Assert.Equal(0, own.Prune(new HashSet<string>([Account, OtherAccount], StringComparer.Ordinal)));
        Assert.Equal(1, own.Prune(new HashSet<string>(StringComparer.Ordinal)));
        Assert.Empty(own.Accounts);
        // An exchange is never gone: its values stay for the accounts connected there later.
        Assert.Equal([Exchange], own.Exchanges.Keys);
    }

    // ---- Judging what is stored ----------------------------------------------------------------

    [Fact]
    public void Judging_everything_names_every_value_that_cannot_be_used_in_a_fixed_order()
    {
        var own = new SettingOverrides();
        own.Set(SettingLayer.Account, "b-account", SettingCatalog.PollSeconds, "2");
        own.Set(SettingLayer.Account, "a-account", SettingCatalog.Convert, "maybe");
        own.Set(SettingLayer.Exchange, "okx", SettingCatalog.MaxPriceGapPercent, "50");
        own.Set(SettingLayer.Exchange, "binance", SettingCatalog.LockScope, "Everything");
        own.Set(SettingLayer.Exchange, "binance", SettingCatalog.AddressMaxAgeMinutes, "60");

        Assert.Equal(
        [
            "What one invoice holds: Choose one of the values offered.",
            "Largest price gap: Enter a number, 0.1 to 20, with a point for decimals.",
            "Sell what was received: Choose yes or no.",
            "Time between two reads of an account while an invoice waits: Enter a whole number from 5 to 600."
        ], own.Validate());
    }

    [Fact]
    public void Judging_one_exchange_or_one_account_leaves_what_the_others_hold_alone()
    {
        var own = new SettingOverrides();
        own.Set(SettingLayer.Exchange, Exchange, SettingCatalog.PollSeconds, "2");
        own.Set(SettingLayer.Exchange, OtherExchange, SettingCatalog.PollSeconds, "40");
        own.Set(SettingLayer.Account, Account, SettingCatalog.Convert, "maybe");
        own.Set(SettingLayer.Account, Account, SettingCatalog.PollSeconds, "50");
        own.Set(SettingLayer.Account, OtherAccount, SettingCatalog.PollSeconds, "60");

        Assert.Empty(own.Validate(SettingLayer.Exchange, OtherExchange));
        Assert.Empty(own.Validate(SettingLayer.Account, OtherAccount));
        Assert.Empty(own.Validate(SettingLayer.Account, "nobody"));
        Assert.Single(own.Validate(SettingLayer.Exchange, Exchange));
        Assert.Equal(["Sell what was received: Choose yes or no."], own.Validate(SettingLayer.Account, Account));
        // Only the settings that were just changed, where the caller names them.
        Assert.Empty(own.Validate(SettingLayer.Account, Account, new HashSet<string>([SettingCatalog.PollSeconds], StringComparer.Ordinal)));
        Assert.Single(own.Validate(SettingLayer.Account, Account, new HashSet<string>([SettingCatalog.Convert], StringComparer.Ordinal)));
        Assert.Empty(own.Validate(SettingLayer.Account, Account, new HashSet<string>(StringComparer.Ordinal)));
        Assert.Empty(own.Validate(SettingLayer.Store, "store"));
    }

    [Fact]
    public void A_value_that_is_too_long_is_named_before_it_is_read()
    {
        var own = new SettingOverrides();
        own.Exchanges[Exchange] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SettingCatalog.PollSeconds] = new string('4', SettingOverrides.MaxValueLength + 1)
        };

        Assert.Equal(["Time between two reads of an account while an invoice waits: the value is too long."], own.Validate());
        Assert.Equal(["Time between two reads of an account while an invoice waits: the value is too long."], own.Validate(SettingLayer.Exchange, Exchange));
    }

    [Fact]
    public void More_values_or_more_entries_than_the_document_takes_are_named()
    {
        var own = new SettingOverrides();
        own.Accounts[Account] = Enumerable.Range(0, SettingOverrides.MaxValuesPerEntry + 1)
            .ToDictionary(i => "Later" + i, _ => "1", StringComparer.Ordinal);
        Assert.Equal([Account + ": too many values."], own.Validate());
        Assert.Equal([Account + ": too many values."], own.Validate(SettingLayer.Account, Account));

        var many = new SettingOverrides();
        for (var i = 0; i <= SettingOverrides.MaxEntries; i++)
            many.Set(SettingLayer.Account, "account-" + i, SettingCatalog.PollSeconds, "40");
        Assert.Equal(["At most 256 exchanges and 256 accounts can have values of their own."], many.Validate());
        Assert.Equal(["At most 256 exchanges and 256 accounts can have values of their own."], many.Validate(SettingLayer.Account, "account-0"));
        many.Clear(SettingLayer.Account, "account-0");
        Assert.Empty(many.Validate());
    }

    // ---- Reading the document from the database ------------------------------------------------

    [Fact]
    public void The_values_are_part_of_the_store_s_document_and_come_back_as_they_were_written()
    {
        var store = new ExchangePayStoreSettings { PollSeconds = 20 };
        store.Overrides.Set(SettingLayer.Exchange, Exchange, SettingCatalog.PollSeconds, "40");
        store.Overrides.Set(SettingLayer.Exchange, Exchange, SettingCatalog.TargetAsset, "USDC");
        store.Overrides.Set(SettingLayer.Account, Account, SettingCatalog.Convert, "true");

        var json = JObject.Parse(store.ToJson());
        Assert.Equal("40", (string?)json["Overrides"]!["Exchanges"]![Exchange]![SettingCatalog.PollSeconds]);
        Assert.Equal("true", (string?)json["Overrides"]!["Accounts"]![Account]![SettingCatalog.Convert]);

        var again = ExchangePayStoreSettings.Parse(store.ToJson());
        Assert.Equal(store.ToJson(), again.ToJson());
        Assert.Equal(40, again.EffectiveFor(Exchange, OtherAccount).PollSeconds);
        Assert.Equal(20, again.EffectiveFor(OtherExchange, OtherAccount).PollSeconds);
        Assert.True(again.EffectiveFor(OtherExchange, Account).Settlement.Convert);
        Assert.Equal(store.ToJson(), store.AsStored().ToJson());
        Assert.Equal(store.ToJson(), store.Copy().ToJson());
    }

    [Fact]
    public void A_document_from_before_the_values_existed_has_none()
    {
        var old = ExchangePayStoreSettings.Parse("{\"Mode\":\"ExactAmount\",\"PollSeconds\":25}");

        Assert.True(old.Overrides.IsEmpty);
        Assert.Equal(25, old.EffectiveFor(Exchange, Account).PollSeconds);
        // The times that became settings read as what the plugin did before they were.
        Assert.Equal(60, old.PushedPollSeconds);
        Assert.Equal(180, old.LatePollSeconds);
        Assert.Equal(30, old.CatalogueMaxAgeMinutes);
        Assert.Equal(360, old.AddressMaxAgeMinutes);
        Assert.Empty(old.Validate());
    }

    [Theory]
    [InlineData("{\"Overrides\":null}")]
    [InlineData("{\"Overrides\":{}}")]
    [InlineData("{\"Overrides\":{\"Exchanges\":null,\"Accounts\":null}}")]
    [InlineData("{\"Overrides\":{\"Exchanges\":{\"okx\":null},\"Accounts\":{\"a\":{}}}}")]
    [InlineData("{\"Overrides\":{\"Exchanges\":{\"okx\":{\"PollSeconds\":null,\"LatePollSeconds\":\"  \"}}}}")]
    public void A_document_with_nothing_usable_where_the_values_are_reads_as_one_without_values(string json)
    {
        var settings = ExchangePayStoreSettings.Parse(json);

        Assert.True(settings.Overrides.IsEmpty);
        Assert.Equal(15, settings.EffectiveFor(Exchange, "a").PollSeconds);
    }

    [Theory]
    [InlineData("{\"Overrides\":\"none\"}")]
    [InlineData("{\"Overrides\":{\"Exchanges\":[1,2]}}")]
    [InlineData("{\"Overrides\":{\"Accounts\":{\"a\":\"text\"}}}")]
    public void A_damaged_document_falls_back_to_the_defaults_and_does_not_take_the_store_down(string json)
    {
        var settings = ExchangePayStoreSettings.Parse(json);

        Assert.True(settings.Overrides.IsEmpty);
        Assert.Equal(new ExchangePayStoreSettings().ToJson(), settings.ToJson());
    }

    [Fact]
    public void What_is_read_from_the_database_is_brought_to_one_spelling_and_what_is_empty_or_too_long_is_dropped()
    {
        var longKey = new string('k', SettingOverrides.MaxKeyLength + 1);
        var longValue = new string('9', SettingOverrides.MaxValueLength + 1);
        var longId = new string('i', SettingOverrides.MaxIdLength + 1);
        var json = new JObject
        {
            ["Overrides"] = new JObject
            {
                ["Exchanges"] = new JObject
                {
                    ["OKX"] = new JObject { [" PollSeconds "] = " 40 ", [longKey] = "1", ["LatePollSeconds"] = longValue },
                    [" okx "] = new JObject { ["PushedPollSeconds"] = "90" },
                    ["  "] = new JObject { ["PollSeconds"] = "50" },
                    [longId] = new JObject { ["PollSeconds"] = "50" }
                },
                ["Accounts"] = new JObject
                {
                    [" " + Account + " "] = new JObject { ["PollSeconds"] = "60", [""] = "7" },
                    ["empty"] = new JObject()
                }
            }
        }.ToString();

        var settings = ExchangePayStoreSettings.Parse(json);

        Assert.Equal(["okx"], settings.Overrides.Exchanges.Keys);
        Assert.Equal(["PollSeconds", "PushedPollSeconds"], settings.Overrides.Exchanges["okx"].Keys.Order(StringComparer.Ordinal));
        Assert.Equal("40", settings.Overrides.Exchanges["okx"]["PollSeconds"]);
        Assert.Equal([Account], settings.Overrides.Accounts.Keys);
        Assert.Equal(["PollSeconds"], settings.Overrides.Accounts[Account].Keys);
        Assert.Equal(60, settings.EffectiveFor("okx", Account).PollSeconds);
        Assert.Equal(90, settings.EffectiveFor("okx", Account).PushedPollSeconds);
    }

    [Fact]
    public void Of_more_entries_than_the_document_takes_the_first_by_their_ids_are_kept()
    {
        var accounts = new JObject();
        // Written in the opposite order of the ids: what is kept does not depend on how they were stored.
        for (var i = SettingOverrides.MaxEntries + 9; i >= 0; i--)
            accounts[$"account-{i:D4}"] = new JObject { ["PollSeconds"] = "40" };
        var values = new JObject();
        for (var i = SettingOverrides.MaxValuesPerEntry + 4; i >= 0; i--)
            values[$"Later{i:D3}"] = "1";
        var json = new JObject { ["Overrides"] = new JObject { ["Accounts"] = accounts, ["Exchanges"] = new JObject { ["okx"] = values } } }.ToString();

        var settings = ExchangePayStoreSettings.Parse(json);

        Assert.Equal(SettingOverrides.MaxEntries, settings.Overrides.Accounts.Count);
        Assert.Contains("account-0000", settings.Overrides.Accounts.Keys);
        Assert.Contains($"account-{SettingOverrides.MaxEntries - 1:D4}", settings.Overrides.Accounts.Keys);
        Assert.DoesNotContain($"account-{SettingOverrides.MaxEntries:D4}", settings.Overrides.Accounts.Keys);
        Assert.Equal(SettingOverrides.MaxValuesPerEntry, settings.Overrides.Exchanges["okx"].Count);
        Assert.Contains("Later000", settings.Overrides.Exchanges["okx"].Keys);
        Assert.DoesNotContain($"Later{SettingOverrides.MaxValuesPerEntry:D3}", settings.Overrides.Exchanges["okx"].Keys);
    }

    [Fact]
    public void What_a_newer_version_wrote_beside_the_values_survives_a_save_by_this_one()
    {
        var json = "{\"Overrides\":{\"Exchanges\":{\"okx\":{\"PollSeconds\":\"40\"}},\"Accounts\":{},\"Groups\":{\"vip\":{\"PollSeconds\":\"5\"}}}}";

        var written = JObject.Parse(ExchangePayStoreSettings.Parse(json).ToJson());

        Assert.Equal("5", (string?)written["Overrides"]!["Groups"]!["vip"]!["PollSeconds"]);
        Assert.Equal("40", (string?)written["Overrides"]!["Exchanges"]!["okx"]!["PollSeconds"]);
    }

    [Fact]
    public void The_store_s_new_times_are_checked_and_brought_into_range_like_its_other_values()
    {
        var settings = new ExchangePayStoreSettings { PushedPollSeconds = 14, LatePollSeconds = 3601, CatalogueMaxAgeMinutes = 4, AddressMaxAgeMinutes = -1 };

        Assert.Equal(
        [
            "The time between two reads while the exchange reports deposits by itself must be between 15 and 3600 seconds.",
            "The time between two reads for late payments must be between 30 and 3600 seconds.",
            "The time after which assets and networks are read again must be between 5 and 1440 minutes.",
            "The time after which a deposit address is asked for again must be between 0 and 10080 minutes."
        ], settings.Validate());

        settings.Normalize();
        Assert.Equal(15, settings.PushedPollSeconds);
        Assert.Equal(3600, settings.LatePollSeconds);
        Assert.Equal(5, settings.CatalogueMaxAgeMinutes);
        Assert.Equal(0, settings.AddressMaxAgeMinutes);
        Assert.Empty(settings.Validate());

        var edges = new ExchangePayStoreSettings { PushedPollSeconds = 3600, LatePollSeconds = 30, CatalogueMaxAgeMinutes = 1440, AddressMaxAgeMinutes = 10080 };
        Assert.Empty(edges.Validate());
    }
}
