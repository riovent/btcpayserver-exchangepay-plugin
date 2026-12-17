using System.Text.Json;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges.Binance;
using ExchangePay.Core.Exchanges.Bitget;
using ExchangePay.Core.Exchanges.Bybit;
using ExchangePay.Core.Exchanges.CryptoCom;
using ExchangePay.Core.Exchanges.Gate;
using ExchangePay.Core.Exchanges.Kraken;
using ExchangePay.Core.Exchanges.KuCoin;
using ExchangePay.Core.Exchanges.Okx;
using ExchangePay.Core.Exchanges.WhiteBit;

namespace ExchangePay.Core.Tests;

/// <summary>
/// A withdrawal an exchange lists is held against the request it is said to belong to: what the entry says
/// of its asset, address, memo and client id, and what each exchange's entry says at all.
/// </summary>
public class ListedWithdrawalTests
{
    private const string Tron = "TJRyWwFs9wTFGZg3JbrVriFbNfCug5tDeC";
    private const string OtherTron = "TXLAQ63Xg1NAzckPwKHvzw7CSEmLMEqcdj";
    private const string Hex = "0x0ab891497116f7f5532a4c2f4f7b1784488628e1";
    private const string Ripple = "rEb8TK3gBgk5auZkwc6sHnwrGVJH8DuaLh";

    private static WithdrawalStatus Listed(string? asset = null, string? address = null, string? memo = null, string? clientId = null) => new()
    {
        WithdrawalId = "wd-1", State = WithdrawalState.Completed, Asset = asset, Address = address, Memo = memo, ClientId = clientId
    };

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    // ---- what contradicts a request ----

    [Fact]
    public void An_entry_that_says_nothing_contradicts_nothing()
    {
        Assert.Null(ListedWithdrawal.Contradicts(Listed(), "USDT", Tron, "77", "req-1"));
        Assert.Null(ListedWithdrawal.Contradicts(Listed(asset: " ", address: "", memo: "  ", clientId: ""), "USDT", Tron, null, "req-1"));
    }

    [Fact]
    public void An_entry_that_says_what_the_request_says_contradicts_nothing()
    {
        Assert.Null(ListedWithdrawal.Contradicts(Listed("USDT", Tron, "77", "req-1"), "USDT", Tron, "77", "req-1"));
        Assert.Null(ListedWithdrawal.Contradicts(Listed("USDT", Tron), "USDT", Tron, null, "req-1"));
    }

    [Theory]
    [InlineData("req-2")]
    // An id is compared letter for letter: the exchange gives back what it was sent.
    [InlineData("REQ-1")]
    [InlineData("req-10")]
    public void The_client_id_of_another_request_is_the_first_thing_that_counts(string listedClientId)
    {
        Assert.Equal(WithdrawalMismatch.ClientId, ListedWithdrawal.Contradicts(Listed("USDT", Tron, null, listedClientId), "USDT", Tron, null, "req-1"));
        // Whatever else differs, the id of the request that made it says the most.
        Assert.Equal(WithdrawalMismatch.ClientId, ListedWithdrawal.Contradicts(Listed("BTC", OtherTron, "9", listedClientId), "USDT", Tron, "77", "req-1"));
    }

    [Fact]
    public void Under_the_client_id_of_the_request_the_withdrawal_is_the_request_s_however_the_entry_writes_the_rest()
    {
        // The exchange's own word on which request made it. An exchange that renamed the asset or writes the
        // address in a way of its own must not make a request's own withdrawal look like another.
        Assert.Null(ListedWithdrawal.Contradicts(Listed("USDT0", "tron-" + Tron, "none", " req-1 "), "USDT", Tron, null, "req-1"));
    }

    [Theory]
    [InlineData("usdt", null)]
    [InlineData(" USDT ", null)]
    [InlineData("USDC", WithdrawalMismatch.Asset)]
    [InlineData("USDT0", WithdrawalMismatch.Asset)]
    public void The_asset_is_compared_whatever_its_case(string listedAsset, WithdrawalMismatch? expected)
    {
        Assert.Equal(expected, ListedWithdrawal.Contradicts(Listed(listedAsset, Tron), "USDT", Tron, null, "req-1"));
        // Before the address: another asset is another withdrawal even to the same address.
        Assert.Equal(expected ?? WithdrawalMismatch.Address, ListedWithdrawal.Contradicts(Listed(listedAsset, OtherTron), "USDT", Tron, null, "req-1"));
    }

    [Theory]
    // As written.
    [InlineData(Tron, Tron, true)]
    [InlineData(" " + Tron + " ", Tron, true)]
    // A hex address in another case.
    [InlineData("0x0AB891497116F7F5532A4C2F4F7B1784488628E1", Hex, true)]
    // The name of the chain in front, on either side.
    [InlineData("bitcoincash:qpm2qsznhks23z7629mms6s4cwef74vcwvy22gdx6a", "qpm2qsznhks23z7629mms6s4cwef74vcwvy22gdx6a", true)]
    [InlineData("qpm2qsznhks23z7629mms6s4cwef74vcwvy22gdx6a", "bitcoincash:qpm2qsznhks23z7629mms6s4cwef74vcwvy22gdx6a", true)]
    [InlineData("tron:" + Tron, Tron, true)]
    // The memo behind the address.
    [InlineData(Ripple + ":12345", Ripple, true)]
    [InlineData(Ripple + "?memo=12345", Ripple, true)]
    [InlineData(Ripple + " 12345", Ripple, true)]
    [InlineData(Ripple + "?dt=12345", Ripple, true)]
    // Another address.
    [InlineData(OtherTron, Tron, false)]
    // A longer address that begins the same, and a shorter one the requested one begins with.
    [InlineData(Tron + "ab", Tron, false)]
    [InlineData("TJRyWwFs9wTFGZg3JbrVriFbNfCug5tD", Tron, false)]
    // A number in front is no chain name.
    [InlineData("1:" + Tron, Tron, false)]
    [InlineData("", Tron, false)]
    public void An_address_is_the_same_address_however_an_exchange_writes_it(string listed, string requested, bool same)
    {
        Assert.Equal(same, ListedWithdrawal.SameAddress(listed, requested));
        Assert.Equal(same || listed.Length == 0 ? null : WithdrawalMismatch.Address,
            ListedWithdrawal.Contradicts(Listed("USDT", listed), "USDT", requested, memo: MemoBehind(listed, requested), "req-1"));
    }

    /// <summary>The memo the request must carry for an entry that writes one behind the address to fit it.</summary>
    private static string? MemoBehind(string listed, string requested) =>
        listed.Trim().Length > requested.Length && listed.Contains("12345", StringComparison.Ordinal) ? "12345" : null;

    [Fact]
    public void A_request_without_an_address_is_not_contradicted_by_one()
    {
        // A request that has none is not a withdrawal to an address; there is nothing to compare.
        Assert.Null(ListedWithdrawal.Contradicts(Listed("USDT", Tron), "USDT", null, null, "req-1"));
        Assert.Null(ListedWithdrawal.Contradicts(Listed("USDT", Tron), "USDT", " ", null, "req-1"));
    }

    [Theory]
    [InlineData("77", "77", null)]
    [InlineData(" 77 ", "77", null)]
    [InlineData("78", "77", WithdrawalMismatch.Memo)]
    // A memo is compared letter for letter: on some chains it is text, and case tells recipients apart.
    [InlineData("Shop", "shop", WithdrawalMismatch.Memo)]
    // A memo where the request has none is another recipient of the same address.
    [InlineData("77", null, WithdrawalMismatch.Memo)]
    [InlineData("77", "", WithdrawalMismatch.Memo)]
    // An entry that lists none says nothing of it.
    [InlineData(null, "77", null)]
    [InlineData("", "77", null)]
    public void The_memo_tells_two_recipients_of_one_address_apart(string? listedMemo, string? requestedMemo, WithdrawalMismatch? expected) =>
        Assert.Equal(expected, ListedWithdrawal.Contradicts(Listed("XRP", Ripple, listedMemo), "XRP", Ripple, requestedMemo, "req-1"));

    [Theory]
    [InlineData(Ripple + "?memo=12345", "12345", null)]
    [InlineData(Ripple + ":12345", "12345", null)]
    [InlineData(Ripple + " 12345", "12345", null)]
    [InlineData(Ripple + "?dt=12345&x=1", "12345", null)]
    // Another memo behind the address, and one the requested memo is only a part of.
    [InlineData(Ripple + "?memo=99999", "12345", WithdrawalMismatch.Memo)]
    [InlineData(Ripple + "?memo=123456", "12345", WithdrawalMismatch.Memo)]
    [InlineData(Ripple + ":9123450", "12345", WithdrawalMismatch.Memo)]
    // A memo behind the address where the request has none.
    [InlineData(Ripple + "?memo=12345", null, WithdrawalMismatch.Memo)]
    // Nothing behind the address says nothing of a memo.
    [InlineData(Ripple, "12345", null)]
    [InlineData("ripple:" + Ripple, "12345", null)]
    public void A_memo_written_behind_the_address_counts_as_the_memo_of_the_entry(string listedAddress, string? requestedMemo, WithdrawalMismatch? expected) =>
        Assert.Equal(expected, ListedWithdrawal.Contradicts(Listed("XRP", listedAddress), "XRP", Ripple, requestedMemo, "req-1"));

    [Fact]
    public void The_memo_field_of_an_entry_counts_before_what_stands_behind_its_address()
    {
        Assert.Null(ListedWithdrawal.Contradicts(Listed("XRP", Ripple + "?memo=99999", "12345"), "XRP", Ripple, "12345", "req-1"));
        Assert.Equal(WithdrawalMismatch.Memo, ListedWithdrawal.Contradicts(Listed("XRP", Ripple + "?memo=12345", "99999"), "XRP", Ripple, "12345", "req-1"));
    }

    [Fact]
    public void What_counts_first_is_the_client_id_then_the_asset_then_the_address_then_the_memo()
    {
        Assert.Equal(WithdrawalMismatch.Asset, ListedWithdrawal.Contradicts(Listed("BTC", OtherTron, "9"), "USDT", Tron, "77", "req-1"));
        Assert.Equal(WithdrawalMismatch.Address, ListedWithdrawal.Contradicts(Listed("USDT", OtherTron, "9"), "USDT", Tron, "77", "req-1"));
        Assert.Equal(WithdrawalMismatch.Memo, ListedWithdrawal.Contradicts(Listed("USDT", Tron, "9"), "USDT", Tron, "77", "req-1"));
    }

    // ---- what each exchange's entry says ----

    [Fact]
    public void Okx_lists_the_currency_the_address_the_tag_and_the_client_id()
    {
        var plain = OkxClient.ParseWithdrawal(Json($$"""{"wdId":"67485","ccy":"usdt","chain":"USDT-TRC20","amt":"25","fee":"1","state":"2","txId":"abc","to":"{{Tron}}","tag":"","pmtId":"","memo":"","clientId":"req-1"}"""));
        Assert.Equal(("USDT", Tron, null, "req-1"), (plain.Asset, plain.Address, plain.Memo, plain.ClientId));

        // One of three fields carries what the plugin calls a memo, by the currency.
        Assert.Equal("77", OkxClient.ParseWithdrawal(Json($$"""{"wdId":"1","ccy":"XRP","state":"2","to":"{{Ripple}}","tag":"77"}""")).Memo);
        Assert.Equal("78", OkxClient.ParseWithdrawal(Json($$"""{"wdId":"1","ccy":"XMR","state":"2","to":"4A","pmtId":"78"}""")).Memo);
        Assert.Equal("79", OkxClient.ParseWithdrawal(Json($$"""{"wdId":"1","ccy":"EOS","state":"2","to":"shop","memo":"79"}""")).Memo);

        // A withdrawal made by hand has no client id, and an entry may leave out the rest.
        var bare = OkxClient.ParseWithdrawal(Json("""{"wdId":"2","state":"2","clientId":""}"""));
        Assert.Equal((null, null, null, null), ((string?)bare.Asset, bare.Address, bare.Memo, bare.ClientId));
    }

    [Fact]
    public void WhiteBit_lists_the_ticker_the_address_the_memo_and_the_unique_id()
    {
        var own = WhiteBitClient.ParseWithdrawal(Json($$"""{"address":"{{Ripple}}","uniqueId":null,"unique_id":"req-1","ticker":"xrp","memo":"77","amount":"25","fee":"1","status":3,"transactionHash":"abc"}"""), "req-1");
        Assert.Equal(("XRP", Ripple, "77", "req-1"), (own.Asset, own.Address, own.Memo, own.ClientId));

        // A withdrawal made on WhiteBIT's own pages carries no unique id.
        var byHand = WhiteBitClient.ParseWithdrawal(Json($$"""{"address":"{{Tron}}","unique_id":null,"ticker":"USDT","status":3}"""), "asked");
        Assert.Equal(("USDT", Tron, null, null), (byHand.Asset, byHand.Address, byHand.Memo, byHand.ClientId));
    }

    [Fact]
    public void Binance_lists_the_coin_the_address_the_tag_and_the_order_id_of_the_request()
    {
        var own = BinanceClient.ParseWithdrawal(Json($$"""{"id":"b6ae22b3aa844210a7041aee7589627c","amount":"25","transactionFee":"1","coin":"xrp","status":6,"address":"{{Ripple}}","addressTag":"77","txId":"abc","withdrawOrderId":"req-1","network":"XRP"}"""));
        Assert.Equal(("XRP", Ripple, "77", "req-1"), (own.Asset, own.Address, own.Memo, own.ClientId));

        var byHand = BinanceClient.ParseWithdrawal(Json($$"""{"id":"1","coin":"USDT","status":6,"address":"{{Tron}}","addressTag":""}"""));
        Assert.Equal(("USDT", Tron, null, null), (byHand.Asset, byHand.Address, byHand.Memo, byHand.ClientId));
    }

    [Fact]
    public void Bitget_lists_the_coin_the_address_the_tag_and_the_client_order_id()
    {
        var own = BitgetClient.ParseWithdrawal(Json($$"""{"orderId":"1","tradeId":"abc","coin":"xrp","clientOid":"req-1","dest":"on_chain","toAddress":"{{Ripple}}","tag":"77","chain":"XRP","size":"25","fee":"-1","status":"success"}"""));
        Assert.Equal(("XRP", Ripple, "77", "req-1"), (own.Asset, own.Address, own.Memo, own.ClientId));

        var bare = BitgetClient.ParseWithdrawal(Json("""{"orderId":"2","status":"success","clientOid":"","tag":""}"""));
        Assert.Equal((null, null, null, null), ((string?)bare.Asset, bare.Address, bare.Memo, bare.ClientId));
    }

    [Fact]
    public void Bybit_lists_the_coin_the_address_and_the_tag_and_no_id_of_the_request()
    {
        var listed = BybitClient.ParseWithdrawal(Json($$"""{"coin":"xrp","chain":"XRP","amount":"25","txID":"abc","status":"success","toAddress":"{{Ripple}}","tag":"77","withdrawFee":"1","withdrawId":"77","withdrawType":0}"""));
        Assert.Equal(("XRP", Ripple, "77", null), (listed.Asset, listed.Address, listed.Memo, listed.ClientId));
    }

    [Fact]
    public void Crypto_com_lists_the_currency_the_address_with_its_memo_behind_it_and_the_client_id()
    {
        var own = CryptoComClient.ParseWithdrawal(Json($$"""{"id":"2220","currency":"xrp","client_wid":"req-1","fee":"1","amount":"25","address":"{{Ripple}}?memo=77","status":"5","txid":"abc"}"""));
        Assert.Equal(("XRP", Ripple + "?memo=77", null, "req-1"), (own.Asset, own.Address, own.Memo, own.ClientId));
        // Which the comparison reads as the address and its memo.
        Assert.Null(ListedWithdrawal.Contradicts(own with { ClientId = null }, "XRP", Ripple, "77", "req-1"));
        Assert.Equal(WithdrawalMismatch.Memo, ListedWithdrawal.Contradicts(own with { ClientId = null }, "XRP", Ripple, "78", "req-1"));
    }

    [Fact]
    public void Gate_lists_the_currency_the_address_the_memo_and_the_order_id_of_the_request()
    {
        var own = GateClient.ParseWithdrawal(Json($$"""{"id":"w64413318","currency":"xrp","amount":"25","address":"{{Ripple}}","memo":"77","status":"DONE","chain":"xrp","withdraw_order_id":"req-1"}"""));
        Assert.Equal(("XRP", Ripple, "77", "req-1"), (own.Asset, own.Address, own.Memo, own.ClientId));

        var byHand = GateClient.ParseWithdrawal(Json($$"""{"id":"w1","currency":"usdt","address":"{{Hex}}","memo":null,"status":"DONE","withdraw_order_id":""}"""));
        Assert.Equal(("USDT", Hex, null, null), (byHand.Asset, byHand.Address, byHand.Memo, byHand.ClientId));
    }

    [Fact]
    public void Kraken_lists_its_own_asset_code_in_the_plugin_s_naming_and_the_address_and_no_id_of_the_request()
    {
        var listed = KrakenClient.ParseWithdrawal(Json($$"""{"method":"Bitcoin","aclass":"currency","asset":"XXBT","refid":"R1","txid":"abc","info":"bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq","amount":"0.5","fee":"0.0001","status":"Success","key":"cold wallet"}"""), "R1");
        Assert.Equal(("BTC", "bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq", null, null), (listed.Asset, listed.Address, listed.Memo, listed.ClientId));

        var bare = KrakenClient.ParseWithdrawal(Json("""{"refid":"R2","status":"Success"}"""), "R2");
        Assert.Equal((null, null), ((string?)bare.Asset, bare.Address));
    }

    [Fact]
    public void KuCoin_lists_the_currency_the_address_and_the_memo_and_no_id_of_the_request()
    {
        var listed = KuCoinClient.ParseWithdrawal(Json($$"""{"id":"63564dbbd17bef00019371fb","currency":"xrp","chain":"xrp","status":"SUCCESS","address":"{{Ripple}}","memo":"77","amount":"25","fee":"1","walletTxId":"abc"}"""));
        Assert.Equal(("XRP", Ripple, "77", null), (listed.Asset, listed.Address, listed.Memo, listed.ClientId));
    }

    // ---- what is shown of what an exchange sent ----

    [Theory]
    [InlineData("TJRy", 10, "TJRy")]
    [InlineData("  TJ Ry\t", 10, "TJRy")]
    [InlineData("TJRy\u0000\u200B\u202E", 10, "TJRy")]
    [InlineData("TJRyWwFs9w", 4, "TJRy")]
    [InlineData("", 10, null)]
    [InlineData(" \t\u200B", 10, null)]
    [InlineData(null, 10, null)]
    public void What_an_exchange_sent_is_shown_without_spaces_and_invisible_characters_and_cut(string? sent, int max, string? shown) =>
        Assert.Equal(shown, NameBook.Printable(sent, max));
}
