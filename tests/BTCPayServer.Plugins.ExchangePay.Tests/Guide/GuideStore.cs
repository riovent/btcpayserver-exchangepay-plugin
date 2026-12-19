using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Guide;

/// <summary>
/// The example store of the user guide: the same five exchange accounts on every picture, so that a
/// reader meets one store from the first page to the last. A scene starts from it and adds what its own
/// picture needs (invoices, deposits, settings).
/// </summary>
internal sealed class GuideStore : IAsyncDisposable
{
    public const string StoreId = "example-store";

    private GuideStore(TestHost host) => Host = host;

    public TestHost Host { get; }

    /// <summary>Binance, receives payments: USDT on Tron, Ethereum and BNB Smart Chain, USDC on Solana, BTC.</summary>
    public TestAccount ShopTill { get; private set; } = null!;

    /// <summary>OKX, receives payments: USDT on Tron and Ethereum, USDC on Solana (deposits closed), BTC.</summary>
    public TestAccount OnlineShop { get; private set; } = null!;

    /// <summary>Bybit, receives payments: USDT on Tron and Ethereum.</summary>
    public TestAccount SecondTill { get; private set; } = null!;

    /// <summary>KuCoin, receives payments, switched off by the merchant: USDT on Tron.</summary>
    public TestAccount Reserve { get; private set; } = null!;

    /// <summary>Kraken, the main account that settlement sends to: USDT on Tron and Ethereum, BTC.</summary>
    public TestAccount MainAccount { get; private set; } = null!;

    public IReadOnlyList<TestAccount> Accounts => [ShopTill, OnlineShop, SecondTill, Reserve, MainAccount];

    public static async Task<GuideStore> CreateAsync(TestDatabase database, Action<IServiceCollection>? configure = null)
    {
        var store = new GuideStore(await TestHost.CreateAsync(database, configure: configure));
        var host = store.Host;
        store.ShopTill = await AddAsync(host, "binance", "Shop till", "vT8kQ2mZp4LxW9aR7cJd3nHsB6yEf1Gu", exchange => exchange
            .Offer("USDT", "tron", "TRX", minDeposit: 1m, withdrawFee: 1m, chainName: "Tron (TRC20)", assetName: "TetherUS", confirmations: 1, contractAddress: "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t")
            .Offer("USDT", "ethereum", "ETH", minDeposit: 5m, withdrawFee: 4m, chainName: "Ethereum (ERC20)", assetName: "TetherUS", confirmations: 6, contractAddress: "0xdac17f958d2ee523a2206206994597c13d831ec7")
            .Offer("USDT", "bsc", "BSC", minDeposit: 0.01m, withdrawFee: 0.3m, chainName: "BNB Smart Chain (BEP20)", assetName: "TetherUS", confirmations: 15, contractAddress: "0x55d398326f99059ff775485246999027b3197955")
            .Offer("USDC", "solana", "SOL", minDeposit: 1m, withdrawFee: 1m, chainName: "Solana", assetName: "USDC", confirmations: 1, contractAddress: "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v")
            .Offer("BTC", "bitcoin", "BTC", minDeposit: 0.0001m, withdrawFee: 0.0002m, chainName: "Bitcoin", assetName: "Bitcoin", confirmations: 1));
        store.OnlineShop = await AddAsync(host, "okx", "Online shop", "5c1e9b7a-3f2d-4e8a-9c6b-0d4f7a2e1b3c", exchange => exchange
            .Offer("USDT", "tron", "USDT-TRC20", minDeposit: 1m, withdrawFee: 1.5m, chainName: "USDT-TRC20", assetName: "Tether", confirmations: 1, contractAddress: "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t")
            .Offer("USDT", "ethereum", "USDT-ERC20", minDeposit: 5m, withdrawFee: 3m, chainName: "USDT-ERC20", assetName: "Tether", confirmations: 64, contractAddress: "0xdac17f958d2ee523a2206206994597c13d831ec7")
            .Offer("USDC", "solana", "USDC-Solana", minDeposit: 1m, depositEnabled: false, withdrawFee: 1m, chainName: "USDC-Solana", assetName: "USD Coin", confirmations: 1, contractAddress: "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v")
            .Offer("BTC", "bitcoin", "BTC-Bitcoin", minDeposit: 0.0001m, withdrawFee: 0.0001m, chainName: "BTC-Bitcoin", assetName: "Bitcoin", confirmations: 1));
        store.SecondTill = await AddAsync(host, "bybit", "Second till", "Kq3ZxP8mW2nLr7Yt", exchange => exchange
            .Offer("USDT", "tron", "TRX", minDeposit: 1m, withdrawFee: 1m, chainName: "TRC20", assetName: "Tether USDT", confirmations: 1)
            .Offer("USDT", "ethereum", "ETH", minDeposit: 5m, withdrawFee: 5m, chainName: "ERC20", assetName: "Tether USDT", confirmations: 6));
        store.Reserve = await AddAsync(host, "kucoin", "Reserve", "66a1f0c2e4b8d93a7f5c2e10", enabled: false, offer: exchange => exchange
            .Offer("USDT", "tron", "TRC20", minDeposit: 1m, withdrawFee: 1m, chainName: "TRC20", assetName: "Tether", confirmations: 1));
        store.MainAccount = await AddAsync(host, "kraken", "Main account", "Hn4RwT9yUe2Ks7Vb1Mz6Qp3Xc8Lj5Fd0Ga+Zi/No", role: AccountRole.Main, offer: exchange => exchange
            .Offer("USDT", "tron", "Tether USD (TRC20)", minDeposit: 2m, withdrawFee: 4m, chainName: "Tron (TRC20)", assetName: "Tether USD", confirmations: 20)
            .Offer("USDT", "ethereum", "Tether USD (ERC20)", minDeposit: 5m, withdrawFee: 5m, chainName: "Ethereum (ERC20)", assetName: "Tether USD", confirmations: 70)
            .Offer("BTC", "bitcoin", "Bitcoin", minDeposit: 0.0001m, withdrawFee: 0.00015m, chainName: "Bitcoin", assetName: "Bitcoin", confirmations: 3));
        return store;
    }

    /// <summary>
    /// Connects an account the way <see cref="TestHost.AddAccountAsync"/> does, with a key that looks like
    /// one of the exchange's, because the pages show a key's first four characters.
    /// </summary>
    private static async Task<TestAccount> AddAsync(TestHost host, string exchange, string label, string apiKey, Action<FakeExchange> offer,
        AccountRole role = AccountRole.Receive, bool enabled = true)
    {
        var fake = new FakeExchange { Uid = "uid" + Guid.NewGuid().ToString("N")[..10] };
        offer(fake);
        host.Exchanges.Register(apiKey, fake);
        var result = await host.Accounts.AddAsync(StoreId, new AccountInput
        {
            Exchange = exchange,
            Label = label,
            Role = role,
            Enabled = enabled,
            ApiKey = apiKey,
            ApiSecret = "secret-" + Guid.NewGuid().ToString("N"),
            Passphrase = "passphrase-" + Guid.NewGuid().ToString("N")
        });
        Assert.True(result.Ok, string.Join(" ", result.Errors));
        return new TestAccount(result.Account!, fake, apiKey);
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}
