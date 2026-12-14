using System.Reflection;
using System.Runtime.CompilerServices;
using ExchangePay.Core.Catalog;
using NBXplorer;

namespace BTCPayServer.Plugins.ExchangePay.Payouts;

/// <summary>
/// The network object BTCPay needs from a payout handler: approving and pricing a
/// payout read <c>NBXplorerNetwork.CryptoCode</c> and <c>Divisibility</c>. The object is private to the
/// handler and never added to BTCPay's network provider, so nothing else treats the asset as a coin with a
/// wallet. <c>NBXplorerNetwork</c> has no public constructor: it is created without running one and its
/// <c>CryptoCode</c> is set through the setter that is not public. This is the one place where the plugin
/// reaches into something that is not public, so it is checked once, when the plugin loads.
/// </summary>
public static class PayoutNetworks
{
    /// <summary>A payout method id may have 20 characters, and "-EXCHANGEPAY" takes 12.</summary>
    public const int MaxAssetLength = 8;

    public const string Suffix = "EXCHANGEPAY";

    public static string PayoutMethodIdOf(string asset) => $"{asset.ToUpperInvariant()}-{Suffix}";

    /// <summary>The asset of one of the plugin's payout method ids, or null when the id is not one of them.</summary>
    public static string? AssetOf(string? payoutMethodId) =>
        payoutMethodId is not null && payoutMethodId.EndsWith("-" + Suffix, StringComparison.Ordinal) && payoutMethodId.Length > Suffix.Length + 1
            ? payoutMethodId[..^(Suffix.Length + 1)]
            : null;

    /// <summary>True when the asset's code is short enough for a payout method id.</summary>
    public static bool Fits(AssetDefinition asset) => asset.Code.Length <= MaxAssetLength;

    /// <summary>The network for an asset. Throws when BTCPay's types do not let it be built.</summary>
    public static BTCPayNetwork Create(AssetDefinition asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var explorer = (NBXplorerNetwork)RuntimeHelpers.GetUninitializedObject(typeof(NBXplorerNetwork));
        var property = typeof(NBXplorerNetwork).GetProperty(nameof(NBXplorerNetwork.CryptoCode),
                           BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                       ?? throw new MissingMemberException(nameof(NBXplorerNetwork), nameof(NBXplorerNetwork.CryptoCode));
        var setter = property.GetSetMethod(nonPublic: true)
                     ?? throw new MissingMethodException(nameof(NBXplorerNetwork), "set_" + nameof(NBXplorerNetwork.CryptoCode));
        setter.Invoke(explorer, [asset.Code]);
        return new BTCPayNetwork
        {
            CryptoCode = asset.Code,
            DisplayName = asset.Code,
            Divisibility = asset.Decimals,
            NBXplorerNetwork = explorer
        };
    }

    /// <summary>
    /// Builds the network for one asset and reads its code back. Null when that works; otherwise the reason,
    /// and no payout handler is registered.
    /// </summary>
    public static string? Check()
    {
        try
        {
            var probe = new AssetDefinition("USDT", "Tether", 6, 6, UsdPegged: true);
            var network = Create(probe);
            return network.NBXplorerNetwork.CryptoCode == probe.Code && network.Divisibility == probe.Decimals
                ? null
                : "the network object read back another asset code";
        }
        catch (Exception ex)
        {
            return ex.GetBaseException().Message;
        }
    }
}

/// <summary>Whether the payout handlers were registered; <see cref="Failure"/> says why not.</summary>
public sealed record PayoutSupport(string? Failure)
{
    public bool Available => Failure is null;
}
