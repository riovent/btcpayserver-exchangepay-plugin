using ExchangePay.Core.Catalog;

namespace ExchangePay.Core.Tests;

public class NameBookTests
{
    private static readonly AssetCatalog Assets = new(AssetCatalog.ParseExtra("ARKM,MYCOIN:6:1:My Coin"));

    private static AssetNetwork Entry(string asset, string networkId, string chain, string? chainName = null, string? assetName = null, string? exchangeAsset = null) =>
        new() { Asset = asset, NetworkId = networkId, Chain = chain, ChainName = chainName, AssetName = assetName, ExchangeAsset = exchangeAsset };

    private static NameBook Book(
        IEnumerable<IReadOnlyList<AssetNetwork>>? catalogues = null,
        IReadOnlyDictionary<string, string>? assetNames = null,
        IReadOnlyDictionary<string, NetworkNameOverride>? networks = null,
        bool preferBuiltIn = false) =>
        new(Assets, catalogues, assetNames, networks, preferBuiltIn);

    // ---- Assets --------------------------------------------------------------------------------

    [Fact]
    public void An_asset_goes_by_the_exchanges_name_before_the_built_in_one()
    {
        var book = Book([[Entry("USDT", "tron", "TRX", assetName: "TetherUS")]]);
        Assert.Equal(new ResolvedName("TetherUS", NameSource.Exchange), book.AssetName("USDT"));
        Assert.Equal("TetherUS", book.Asset("usdt"));
        Assert.Equal("TetherUS", book.ExchangeAssetName("USDT"));
        Assert.Equal("Tether USD", book.BuiltInAssetName("USDT"));
        Assert.Null(book.OwnerAssetName("USDT"));
    }

    [Fact]
    public void An_asset_no_exchange_names_goes_by_the_built_in_name()
    {
        var book = Book([[Entry("USDT", "tron", "TRX")]]);
        Assert.Equal(new ResolvedName("Tether USD", NameSource.BuiltIn), book.AssetName("USDT"));
        Assert.Equal(new ResolvedName("My Coin", NameSource.BuiltIn), book.AssetName("MYCOIN"));
    }

    [Fact]
    public void An_asset_nothing_names_goes_by_its_code()
    {
        var book = Book();
        // An extra asset without a name has its code as name in the list, and a code is not a name.
        Assert.Null(book.BuiltInAssetName("ARKM"));
        Assert.Equal(new ResolvedName("ARKM", NameSource.Code), book.AssetName("arkm"));
        // An asset the server does not have at all.
        Assert.Equal(new ResolvedName("NOPE", NameSource.Code), book.AssetName(" nope "));
        // Built in under its code only.
        Assert.Equal(new ResolvedName("XRP", NameSource.Code), book.AssetName("XRP"));
        Assert.Null(book.BuiltInAssetName(" xrp "));
    }

    [Fact]
    public void A_built_in_name_that_is_the_code_in_other_letters_is_a_name()
    {
        var book = Book([[Entry("PEPE", "ethereum", "ETH", assetName: "PEPE"), Entry("DAI", "ethereum", "ETH", assetName: "dai")]]);
        // That is how the asset is written; its code in capitals would be a step back.
        Assert.Equal(new ResolvedName("Pepe", NameSource.BuiltIn), book.AssetName("PEPE"));
        Assert.Equal(new ResolvedName("Dai", NameSource.BuiltIn), book.AssetName("dai"));
        Assert.Equal("Pepe", book.BuiltInAssetName(" pepe "));
        // An exchange that writes the code again, in whatever letters, has still named nothing.
        Assert.Null(book.ExchangeAssetName("PEPE"));
        Assert.Null(book.ExchangeAssetName("DAI"));
    }

    [Fact]
    public void Every_built_in_asset_is_shown_as_the_list_writes_it()
    {
        var book = Book();
        Assert.All(AssetCatalog.BuiltIn, asset =>
        {
            var shown = book.AssetName(asset.Code);
            Assert.Equal(asset.Name, shown.Text);
            Assert.Equal(asset.Name == asset.Code ? NameSource.Code : NameSource.BuiltIn, shown.Source);
        });
    }

    [Fact]
    public void The_owners_name_of_an_asset_comes_before_every_other()
    {
        var book = Book(
            [[Entry("USDT", "tron", "TRX", assetName: "TetherUS")]],
            assetNames: new Dictionary<string, string> { ["usdt"] = "  Dollar \n (Tether) ", ["BTC"] = "   ", ["  "] = "Nothing" });
        Assert.Equal(new ResolvedName("Dollar (Tether)", NameSource.Owner), book.AssetName("USDT"));
        Assert.Equal("Dollar (Tether)", book.OwnerAssetName("USDT"));
        // An empty name is no name: the next source is used.
        Assert.Null(book.OwnerAssetName("BTC"));
        Assert.Equal(new ResolvedName("Bitcoin", NameSource.BuiltIn), book.AssetName("BTC"));
    }

    [Theory]
    // Bybit repeats the code in its name field.
    [InlineData("USDT", null, "USDT")]
    [InlineData("USDT", null, "usdt")]
    // Kraken's own code of the asset.
    [InlineData("BTC", "XBT", "XBT")]
    [InlineData("USDT", null, "")]
    [InlineData("USDT", null, "   ")]
    [InlineData("USDT", null, null)]
    public void An_exchange_that_only_repeats_the_code_has_not_named_the_asset(string asset, string? exchangeAsset, string? name)
    {
        var entry = Entry(asset, "tron", "TRX", assetName: name, exchangeAsset: exchangeAsset);
        Assert.Null(NameBook.AssetNameOf(entry));
        Assert.Null(Book([[entry]]).ExchangeAssetName(asset));
    }

    [Fact]
    public void The_first_account_that_names_an_asset_gives_its_name()
    {
        var book = Book(
        [
            // The first account lists the asset without a name, the second and third name it differently.
            [Entry("USDT", "tron", "TRX", assetName: "USDT")],
            [Entry("USDT", "ethereum", "ETH", assetName: "Tether"), Entry("BTC", "bitcoin", "BTC", assetName: "Bitcoin Core")],
            [Entry("USDT", "tron", "TRX", assetName: "TetherUS"), Entry("BTC", "bitcoin", "BTC", assetName: "BTC Coin")]
        ]);
        Assert.Equal("Tether", book.Asset("USDT"));
        Assert.Equal("Bitcoin Core", book.Asset("BTC"));
    }

    [Fact]
    public void Built_in_names_come_first_when_the_owner_asks_for_that()
    {
        var catalogues = new IReadOnlyList<AssetNetwork>[]
        {
            [
                Entry("USDT", "avalanche-c", "AVAXC", chainName: "AVAX C-Chain", assetName: "TetherUS"),
                Entry("ARKM", "x-newchain1", "NEWCHAIN1", chainName: "Brand New Chain", assetName: "Arkham")
            ]
        };
        var book = Book(catalogues, preferBuiltIn: true);
        Assert.True(book.PreferBuiltIn);
        Assert.Equal(new ResolvedName("Tether USD", NameSource.BuiltIn), book.AssetName("USDT"));
        Assert.Equal(new ResolvedName("Avalanche C-Chain", NameSource.BuiltIn), book.NetworkName("avalanche-c"));
        // Where the plugin's list has no name, the exchange's is still better than a code.
        Assert.Equal(new ResolvedName("Arkham", NameSource.Exchange), book.AssetName("ARKM"));
        Assert.Equal(new ResolvedName("Brand New Chain", NameSource.Exchange), book.NetworkName("x-newchain1"));

        // The owner's own names stay first either way.
        var owned = Book(catalogues,
            assetNames: new Dictionary<string, string> { ["USDT"] = "Dollar" },
            networks: new Dictionary<string, NetworkNameOverride> { ["avalanche-c"] = new("Avalanche") },
            preferBuiltIn: true);
        Assert.Equal(new ResolvedName("Dollar", NameSource.Owner), owned.AssetName("USDT"));
        Assert.Equal(new ResolvedName("Avalanche", NameSource.Owner), owned.NetworkName("avalanche-c"));

        Assert.False(Book(catalogues).PreferBuiltIn);
        Assert.Equal(new ResolvedName("TetherUS", NameSource.Exchange), Book(catalogues).AssetName("USDT"));
        Assert.Equal(new ResolvedName("AVAX C-Chain", NameSource.Exchange), Book(catalogues).NetworkName("avalanche-c"));
    }

    // ---- Networks ------------------------------------------------------------------------------

    [Theory]
    // The exchange's own words for a network the plugin knows are shown as the exchange gives them.
    [InlineData("avalanche-c", "AVAXC", "AVAX C-Chain", "AVAX C-Chain")]
    [InlineData("bsc", "BSC", "BSC (BEP20)", "BSC (BEP20)")]
    [InlineData("ethereum", "ETH", "ETH/ERC20", "ETH/ERC20")]
    [InlineData("arbitrum", "ARBI", "Arbitrum One (Bridged)", "Arbitrum One (Bridged)")]
    // A code, a short name or the very name the plugin has says nothing its fuller name does not.
    [InlineData("tron", "TRX", "TRC20", null)]
    [InlineData("tron", "TRX", "trc20", null)]
    [InlineData("tron", "TRX", "TRX", null)]
    [InlineData("tron", "TRX", "Tron", null)]
    [InlineData("tron", "TRX", "Tron (TRC20)", null)]
    [InlineData("tron", "TRX", "tron", null)]
    [InlineData("tron", "TRX", "USDT", null)]
    [InlineData("ethereum", "eth", "ERC20", null)]
    [InlineData("ethereum", "eth", "Ethereum", null)]
    [InlineData("bitcoin", "btc-main", "BTC", null)]
    [InlineData("bitcoin", "BTC", "Bitcoin", null)]
    [InlineData("bsc", "BSC", "BNB Smart Chain", null)]
    [InlineData("bsc", "BSC", "BEP20", null)]
    [InlineData("xrp", "XRP", "Ripple", null)]
    [InlineData("tron", "TRX", null, null)]
    [InlineData("tron", "TRX", "  ", null)]
    // A network the plugin's list does not know: the exchange's word is all there is, down to its code.
    [InlineData("x-newchain1", "NEWCHAIN1", "Brand New Chain", "Brand New Chain")]
    [InlineData("x-newchain1", "NEWCHAIN1", "NEWCHAIN1", "NEWCHAIN1")]
    [InlineData("x-newchain1", "NEWCHAIN1", null, "NEWCHAIN1")]
    [InlineData("x-newchain1", "NEWCHAIN1", " \t ", "NEWCHAIN1")]
    public void An_exchanges_name_of_a_network_counts_only_when_it_says_more_than_a_code(string networkId, string chain, string? chainName, string? expected)
    {
        var entry = Entry("USDT", networkId, chain, chainName);
        Assert.Equal(expected, NameBook.NetworkNameOf(entry));
        Assert.Equal(expected, Book([[entry]]).ExchangeNetworkName(networkId));
    }

    [Fact]
    public void A_network_goes_by_the_exchanges_name_then_the_built_in_one_then_its_code()
    {
        var book = Book(
        [
            [Entry("USDT", "tron", "TRX", "TRC20"), Entry("USDT", "avalanche-c", "AVAXC", "AVAX C-Chain"), Entry("USDT", "x-newchain1", "NEWCHAIN1", "Brand New Chain")]
        ]);
        Assert.Equal(new ResolvedName("AVAX C-Chain", NameSource.Exchange), book.NetworkName("avalanche-c"));
        Assert.Equal(new ResolvedName("Tron (TRC20)", NameSource.BuiltIn), book.NetworkName("tron"));
        Assert.Equal(new ResolvedName("Brand New Chain", NameSource.Exchange), book.NetworkName("x-newchain1"));
        Assert.Equal("Tron (TRC20)", book.Network("tron"));
        Assert.Equal("Tron (TRC20)", NameBook.BuiltInNetworkName("tron"));
        Assert.Null(NameBook.BuiltInNetworkName("x-newchain1"));

        // A network no account of the store lists any more: what was recorded with the deposit, then the code.
        Assert.Equal(new ResolvedName("Old Chain", NameSource.Exchange), book.NetworkName("x-oldchain", "  Old\tChain "));
        Assert.Equal(new ResolvedName("OLDCHAIN", NameSource.Code), book.NetworkName("x-oldchain"));
        Assert.Equal(new ResolvedName("OLDCHAIN", NameSource.Code), book.NetworkName("x-oldchain", "  "));
        // For a network that has a name, what was recorded is not asked.
        Assert.Equal("Tron (TRC20)", book.Network("tron", "TRX"));
        Assert.Equal("AVAX C-Chain", book.Network("avalanche-c", "AVAXC"));
    }

    [Fact]
    public void The_first_account_that_names_a_network_gives_its_name()
    {
        var book = Book(
        [
            [Entry("USDT", "avalanche-c", "AVAXC", "AVAXC")],
            [Entry("USDC", "avalanche-c", "avacchain", "Avalanche C-Chain"), Entry("USDT", "bsc", "BSC", "BSC (BEP20)")],
            [Entry("USDT", "avalanche-c", "CAVAX", "AVAX C-Chain"), Entry("USDT", "bsc", "bsc", "BNB Chain")],
            [Entry("USDT", "avalanche-c", "AVAX_C", "Avalanche C")]
        ]);
        Assert.Equal("AVAX C-Chain", book.Network("avalanche-c"));
        Assert.Equal("BSC (BEP20)", book.Network("bsc"));
    }

    [Fact]
    public void The_owners_settings_of_a_network_come_first_and_each_part_stands_alone()
    {
        var book = Book(
            [[Entry("USDT", "avalanche-c", "AVAXC", "AVAX C-Chain")]],
            networks: new Dictionary<string, NetworkNameOverride>
            {
                ["avalanche-c"] = new("  Avalanche  "),
                ["tron"] = new(TxUrl: " https://example.com/tron/{0} "),
                ["bitcoin"] = new(Memo: true),
                ["xrp"] = new(Memo: false),
                // Nothing usable is the same as nothing set.
                ["ethereum"] = new("  ", "   "),
                ["solana"] = new(TxUrl: "http://example.com/tx/{0}"),
                ["  "] = new("Nowhere")
            });

        Assert.Equal(new ResolvedName("Avalanche", NameSource.Owner), book.NetworkName("avalanche-c"));
        Assert.Equal(new NetworkNameOverride("Avalanche"), book.OwnerNetwork("avalanche-c"));
        // Only the explorer was set for Tron: the name stays the built-in one.
        Assert.Equal(new ResolvedName("Tron (TRC20)", NameSource.BuiltIn), book.NetworkName("tron"));
        Assert.Equal("https://example.com/tron/{0}", book.TxUrl("tron"));
        Assert.Equal("https://example.com/tron/{0}", book.OwnerNetwork("tron")!.TxUrl);
        Assert.Null(book.OwnerNetwork("ethereum"));
        // An address that can't be used is dropped, and the built-in one is used.
        Assert.Null(book.OwnerNetwork("solana"));
        Assert.Equal("https://solscan.io/tx/{0}", book.TxUrl("solana"));
        Assert.Equal(new NetworkNameOverride(Memo: true), book.OwnerNetwork("bitcoin"));
        Assert.Null(book.OwnerNetwork("litecoin"));
    }

    [Fact]
    public void The_book_without_a_store_is_the_plugins_own_list()
    {
        var book = NameBook.BuiltIn;
        Assert.False(book.PreferBuiltIn);
        Assert.Equal("Tron (TRC20)", book.Network("tron"));
        Assert.Equal("NEWCHAIN1", book.Network("x-newchain1"));
        Assert.Equal("Brand New Chain", book.Network("x-newchain1", "Brand New Chain"));
        // It has no asset list: an asset goes by its code.
        Assert.Equal(new ResolvedName("USDT", NameSource.Code), book.AssetName("usdt"));
        Assert.True(book.MemoWhenExchangeIsSilent("xrp"));
        Assert.Equal("https://mempool.space/tx/{0}", book.TxUrl("bitcoin"));
    }

    [Fact]
    public void Entries_that_name_nothing_are_passed_over()
    {
        var book = Book(
        [
            null!,
            [null!, Entry("", "tron", "TRX", "Tron Net", "Nameless"), Entry("USDT", "", "TRX", "Tron Net", "TetherUS")],
            [Entry("USDT", "tron", "TRX", "Tron Net", "Tether")]
        ]);
        Assert.Equal("Tether", book.Asset("USDT"));
        Assert.Equal("Tron Net", book.Network("tron"));
    }

    // ---- Memo ----------------------------------------------------------------------------------

    [Fact]
    public void The_memo_of_a_silent_exchange_is_the_owners_setting_and_otherwise_the_plugins_list()
    {
        var book = Book(networks: new Dictionary<string, NetworkNameOverride>
        {
            ["bitcoin"] = new(Memo: true),
            ["xrp"] = new(Memo: false),
            ["x-newchain1"] = new(Memo: true),
            ["ton"] = new("The Open Network")
        });
        Assert.True(book.MemoWhenExchangeIsSilent("bitcoin"));
        Assert.False(book.MemoWhenExchangeIsSilent("xrp"));
        Assert.True(book.MemoWhenExchangeIsSilent("x-newchain1"));
        // A name alone leaves the memo to the plugin's list.
        Assert.True(book.MemoWhenExchangeIsSilent("ton"));
        Assert.True(book.MemoWhenExchangeIsSilent("stellar"));
        Assert.False(book.MemoWhenExchangeIsSilent("tron"));
        Assert.False(book.MemoWhenExchangeIsSilent("x-other"));
        // A name many exchanges use is not an id: nothing is assumed about it.
        Assert.False(book.MemoWhenExchangeIsSilent("RIPPLE"));
    }

    // ---- Block explorer ------------------------------------------------------------------------

    [Fact]
    public void Every_built_in_explorer_address_is_one_the_plugin_would_accept_from_an_owner()
    {
        var withExplorer = NetworkCatalog.All.Where(n => n.TxUrl is not null).ToList();
        Assert.NotEmpty(withExplorer);
        Assert.All(withExplorer, n =>
        {
            Assert.Null(NameBook.TxUrlError(n.TxUrl));
            Assert.Equal(n.TxUrl, NameBook.BuiltInTxUrl(n.Id));
            Assert.Equal(n.TxUrl, NameBook.BuiltIn.TxUrl(n.Id));
        });
        Assert.All(NetworkCatalog.All.Where(n => n.TxUrl is null), n => Assert.Null(NameBook.BuiltIn.TxUrl(n.Id)));
        Assert.Null(NameBook.BuiltInTxUrl("x-newchain1"));
        Assert.Null(NameBook.BuiltInTxUrl("TRC20"));
    }

    [Theory]
    [InlineData("https://example.com/tx/{0}")]
    [InlineData("  https://example.com/tx/{0}  ")]
    [InlineData("HTTPS://Example.com/tx/{0}")]
    [InlineData("https://example.com/#/transaction/{0}")]
    [InlineData("https://example.com/tx/{0}?network=main")]
    [InlineData("https://example.com/search?q={0}")]
    [InlineData("https://explorer.example.com:8443/tx/{0}/details")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void An_explorer_address_that_can_be_used_has_no_error(string? template) =>
        Assert.Null(NameBook.TxUrlError(template));

    [Theory]
    [InlineData("http://example.com/tx/{0}", "must start with https://")]
    [InlineData("example.com/tx/{0}", "must start with https://")]
    [InlineData("javascript:alert({0})", "must start with https://")]
    [InlineData("ftp://example.com/{0}", "must start with https://")]
    [InlineData("https://example.com/tx/", "must hold {0} once")]
    [InlineData("https://example.com/{0}/{0}", "must hold {0} once")]
    [InlineData("https://example.com/tx/{1}", "must hold {0} once")]
    [InlineData("https://example.com/tx /{0}", "can't hold spaces")]
    [InlineData("https://example.com/tx/{0}\"onmouseover=\"x", "can't hold spaces")]
    [InlineData("https://example.com/tx/{0}'", "can't hold spaces")]
    [InlineData("https://example.com/<b>/{0}", "can't hold spaces")]
    [InlineData("https://example.com/{x}/{0}", "can't hold spaces")]
    [InlineData("https://example.com\\tx\\{0}", "can't hold spaces")]
    // The id must never be able to pick the site.
    [InlineData("https://{0}/tx", "after the site's name")]
    [InlineData("https://{0}.example.com/tx", "after the site's name")]
    [InlineData("https://example.com{0}/tx", "after the site's name")]
    [InlineData("https://example.com", "must hold {0} once")]
    [InlineData("https://example.com?tx={0}", "after the site's name")]
    [InlineData("https://user:pass@example.com/tx/{0}", "not an address a browser can open")]
    [InlineData("https:///tx/{0}", "not an address a browser can open")]
    public void An_explorer_address_that_cannot_be_used_says_why(string template, string because)
    {
        var error = NameBook.TxUrlError(template);
        Assert.NotNull(error);
        Assert.Contains(because, error);
        // A sentence for the merchant, never a dump of the input.
        Assert.EndsWith(".", error);
        Assert.DoesNotContain("alert", error);
    }

    [Fact]
    public void An_explorer_address_has_a_longest_length()
    {
        var fits = "https://example.com/" + new string('a', NameBook.MaxTxUrlLength - "https://example.com/".Length - 3) + "{0}";
        Assert.Equal(NameBook.MaxTxUrlLength, fits.Length);
        Assert.Null(NameBook.TxUrlError(fits));
        Assert.Contains($"at most {NameBook.MaxTxUrlLength} characters", NameBook.TxUrlError("https://example.com/a" + fits["https://example.com/".Length..]));
    }

    [Theory]
    [InlineData("ae9374de34e558562fe18cbb1bf9ab4d9eb8aa7669d65541c9fa2a532c1474a0", true)]
    [InlineData("0xae9374de34e558562fe18cbb1bf9ab4d9eb8aa7669d65541c9fa2a532c1474a0", true)]
    [InlineData("  ae9374de34e558562fe18cbb1bf9ab4d9eb8aa7669d65541c9fa2a532c1474a0  ", true)]
    [InlineData("5VERv8NMvzbJMEkV8xnrLkEaWRtSz9CosKDYjCJjBRnbJLgp8uirBgmQpjKhoR4tjF3ZpRzrFmBV6UjKdiSZkQUW", true)]
    [InlineData("AB12CD34EF56AB12", true)]
    [InlineData("a1b2c3d4-e5f6_a7b8c9", true)]
    // Words of the exchange and ids too short to be a transaction's are no link.
    [InlineData("Internal transfer 123456789012", false)]
    [InlineData("Off-chain transfer 9876543210", false)]
    [InlineData("AB12", false)]
    [InlineData("abcdef012345678", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("ae9374de34e558562fe18cbb1bf9ab4d/../../admin", false)]
    [InlineData("ae9374de34e558562fe18cbb1bf9ab4d?x=1", false)]
    [InlineData("ae9374de34e558562fe18cbb1bf9ab4d#frag", false)]
    [InlineData("ae9374de34e558562fe18cbb1bf9ab4d:0", false)]
    [InlineData("ae9374de34e558562fe18cbb1bf9ab4dé", false)]
    public void Only_text_that_looks_like_a_transaction_id_becomes_a_link(string? txId, bool isId)
    {
        Assert.Equal(isId, NameBook.IsTransactionId(txId));
        var link = NameBook.BuiltIn.TxLink("bitcoin", txId);
        if (isId)
            Assert.Equal("https://mempool.space/tx/" + txId!.Trim(), link);
        else
            Assert.Null(link);
    }

    [Fact]
    public void A_transaction_id_longer_than_any_chain_uses_is_no_link()
    {
        Assert.True(NameBook.IsTransactionId(new string('a', 128)));
        Assert.False(NameBook.IsTransactionId(new string('a', 129)));
        Assert.True(NameBook.IsTransactionId(new string('a', 16)));
        Assert.False(NameBook.IsTransactionId(new string('a', 15)));
    }

    [Fact]
    public void A_transaction_links_to_the_owners_explorer_when_one_is_set_and_to_none_when_none_is_known()
    {
        const string tx = "ae9374de34e558562fe18cbb1bf9ab4d9eb8aa7669d65541c9fa2a532c1474a0";
        var book = Book(networks: new Dictionary<string, NetworkNameOverride>
        {
            ["tron"] = new(TxUrl: "https://example.com/#/tron/{0}?from=shop"),
            ["x-newchain1"] = new(TxUrl: "https://newchain.example/tx/{0}")
        });
        Assert.Equal($"https://example.com/#/tron/{tx}?from=shop", book.TxLink("tron", tx));
        Assert.Equal($"https://newchain.example/tx/{tx}", book.TxLink("x-newchain1", tx));
        Assert.Equal($"https://etherscan.io/tx/{tx}", book.TxLink("ethereum", tx));
        // No explorer is known for these.
        Assert.Null(book.TxLink("lightning", tx));
        Assert.Null(book.TxLink("x-other", tx));
        Assert.Null(book.TxLink(null, tx));
        Assert.Null(book.TxLink("", tx));
        Assert.Null(book.TxLink("tron", null));
    }

    [Fact]
    public void Without_a_stores_book_a_transaction_links_to_the_explorer_that_comes_with_the_plugin()
    {
        const string tx = "ae9374de34e558562fe18cbb1bf9ab4d9eb8aa7669d65541c9fa2a532c1474a0";
        Assert.Equal($"https://tronscan.org/#/transaction/{tx}", NameBook.BuiltInTxLink("tron", tx));
        Assert.Equal($"https://etherscan.io/tx/{tx}", NameBook.BuiltInTxLink("ethereum", tx));
        Assert.Equal(NameBook.BuiltIn.TxLink("bitcoin", tx), NameBook.BuiltInTxLink("bitcoin", tx));
        // No explorer, no network, a network the owner added, and text that is no transaction id.
        Assert.Null(NameBook.BuiltInTxLink("lightning", tx));
        Assert.Null(NameBook.BuiltInTxLink("x-newchain1", tx));
        Assert.Null(NameBook.BuiltInTxLink(null, tx));
        Assert.Null(NameBook.BuiltInTxLink("", tx));
        Assert.Null(NameBook.BuiltInTxLink("tron", null));
        Assert.Null(NameBook.BuiltInTxLink("tron", "Internal transfer 123"));
        Assert.Null(NameBook.BuiltInTxLink("tron", tx + "/../../admin"));
    }

    // ---- Text ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("TetherUS", "TetherUS")]
    [InlineData("  Tether   USD  ", "Tether USD")]
    [InlineData("Tether\r\nUSD\tCoin", "Tether USD Coin")]
    [InlineData("Tether\u0000USD", "Tether USD")]
    [InlineData("BNB Smart Chain (BEP20)", "BNB Smart Chain (BEP20)")]
    [InlineData("Dólar Türkçe Ελληνικά 比特币", "Dólar Türkçe Ελληνικά 比特币")]
    // Invisible and direction-changing characters can make one name read as another.
    [InlineData("Tet\u200Bher\u202EDSU", "TetherDSU")]
    // A line or paragraph separator is a gap between words, like any other white space.
    [InlineData("\uFEFFBitcoin\u2028Cash\u2029", "Bitcoin Cash")]
    [InlineData("Coin \uD83D\uDE80 Rocket", "Coin Rocket")]
    [InlineData("\uE000Private", "Private")]
    [InlineData("<script>alert(1)</script>", "<script>alert(1)</script>")]
    [InlineData("", null)]
    [InlineData("   \t\n ", null)]
    [InlineData("\u200B\u200B", null)]
    [InlineData(null, null)]
    public void A_name_is_kept_as_one_clean_line(string? text, string? expected) =>
        Assert.Equal(expected, NameBook.Clean(text));

    [Fact]
    public void A_name_is_never_longer_than_the_limit_and_never_ends_in_a_space()
    {
        var longName = new string('a', 200);
        Assert.Equal(NameBook.MaxNameLength, NameBook.Clean(longName)!.Length);

        // The cut falls where a space would be the last character: the space is left out.
        var spaced = new string('b', NameBook.MaxNameLength - 1) + " tail";
        var cleaned = NameBook.Clean(spaced)!;
        Assert.Equal(new string('b', NameBook.MaxNameLength - 1), cleaned);

        var words = string.Join(" ", Enumerable.Repeat("word", 40));
        var cut = NameBook.Clean(words)!;
        Assert.InRange(cut.Length, 1, NameBook.MaxNameLength);
        Assert.Equal(cut.Trim(), cut);
        Assert.StartsWith("word word", cut);

        // A name of exactly the limit is kept whole.
        var exact = new string('c', NameBook.MaxNameLength);
        Assert.Equal(exact, NameBook.Clean(exact));
    }

    [Fact]
    public void Names_from_an_exchange_and_from_the_owner_are_cleaned_before_they_are_kept()
    {
        var book = Book(
            [[Entry("ARKM", "x-newchain1", "NEWCHAIN1", "Brand\u200B  New\nChain", "Ark\u202Eham  Token")]],
            networks: new Dictionary<string, NetworkNameOverride> { ["tron"] = new(new string('t', 100)) });
        Assert.Equal("Arkham Token", book.Asset("ARKM"));
        Assert.Equal("Brand New Chain", book.Network("x-newchain1"));
        Assert.Equal(new string('t', NameBook.MaxNameLength), book.Network("tron"));
    }

    [Fact]
    public void The_book_says_which_networks_the_accounts_list_and_what_the_owner_set()
    {
        var book = Book(
            [
                // Named by the exchange with nothing but its own code: listed all the same.
                [Entry("USDT", "tron", "TRX", "TRC20"), Entry("USDT", "x-newchain1", "NEWCHAIN1", "Brand New Chain")],
                [Entry("BTC", "bitcoin", "BTC"), Entry("USDT", "tron", "TRX")]
            ],
            assetNames: new Dictionary<string, string> { ["USDT"] = "Dollar", ["ARKM"] = "  " },
            networks: new Dictionary<string, NetworkNameOverride>
            {
                ["solana"] = new("Sol"),
                ["bitcoin"] = new(Memo: false),
                // Says nothing, so it is nothing the owner set.
                ["ton"] = new()
            });

        Assert.Equal(["bitcoin", "tron", "x-newchain1"], book.ListedNetworkIds.Order(StringComparer.Ordinal));
        Assert.Equal(["bitcoin", "solana"], book.OwnerNetworkIds.Order(StringComparer.Ordinal));
        Assert.Equal(["USDT"], book.OwnerAssetCodes);
        Assert.Empty(NameBook.BuiltIn.ListedNetworkIds);
        Assert.Empty(NameBook.BuiltIn.OwnerNetworkIds);
        Assert.Empty(NameBook.BuiltIn.OwnerAssetCodes);
    }

    [Theory]
    [InlineData("xrp", true)]
    [InlineData("stellar", true)]
    [InlineData("ton", true)]
    [InlineData("bitcoin", false)]
    [InlineData("tron", false)]
    [InlineData("x-newchain1", false)]
    [InlineData("XRP", false)] // An id is one spelling; another spelling is no network of the list.
    public void The_plugin_s_own_word_on_memos_is_there_to_be_shown_beside_the_owner_s(string networkId, bool memo)
    {
        Assert.Equal(memo, NameBook.BuiltInMemo(networkId));
        // The owner's word replaces it where no exchange says.
        var book = Book([], networks: new Dictionary<string, NetworkNameOverride> { [networkId] = new(Memo: !memo) });
        Assert.Equal(!memo, book.MemoWhenExchangeIsSilent(networkId));
        Assert.Equal(memo, NameBook.BuiltIn.MemoWhenExchangeIsSilent(networkId));
    }
}
