using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using PayoutData = BTCPayServer.Data.PayoutData;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The payout handler: the destinations, the proof, the list behind <c>IsSupported</c>
/// and the handler's answers, none of which calls an exchange.
/// </summary>
public sealed class PayoutHandlerTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-payouts";
    private const string S = ExchangePayConstants.DatabaseSchema;
    private const string TronAddress = "TJRyWwFs9wTFGZg3JbrVriFbNfCug5tDeC";
    private const string EvmAddress = "0x52908400098527886E0F7030069857D2E4169EE7";

    // ---- Destinations --------------------------------------------------------------------------

    [Theory]
    [InlineData("tron:" + TronAddress, "tron", TronAddress, null)]
    [InlineData(" TRC20:" + TronAddress + " ", "tron", TronAddress, null)]
    [InlineData("ERC20:" + EvmAddress, "ethereum", EvmAddress, null)]
    [InlineData("bsc:" + EvmAddress, "bsc", EvmAddress, null)]
    [InlineData("ton:UQBvW8Z5huBkMJYdnfAEM5JqTNkuWX3diqYENkWsIL0XggGG?memo=12345", "ton", "UQBvW8Z5huBkMJYdnfAEM5JqTNkuWX3diqYENkWsIL0XggGG", "12345")]
    [InlineData("xrp:rEb8TK3gBgk5auZkwc6sHnwrGVJH8DuaLh?memo=", "xrp", "rEb8TK3gBgk5auZkwc6sHnwrGVJH8DuaLh", null)]
    [InlineData("bitcoin-cash:bitcoincash:qpm2qsznhks23z7629mms6s4cwef74vcwvy22gdx6a", "bitcoin-cash", "bitcoincash:qpm2qsznhks23z7629mms6s4cwef74vcwvy22gdx6a", null)]
    public void A_destination_is_read_into_its_canonical_form(string text, string network, string address, string? memo)
    {
        Assert.True(PayoutDestination.TryParse(text, out var destination, out var error), error);
        Assert.Equal(new PayoutDestination(network, address, memo), destination);

        // What the handler prints reads back as the same destination.
        Assert.True(PayoutDestination.TryParse(destination.ToString(), out var again, out _));
        Assert.Equal(destination, again);
        Assert.Null(((IClaimDestination)destination).Id);
        Assert.Null(destination.Amount);
    }

    [Theory]
    [InlineData("", PayoutDestination.NoNetworkText)]
    [InlineData(TronAddress, PayoutDestination.NoNetworkText)]
    [InlineData(":" + TronAddress, PayoutDestination.NoNetworkText)]
    [InlineData("tron:", PayoutDestination.NoAddressText)]
    [InlineData("tron:T JRyWwFs9wTFGZg3JbrVriFbNfCug5tDe", PayoutDestination.AddressCharactersText)]
    [InlineData("solana:abc\u0001def", PayoutDestination.AddressCharactersText)]
    [InlineData("solana:abc?amount=5", PayoutDestination.OnlyMemoText)]
    [InlineData("ton:EQabc?memo=a\u0007b", PayoutDestination.MemoCharactersText)]
    public void A_destination_that_cannot_be_read_says_why(string text, string expected)
    {
        Assert.False(PayoutDestination.TryParse(text, out var destination, out var error));
        Assert.Null(destination);
        Assert.Equal(expected, error);
    }

    [Fact]
    public void Lengths_networks_and_unmistakable_shapes_are_checked()
    {
        Assert.False(PayoutDestination.TryParse("dogechain:abc", out _, out var unknown));
        Assert.Equal(string.Format(PayoutDestination.UnknownNetworkText, "dogechain"), unknown);

        Assert.False(PayoutDestination.TryParse("solana:" + new string('a', 201), out _, out var longAddress));
        Assert.Equal(PayoutDestination.AddressTooLongText, longAddress);
        Assert.True(PayoutDestination.TryParse("solana:" + new string('a', 200), out _, out _));

        Assert.False(PayoutDestination.TryParse("ton:EQabc?memo=" + new string('1', 121), out _, out var longMemo));
        Assert.Equal(PayoutDestination.MemoTooLongText, longMemo);

        var notTron = string.Format(PayoutDestination.NotOfNetworkText, NetworkCatalog.Find("tron")!.DisplayName);
        Assert.False(PayoutDestination.TryParse("tron:" + EvmAddress, out _, out var wrongTron));
        Assert.Equal(notTron, wrongTron);
        Assert.False(PayoutDestination.TryParse("tron:T0RyWwFs9wTFGZg3JbrVriFbNfCug5tDeC", out _, out _)); // 0 is not base58
        Assert.False(PayoutDestination.TryParse("ethereum:" + TronAddress, out _, out _));
        Assert.False(PayoutDestination.TryParse("arbitrum:0x5290840009852788", out _, out _));
        Assert.False(PayoutDestination.TryParse("base:0x52908400098527886E0F7030069857D2E4169EZZ", out _, out _));
        // Elsewhere the exchange checks the address.
        Assert.True(PayoutDestination.TryParse("solana:" + EvmAddress, out _, out _));
    }

    // ---- The proof -----------------------------------------------------------------------------

    [Fact]
    public void The_proof_names_the_row_and_later_the_transaction()
    {
        var json = PayoutProof.ToJson("row-1", null);
        Assert.Equal("""{"proofType":"ExchangePayWithdrawal","id":"row-1"}""", json.ToString(Newtonsoft.Json.Formatting.None));
        var proof = PayoutProof.Read(json, id => "/link/" + id)!;
        Assert.Equal(("row-1", null, "/link/row-1"), (proof.RowId, proof.TxId, proof.Link));
        Assert.Equal("row-1", ((IPayoutProof)proof).Id);

        var sent = PayoutProof.Read(PayoutProof.ToJson("row-1", "0xabc"), id => "/link/" + id)!;
        Assert.Equal("0xabc", ((IPayoutProof)sent).Id);
        Assert.Equal(PayoutProof.Type, sent.ProofType);

        Assert.Null(PayoutProof.RowIdOf(null));
        Assert.Null(PayoutProof.RowIdOf(JObject.Parse("""{"proofType":"PayoutTransactionOnChainBlob","id":"x"}""")));
        Assert.Null(PayoutProof.RowIdOf(JObject.Parse("""{"proofType":"ExchangePayWithdrawal"}""")));
    }

    [Fact]
    public void The_destination_is_read_from_a_payout_blob_whatever_its_spelling()
    {
        Assert.Equal("tron:T1", BTCPayPayoutGateway.DestinationOf("""{"Destination":"tron:T1","Revision":0}"""));
        Assert.Equal("tron:T1", BTCPayPayoutGateway.DestinationOf("""{"destination":"tron:T1"}"""));
        Assert.Null(BTCPayPayoutGateway.DestinationOf("""{"Revision":0}"""));
        Assert.Null(BTCPayPayoutGateway.DestinationOf("not json"));
        Assert.Null(BTCPayPayoutGateway.DestinationOf(null));
    }

    // ---- The list behind IsSupported --------------------------------------------------------------

    private static void Pays(FakeExchange fake)
    {
        fake.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2);
        fake.Offer("USDT", "ethereum", "ETH", withdrawFee: 3m, withdrawMin: 10m, withdrawPrecision: 2);
        fake.SupportsWithdrawal = true;
        fake.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = true, IpRestricted = true };
    }

    private async Task MayPayAsync(TestAccount account, bool pay = true, bool withdraw = true) =>
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"PayPayouts\" = {pay}, \"MayWithdraw\" = {withdraw} WHERE \"Id\" = '{account.Id}'");

    private static PayoutOffers Offers(TestHost host) => host.Get<PayoutOffers>();

    [Fact]
    public async Task Nothing_is_offered_until_an_account_may_pay_payouts()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: Pays);

        await Offers(host).RefreshAsync();
        Assert.False(Offers(host).IsOffered(Store, "USDT"));
        Assert.NotNull(Offers(host).BuiltAt);

        await MayPayAsync(account, withdraw: false);
        await Offers(host).RefreshAsync();
        Assert.False(Offers(host).IsOffered(Store, "USDT"));

        await MayPayAsync(account);
        await Offers(host).RefreshAsync();
        Assert.True(Offers(host).IsOffered(Store, "USDT"));
        Assert.False(Offers(host).IsOffered(Store, "USDC"));
        Assert.False(Offers(host).IsOffered("another-store", "USDT"));
        Assert.Equal(5m, Offers(host).MinimumFor("USDT", "tron"));
        Assert.Equal(10m, Offers(host).MinimumFor("USDT", "ethereum"));
        Assert.Equal(0m, Offers(host).MinimumFor("USDT", "solana"));
    }

    [Fact]
    public async Task An_account_that_could_not_pay_offers_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        // Binance's fee mode is not known: the recipient would get the amount wrong by the fee.
        var unknownFee = await host.AddAccountAsync(Store, "binance", configure: Pays);
        var keyMayNot = await host.AddAccountAsync(Store, "okx", configure: f =>
        {
            Pays(f);
            f.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = false, IpRestricted = true };
        });
        var noApi = await host.AddAccountAsync(Store, "okx", configure: f =>
        {
            Pays(f);
            f.SupportsWithdrawal = false;
        });
        var off = await host.AddAccountAsync(Store, "okx", configure: Pays);
        foreach (var account in new[] { unknownFee, keyMayNot, noApi, off })
            await MayPayAsync(account);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"Enabled\" = false WHERE \"Id\" = '{off.Id}'");

        await Offers(host).RefreshAsync();
        Assert.False(Offers(host).IsOffered(Store, "USDT"));
        Assert.Equal(0m, Offers(host).MinimumFor("USDT", "tron"));

        // A network whose withdrawals are off offers nothing either.
        var paused = await host.AddAccountAsync(Store, "okx", configure: f =>
        {
            Pays(f);
            f.ClearNetworks();
            f.Offer("USDC", "tron", "TRX", withdrawFee: 1m, withdrawMin: 2m, withdrawEnabled: false);
        });
        await MayPayAsync(paused);
        await Offers(host).RefreshAsync();
        Assert.False(Offers(host).IsOffered(Store, "USDC"));
    }

    [Fact]
    public async Task The_minimum_is_the_smallest_any_paying_account_can_send()
    {
        await using var host = await TestHost.CreateAsync(database);
        var okx = await host.AddAccountAsync(Store, "okx", configure: Pays);
        var whitebit = await host.AddAccountAsync("store-other", "whitebit", configure: f =>
        {
            Pays(f);
            f.ClearNetworks();
            f.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 3m, withdrawPrecision: 2);
        });
        await MayPayAsync(okx);
        await MayPayAsync(whitebit);

        await Offers(host).RefreshAsync();
        Assert.Equal(3m, Offers(host).MinimumFor("USDT", "tron"));
        Assert.True(Offers(host).IsOffered("store-other", "USDT"));

        // An exchange that names no minimum: nobody knows what this account can send, so no claim is
        // cancelled for being too small. The network the account does not send on keeps its answer.
        var unnamed = await host.AddAccountAsync("store-third", "okx", configure: f =>
        {
            Pays(f);
            f.ClearNetworks();
            f.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawPrecision: 2);
        });
        await MayPayAsync(unnamed);
        await Offers(host).RefreshAsync();
        Assert.Equal(0m, Offers(host).MinimumFor("USDT", "tron"));
        Assert.Equal(10m, Offers(host).MinimumFor("USDT", "ethereum"));
    }

    [Fact]
    public async Task A_save_through_the_account_service_builds_the_list_again_at_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var offers = Offers(host);
        var paying = await host.AddAccountAsync(Store, "okx", configure: Pays);
        var other = await host.AddAccountAsync(Store, "okx", configure: Pays);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await offers.StartAsync(stop.Token);
        try
        {
            await WaitAsync(() => offers.BuiltAt is not null, stop.Token);
            Assert.False(offers.IsOffered(Store, "USDT"));

            // A change made by SQL is seen at the next build; a delete through the service asks for one now,
            // long before the 30 seconds are up.
            await MayPayAsync(paying);
            Assert.True((await host.Accounts.DeleteAsync(Store, other.Id)).Ok);
            await WaitAsync(() => offers.IsOffered(Store, "USDT"), stop.Token);

            // Raised twice in a row, it builds and does not throw.
            await MayPayAsync(paying, pay: false);
            offers.Raise();
            offers.Raise();
            await WaitAsync(() => !offers.IsOffered(Store, "USDT"), stop.Token);
        }
        finally
        {
            await offers.StopAsync(CancellationToken.None);
        }
    }

    private static async Task WaitAsync(Func<bool> done, CancellationToken cancellationToken)
    {
        while (!done())
            await Task.Delay(20, cancellationToken);
    }

    // ---- The handler -----------------------------------------------------------------------------

    private static (ExchangePayPayoutHandler Handler, FakePayoutGateway Payouts) Handler(TestHost host)
    {
        var usdt = host.Assets.All.Single(a => a.Code == "USDT");
        var payouts = new FakePayoutGateway();
        return (new ExchangePayPayoutHandler(usdt, PayoutNetworks.Create(usdt), host.Get<PayoutOffers>(), payouts), payouts);
    }

    [Fact]
    public async Task The_handler_answers_from_memory_and_never_from_an_exchange()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store, "okx", configure: Pays);
        var (handler, _) = Handler(host);
        var calls = account.Exchange.AccountCalls + account.Exchange.NetworkCalls;

        Assert.Equal("USDT", handler.Currency);
        Assert.Equal("USDT-EXCHANGEPAY", handler.PayoutMethodId.ToString());
        Assert.Equal("USDT", handler.Network.NBXplorerNetwork.CryptoCode);
        Assert.Equal(6, handler.Network.Divisibility);
        Assert.False(handler.IsSupported(new StoreData { Id = Store }));

        await MayPayAsync(account);
        await Offers(host).RefreshAsync();
        Assert.True(handler.IsSupported(new StoreData { Id = Store }));

        var (destination, error) = await handler.ParseClaimDestination("TRC20:" + TronAddress, CancellationToken.None);
        Assert.Null(error);
        Assert.Equal("tron:" + TronAddress, destination.ToString());
        Assert.Equal((true, (string?)null), handler.ValidateClaimDestination(destination, null));
        Assert.Equal(5m, await handler.GetMinimumPayoutAmount(destination));

        var (none, refused) = await handler.ParseClaimDestination(TronAddress, CancellationToken.None);
        Assert.Null(none);
        Assert.Equal(PayoutDestination.NoNetworkText, refused);

        Assert.Empty(handler.GetPayoutSpecificActions());
        // BTCPay asks this before each of its own commands and shows what comes back.
        foreach (var command in new[] { "approve", "approve-pay", "pay", "mark-paid", "cancel", "x" })
            Assert.Null(await handler.DoSpecificAction(command, ["p"], Store));
        await handler.TrackClaim(null!, null!);
        await handler.BackgroundCheck(new object());
        Assert.Equal(calls, account.Exchange.AccountCalls + account.Exchange.NetworkCalls);
    }

    [Fact]
    public async Task The_handler_reads_its_own_proof_and_leads_send_to_the_plugins_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        var (handler, payouts) = Handler(host);

        var withProof = new PayoutData { Id = "p1", StoreDataId = Store, Proof = PayoutProof.ToJson("row-9", "0xfeed").ToString() };
        var proof = Assert.IsType<PayoutProof>(handler.ParseProof(withProof));
        Assert.Equal("row-9", proof.RowId);
        Assert.Equal("0xfeed", ((IPayoutProof)proof).Id);
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/withdrawals/row-9", proof.Link);
        Assert.Null(handler.ParseProof(new PayoutData { Id = "p2", StoreDataId = Store }));
        Assert.Null(handler.ParseProof(new PayoutData { Id = "p3", StoreDataId = Store, Proof = "{not json" }));

        payouts.Put(Store, "p1", "USDT", 10m, "tron:" + TronAddress);
        payouts.Put(Store, "p 2", "USDT", 11m, "tron:" + TronAddress);
        var result = Assert.IsType<RedirectResult>(await handler.InitiatePayment(["p1", "p 2", "p1", ""]));
        Assert.Equal($"/plugins/{Store}/exchangepay/payouts/send?payoutIds=p1&payoutIds=p%202", result.Url);
        Assert.IsType<NotFoundResult>(await handler.InitiatePayment(["missing"]));
    }

    [Fact]
    public async Task Below_a_root_path_send_and_the_proofs_link_lead_below_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var usdt = host.Assets.All.Single(a => a.Code == "USDT");
        var payouts = new FakePayoutGateway();
        payouts.Put(Store, "p1", "USDT", 10m, "tron:" + TronAddress);
        var withProof = new PayoutData { Id = "p1", StoreDataId = Store, Proof = PayoutProof.ToJson("row-9", null).ToString() };

        foreach (var (rootPath, start) in new[] { ("/btcpay", "/btcpay"), ("btcpay/", "/btcpay"), ("/a/b/", "/a/b"), ("/", ""), ("", "") })
        {
            var handler = new ExchangePayPayoutHandler(usdt, PayoutNetworks.Create(usdt), host.Get<PayoutOffers>(), payouts, rootPath);

            var result = Assert.IsType<RedirectResult>(await handler.InitiatePayment(["p1"]));
            Assert.Equal($"{start}/plugins/{Store}/exchangepay/payouts/send?payoutIds=p1", result.Url);
            Assert.Equal($"{start}/plugins/{Store}/exchangepay/payouts/withdrawals/row-9", handler.ParseProof(withProof).Link);
        }
    }

    [Fact]
    public void The_network_object_bTCPay_reads_can_be_built_on_this_version()
    {
        Assert.Null(PayoutNetworks.Check());
        Assert.Equal("ABCDEFGH-EXCHANGEPAY".Length, PayoutNetworks.PayoutMethodIdOf("abcdefgh").Length);
        Assert.True(PayoutNetworks.Fits(new AssetDefinition("ABCDEFGH", "x", 2, 2)));
        Assert.False(PayoutNetworks.Fits(new AssetDefinition("ABCDEFGHI", "x", 2, 2)));
    }

    [Fact]
    public async Task The_fake_gateway_marks_as_BTCPay_does()
    {
        var payouts = new FakePayoutGateway();
        payouts.Put(Store, "p1", "USDT", 10m, "tron:" + TronAddress);
        var proof = PayoutProof.ToJson("row-1", null);

        Assert.Equal(PayoutMarkResult.InvalidState, await payouts.MarkAsync("p1", PayoutState.AwaitingPayment, null));
        Assert.Equal(PayoutMarkResult.Ok, await payouts.MarkAsync("p1", PayoutState.InProgress, proof));
        Assert.Equal(proof, payouts["p1"].Proof);
        Assert.Equal(PayoutMarkResult.Ok, await payouts.MarkAsync("p1", PayoutState.AwaitingPayment, null));
        Assert.Null(payouts["p1"].Proof);
        Assert.Equal(PayoutMarkResult.Ok, await payouts.MarkAsync("p1", PayoutState.Completed, proof));
        Assert.Equal(PayoutMarkResult.InvalidState, await payouts.MarkAsync("p1", PayoutState.InProgress, proof));
        Assert.Equal(PayoutMarkResult.NotFound, await payouts.MarkAsync("nope", PayoutState.InProgress, proof));
        Assert.Null(await payouts.GetAsync("another-store", "p1"));
    }
}
