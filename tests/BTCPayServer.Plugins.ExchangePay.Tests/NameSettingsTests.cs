using BTCPayServer.Plugins.ExchangePay.Configuration;
using ExchangePay.Core.Catalog;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The names a store's owner gives assets and networks, as they are kept in the store's settings: what is
/// refused with a sentence, what a read from the database makes of values nobody checked, and what stays
/// when a version that does not know a part saves.
/// </summary>
public sealed class NameSettingsTests
{
    private static NameSettings Names(Action<NameSettings> fill)
    {
        var names = new NameSettings();
        fill(names);
        return names;
    }

    // ---- Codes and ids --------------------------------------------------------------------------

    [Theory]
    [InlineData("USDT", "USDT")]
    [InlineData(" usdt ", "USDT")]
    [InlineData("Btc", "BTC")]
    [InlineData("A", "A")]
    [InlineData("A1B2C3D4E5", "A1B2C3D4E5")]
    public void An_asset_code_has_one_spelling(string typed, string code) => Assert.Equal(code, NameSettings.AssetCode(typed));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1INCH")]
    [InlineData("US DT")]
    [InlineData("USDT-TRON")]
    [InlineData("A1B2C3D4E5F")]
    [InlineData("ÜSDT")]
    [InlineData("<b>")]
    public void What_can_not_be_an_asset_code_is_none(string? typed) => Assert.Null(NameSettings.AssetCode(typed));

    [Theory]
    [InlineData("tron", "tron")]
    [InlineData(" Tron ", "tron")]
    [InlineData("BNB-SMART-CHAIN", "bnb-smart-chain")]
    [InlineData("x-somechain", "x-somechain")]
    [InlineData("zksync2", "zksync2")]
    public void A_network_id_has_one_spelling(string typed, string id) => Assert.Equal(id, NameSettings.NetworkId(typed));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("-tron")]
    [InlineData("tron-")]
    [InlineData("tron chain")]
    [InlineData("tron_chain")]
    [InlineData("trön")]
    [InlineData("tron/1")]
    [InlineData("<b>")]
    public void What_can_not_be_a_network_id_is_none(string? typed) => Assert.Null(NameSettings.NetworkId(typed));

    [Fact]
    public void A_network_id_longer_than_the_longest_is_none()
    {
        Assert.Equal(new string('a', NameSettings.MaxNetworkIdLength), NameSettings.NetworkId(new string('a', NameSettings.MaxNetworkIdLength)));
        Assert.Null(NameSettings.NetworkId(new string('a', NameSettings.MaxNetworkIdLength + 1)));
    }

    // ---- What is refused --------------------------------------------------------------------------

    [Fact]
    public void Names_that_can_be_kept_have_nothing_wrong_with_them()
    {
        Assert.Empty(new NameSettings().Validate());
        Assert.Empty(Names(n =>
        {
            n.PreferBuiltIn = true;
            n.Assets["USDT"] = "Dollar (Tether)";
            n.Assets["BTC"] = new string('n', NameBook.MaxNameLength);
            n.Networks["tron"] = new NetworkNameSettings { Name = "Tron", TxUrl = "https://explorer.example/tx/{0}", Memo = false };
            n.Networks["x-somechain"] = new NetworkNameSettings { Memo = true };
            n.Networks["ton"] = new NetworkNameSettings { TxUrl = "https://explorer.example/ton?tx={0}" };
        }).Validate());
    }

    [Fact]
    public void A_name_that_is_too_long_is_said_once_however_many_are()
    {
        var tooLong = new string('n', NameBook.MaxNameLength + 1);

        var errors = Names(n =>
        {
            n.Assets["USDT"] = tooLong;
            n.Assets["BTC"] = tooLong;
            n.Networks["tron"] = new NetworkNameSettings { Name = tooLong };
        }).Validate();

        Assert.Equal(["A name can have at most 60 characters."], errors);
    }

    [Fact]
    public void Blanks_around_a_name_do_not_count_for_its_length()
    {
        var name = "  " + new string('n', NameBook.MaxNameLength) + "   ";

        Assert.Empty(Names(n => n.Assets["USDT"] = name).Validate());
    }

    [Fact]
    public void A_code_or_an_id_that_is_none_is_named_in_the_sentence_and_cut_when_it_is_long()
    {
        var errors = Names(n =>
        {
            n.Assets["US DT"] = "Dollar";
            n.Assets["A-very-long-key-that-is-no-code-at-all"] = "Other";
            n.Networks["Tron Chain"] = new NetworkNameSettings { Name = "Tron" };
        }).Validate();

        Assert.Equal(3, errors.Count);
        Assert.Contains("\"US DT\" is not an asset code: 1 to 10 letters or digits, starting with a letter.", errors);
        Assert.Contains("\"A-very-long-key-that…\" is not an asset code: 1 to 10 letters or digits, starting with a letter.", errors);
        Assert.Contains("\"Tron Chain\" is not the id of a network: lower case letters, digits and dashes.", errors);
    }

    [Theory]
    [InlineData("http://explorer.example/tx/{0}", "A block explorer address must start with https://.")]
    [InlineData("javascript:alert({0})", "A block explorer address must start with https://.")]
    [InlineData("explorer.example/tx/{0}", "A block explorer address must start with https://.")]
    [InlineData("https://explorer.example/tx/", "A block explorer address must hold {0} once, where the transaction id goes.")]
    [InlineData("https://explorer.example/{0}/{0}", "A block explorer address must hold {0} once, where the transaction id goes.")]
    [InlineData("https://explorer.example/tx/{0} now", "A block explorer address can't hold spaces, quotes, brackets or backslashes.")]
    [InlineData("https://explorer.example/tx/{0}\"onclick=\"x", "A block explorer address can't hold spaces, quotes, brackets or backslashes.")]
    [InlineData("https://explorer.example/tx/{0}<b>", "A block explorer address can't hold spaces, quotes, brackets or backslashes.")]
    [InlineData("https://{0}.example/tx", "A block explorer address must hold {0} after the site's name, for example https://example.com/tx/{0}.")]
    [InlineData("https://explorer.example{0}", "A block explorer address must hold {0} after the site's name, for example https://example.com/tx/{0}.")]
    [InlineData("https://user:word@explorer.example/tx/{0}", "This is not an address a browser can open.")]
    public void An_explorer_address_that_can_not_be_used_is_refused_with_the_reason(string address, string reason)
    {
        var errors = Names(n => n.Networks["tron"] = new NetworkNameSettings { TxUrl = address }).Validate();

        Assert.Equal([reason], errors);
    }

    [Fact]
    public void An_explorer_address_longer_than_the_longest_is_refused()
    {
        var address = "https://explorer.example/tx/{0}?" + new string('a', NameBook.MaxTxUrlLength);

        Assert.Equal(["A block explorer address can have at most 200 characters."],
            Names(n => n.Networks["tron"] = new NetworkNameSettings { TxUrl = address }).Validate());
    }

    [Fact]
    public void More_entries_than_a_store_can_have_are_refused()
    {
        var errors = Names(n =>
        {
            // More codes than the rule for a code allows are not needed: the count is what is checked.
            for (var i = 0; i <= NameSettings.MaxEntries; i++)
            {
                n.Assets["A" + i] = "Name " + i;
                n.Networks["x-" + i] = new NetworkNameSettings { Memo = true };
            }
        }).Validate();

        Assert.Equal(["A store can name at most 500 assets by hand.", "A store can change at most 500 networks by hand."], errors);
    }

    // ---- What a read from the database makes of it ------------------------------------------------

    [Fact]
    public void Values_nobody_checked_are_brought_to_their_one_spelling_and_the_unusable_ones_are_dropped()
    {
        var names = Names(n =>
        {
            n.Assets[" usdt "] = "  Dollar \n (Tether)  ";
            n.Assets["US DT"] = "Not a code";
            n.Assets["BTC"] = "   ";
            n.Assets["ETH"] = null!;
            n.Networks[" TRON "] = new NetworkNameSettings { Name = " My \t Tron ", TxUrl = " https://explorer.example/tx/{0} ", Memo = true };
            n.Networks["ethereum"] = new NetworkNameSettings { Name = "  ", TxUrl = "http://explorer.example/{0}" };
            n.Networks["bad id"] = new NetworkNameSettings { Name = "Dropped" };
            n.Networks["ton"] = null!;
            n.Networks["solana"] = new NetworkNameSettings { TxUrl = "javascript:alert({0})", Memo = false };
        }).Normalize();

        Assert.Equal(new Dictionary<string, string> { ["USDT"] = "Dollar (Tether)" }, names.Assets);
        Assert.Equal(["solana", "tron"], names.Networks.Keys.Order());
        var tron = names.Networks["tron"];
        Assert.Equal(("My Tron", "https://explorer.example/tx/{0}", true), (tron.Name, tron.TxUrl, tron.Memo));
        // What is left of an entry whose address can't be used is what can: its word on the memo.
        var solana = names.Networks["solana"];
        Assert.Equal(((string?)null, (string?)null, false), (solana.Name, solana.TxUrl, solana.Memo));
        // What is kept has nothing wrong with it.
        Assert.Empty(names.Validate());
    }

    [Fact]
    public void A_name_longer_than_the_longest_is_cut_when_it_is_read_and_never_shown_whole()
    {
        var names = Names(n => n.Assets["USDT"] = new string('n', 500)).Normalize();

        Assert.Equal(NameBook.MaxNameLength, names.Assets["USDT"].Length);
    }

    [Fact]
    public void Of_more_entries_than_a_store_can_have_the_first_ones_are_kept()
    {
        var names = Names(n =>
        {
            for (var i = 0; i < NameSettings.MaxEntries + 20; i++)
            {
                n.Assets["A" + i] = "Name " + i;
                n.Networks["x-" + i] = new NetworkNameSettings { Memo = true };
            }
        }).Normalize();

        Assert.Equal((NameSettings.MaxEntries, NameSettings.MaxEntries), (names.Assets.Count, names.Networks.Count));
        Assert.Empty(names.Validate());
    }

    [Fact]
    public void The_same_code_in_two_spellings_is_one_entry()
    {
        var names = new NameSettings { Assets = new Dictionary<string, string>(StringComparer.Ordinal) { ["usdt"] = "First", ["USDT"] = "Second" } }.Normalize();

        Assert.Equal(["USDT"], names.Assets.Keys);
        Assert.Equal("First", names.Assets["usdt"]);
    }

    // ---- In the store's settings ------------------------------------------------------------------

    [Fact]
    public void A_store_that_never_named_anything_has_empty_names()
    {
        foreach (var json in new[] { null, "", "{}", "{\"Names\":null}", "{\"Names\":{}}", "{\"Names\":{\"Assets\":null,\"Networks\":null}}" })
        {
            var names = ExchangePayStoreSettings.Parse(json).Names;

            Assert.NotNull(names);
            Assert.False(names.PreferBuiltIn);
            Assert.Empty(names.Assets);
            Assert.Empty(names.Networks);
            Assert.Empty(names.NetworkOverrides());
        }
    }

    [Fact]
    public void The_names_go_through_the_store_s_settings_and_come_back_the_same()
    {
        var settings = new ExchangePayStoreSettings
        {
            Names = Names(n =>
            {
                n.PreferBuiltIn = true;
                n.Assets["USDT"] = "Dollar (Tether)";
                n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron", TxUrl = "https://explorer.example/tx/{0}", Memo = true };
                n.Networks["ton"] = new NetworkNameSettings { Memo = false };
            })
        };

        var back = ExchangePayStoreSettings.Parse(settings.ToJson()).Names;

        Assert.True(back.PreferBuiltIn);
        Assert.Equal(new Dictionary<string, string> { ["USDT"] = "Dollar (Tether)" }, back.Assets);
        Assert.Equal("Dollar (Tether)", back.Assets["usdt"]);
        Assert.Equal(["ton", "tron"], back.Networks.Keys.Order());
        Assert.Equal(new NetworkNameOverride("My Tron", "https://explorer.example/tx/{0}", true), back.NetworkOverrides()["tron"]);
        Assert.Equal(new NetworkNameOverride(null, null, false), back.NetworkOverrides()["ton"]);
        // A part that is not set says nothing; the memo's "no" is a word of its own and is kept.
        var ton = (JObject)JObject.Parse(settings.ToJson())["Names"]!["Networks"]!["ton"]!;
        Assert.Equal(JTokenType.Null, ton["Name"]!.Type);
        Assert.False(ton["Memo"]!.Value<bool>());
    }

    [Fact]
    public void What_a_newer_version_wrote_into_the_names_is_kept_when_this_one_saves()
    {
        const string json = """
            {"Names":{"PreferBuiltIn":true,"Later":{"x":1},
              "Assets":{"USDT":"Dollar"},
              "Networks":{"tron":{"Name":"My Tron","Icon":"tron.svg"},"ton":{"Icon":"ton.svg"}}}}
            """;

        var written = JObject.Parse(ExchangePayStoreSettings.Parse(json).AsStored().ToJson());

        var names = (JObject)written["Names"]!;
        Assert.Equal(1, names["Later"]!["x"]!.Value<int>());
        Assert.Equal("tron.svg", names["Networks"]!["tron"]!["Icon"]!.Value<string>());
        Assert.Equal("My Tron", names["Networks"]!["tron"]!["Name"]!.Value<string>());
        // An entry that holds only what a newer version wrote is not empty: it stays.
        Assert.Equal("ton.svg", names["Networks"]!["ton"]!["Icon"]!.Value<string>());
    }

    [Fact]
    public void The_book_of_a_store_s_names_puts_the_owner_s_first()
    {
        var names = Names(n =>
        {
            n.Assets["USDT"] = "Dollar (Tether)";
            n.Networks["tron"] = new NetworkNameSettings { Name = "My Tron", TxUrl = "https://explorer.example/tx/{0}" };
        });
        const string txId = "9f3c2b7a1d4e5f60718293a4b5c6d7e8f9a0b1c2d3e4f5061728394a5b6c7d8e";

        var assets = ExchangePayAssets.FromConfiguration(null).Catalog;
        var book = Services.StoreNames.Build(assets, [], names);
        var plain = Services.StoreNames.Build(assets, [], null);

        Assert.Equal(("Dollar (Tether)", "My Tron"), (book.Asset("USDT"), book.Network("tron")));
        Assert.Equal("https://explorer.example/tx/" + txId, book.TxLink("tron", txId));
        Assert.Equal(("Tether USD", "Tron (TRC20)"), (plain.Asset("USDT"), plain.Network("tron")));
        Assert.NotEqual(book.TxLink("tron", txId), plain.TxLink("tron", txId));
        Assert.False(plain.PreferBuiltIn);
    }
}
