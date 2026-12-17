namespace ExchangePay.Core.Tests;

/// <summary>
/// What the library is allowed to know. It holds the exchanges, the matching of deposits and the rules of
/// transfers, and it is used from a server it has never heard of.
/// </summary>
public sealed class ArchitectureTests
{
    [Fact]
    public void The_library_refers_to_nothing_but_the_runtime()
    {
        // No BTCPay Server, no web framework, no database and no package: every assembly the library
        // refers to is one of .NET's own.
        var references = typeof(ExchangeKind).Assembly.GetReferencedAssemblies().Select(reference => reference.Name!).Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(references);
        Assert.All(references, name => Assert.StartsWith("System.", name));
    }

    [Fact]
    public void Every_type_of_the_library_is_in_the_library_s_own_namespace()
    {
        // A type that the compiler made has no namespace and is not one of the library's own.
        var elsewhere = typeof(ExchangeKind).Assembly.GetTypes()
            .Where(type => type.Namespace is { } name && name != "ExchangePay.Core" && !name.StartsWith("ExchangePay.Core.", StringComparison.Ordinal))
            .Where(type => !type.Namespace!.StartsWith("System.", StringComparison.Ordinal) && !type.Namespace.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal))
            .Select(type => type.FullName);
        Assert.Empty(elsewhere);
    }

    [Fact]
    public void The_client_of_an_exchange_is_the_account_and_one_interface_for_each_kind_of_use()
    {
        // Whoever only reads deposits, or only withdraws, asks for that kind and is shown nothing else.
        // A new member goes into the kind it belongs to, which this list makes somebody decide.
        var kinds = new Dictionary<Type, string[]>
        {
            [typeof(ExchangePay.Core.Exchanges.IExchangeClient)] = ["get_Exchange", "GetAccountAsync", "GetAssetNetworksAsync", "GetDepositAddressAsync"],
            [typeof(ExchangePay.Core.Exchanges.IDepositSource)] = ["GetDepositsAsync"],
            [typeof(ExchangePay.Core.Exchanges.IWithdrawals)] = ["get_SupportsWithdrawal", "GetBalancesAsync", "WithdrawAsync", "GetWithdrawalAsync"],
            [typeof(ExchangePay.Core.Exchanges.ISpotTrading)] =
                ["get_SupportsTrading", "get_HasSeparateTradingWallet", "GetSpotMarketAsync", "GetTradingBalancesAsync", "SellMarketAsync", "GetOrderAsync"],
            [typeof(ExchangePay.Core.Exchanges.IWalletTransfers)] = ["TransferAsync", "GetTransferAsync"],
            [typeof(ExchangePay.Core.Exchanges.IGiftCards)] = ["CheckGiftCardAsync", "RedeemGiftCardAsync", "GetGiftCardRedemptionAsync", "ReadGiftCardRefusal"],
        };
        foreach (var (kind, members) in kinds)
            Assert.Equal(members.Order(StringComparer.Ordinal), kind.GetMethods().Select(method => method.Name).Order(StringComparer.Ordinal));

        var client = typeof(ExchangePay.Core.Exchanges.IExchangeClient);
        var uses = kinds.Keys.Where(kind => kind != client).ToList();
        Assert.Equal(uses.OrderBy(kind => kind.Name, StringComparer.Ordinal), client.GetInterfaces().OrderBy(kind => kind.Name, StringComparer.Ordinal));
        // No kind of use builds on another: each can be asked for alone.
        Assert.All(uses, kind => Assert.Empty(kind.GetInterfaces()));
    }
}
