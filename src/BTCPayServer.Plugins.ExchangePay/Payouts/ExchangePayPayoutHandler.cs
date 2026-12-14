using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.HostedServices;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Payouts;
using ExchangePay.Core.Catalog;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using PayoutData = BTCPayServer.Data.PayoutData;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.ExchangePay.Payouts;

/// <summary>
/// The payout method <c>{ASSET}-EXCHANGEPAY</c>: pays a BTCPay payout by a withdrawal
/// from the store's exchange account. Nothing here calls an exchange: BTCPay asks these members while it
/// renders pages and handles claims. There is no payout processor; a person sends every payout.
/// </summary>
public sealed class ExchangePayPayoutHandler : IPayoutHandler, IHasNetwork
{
    private readonly AssetDefinition _asset;
    private readonly PayoutOffers _offers;
    private readonly IPayoutGateway _payouts;
    private readonly string _root;

    /// <param name="rootPath">What BTCPay Server is served below ("/" unless the operator set a root path).</param>
    public ExchangePayPayoutHandler(AssetDefinition asset, BTCPayNetwork network, PayoutOffers offers, IPayoutGateway payouts,
        string? rootPath = null)
    {
        _asset = asset;
        Network = network;
        _offers = offers;
        _payouts = payouts;
        _root = RootOf(rootPath);
        PayoutMethodId = PayoutMethodId.Parse(PayoutNetworks.PayoutMethodIdOf(asset.Code));
    }

    public BTCPayNetwork Network { get; }

    public string Currency => _asset.Code;

    public PayoutMethodId PayoutMethodId { get; }

    public bool IsSupported(StoreData storeData) => storeData?.Id is { } id && _offers.IsOffered(id, _asset.Code);

    public Task TrackClaim(ClaimRequest claimRequest, PayoutData payoutData) => Task.CompletedTask;

    public Task<(IClaimDestination destination, string error)> ParseClaimDestination(string destination, CancellationToken cancellationToken) =>
        Task.FromResult(PayoutDestination.TryParse(destination, out var parsed, out var error)
            ? ((IClaimDestination)parsed, (string)null!)
            : ((IClaimDestination)null!, error));

    /// <summary>The amount limits of the pull payment are BTCPay's own.</summary>
    public (bool valid, string? error) ValidateClaimDestination(IClaimDestination claimDestination, PullPaymentBlob? pullPaymentBlob) => (true, null);

    public IPayoutProof ParseProof(PayoutData payout)
    {
        ArgumentNullException.ThrowIfNull(payout);
        var proof = payout.Proof is { Length: > 0 } json ? TryParse(json) : null;
        var storeId = payout.StoreDataId;
        return PayoutProof.Read(proof, rowId => _root + WithdrawalPath(storeId, rowId))!;
    }

    public void StartBackgroundCheck(Action<Type[]> subscribe)
    {
        // The plugin's own worker tracks its withdrawals.
    }

    public Task BackgroundCheck(object o) => Task.CompletedTask;

    public Task<decimal> GetMinimumPayoutAmount(IClaimDestination claimDestination) =>
        Task.FromResult(claimDestination is PayoutDestination destination ? _offers.MinimumFor(_asset.Code, destination.NetworkId) : 0m);

    public Dictionary<PayoutState, List<(string Action, string Text)>> GetPayoutSpecificActions() => new();

    /// <summary>
    /// No message. BTCPay calls this for every command of its payouts page, its own "approve", "pay",
    /// "mark-paid" and "cancel" included, before it handles the command itself, and shows whatever
    /// comes back: an answer here would stand on the page that "Send" leads to, as an error.
    /// </summary>
    public Task<StatusMessageModel> DoSpecificAction(string action, string[] payoutIds, string storeId) =>
        Task.FromResult<StatusMessageModel>(null!);

    /// <summary>
    /// BTCPay's "Send" for approved payouts leads to the plugin's page "Send from an exchange account",
    /// which loads the payouts again and never trusts the ids it is given.
    /// </summary>
    public async Task<IActionResult> InitiatePayment(string[] payoutIds)
    {
        var ids = (payoutIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        var payouts = await _payouts.GetManyAsync(ids);
        var storeId = payouts.FirstOrDefault(p => p.PayoutMethodId == PayoutMethodId.ToString())?.StoreId;
        if (storeId is null)
            return new NotFoundResult();
        var query = string.Join('&', ids.Select(id => "payoutIds=" + Uri.EscapeDataString(id)));
        return new RedirectResult($"{_root}{SendPath(storeId)}?{query}");
    }

    /// <summary>
    /// What the server is served below, as the start of an address: empty at the root, "/btcpay" below
    /// "/btcpay". The address of the redirect and the link of a proof go to the browser as they are
    /// written here, so they carry it; BTCPay puts the proof's link into its page unchanged.
    /// </summary>
    public static string RootOf(string? rootPath) =>
        string.Concat((rootPath ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries).Select(part => "/" + part));

    /// <summary>The page "Send from an exchange account" of a store, from the server's root path on.</summary>
    public static string SendPath(string storeId) => $"/plugins/{Uri.EscapeDataString(storeId)}/exchangepay/payouts/send";

    /// <summary>The plugin's page of one payout withdrawal, from the server's root path on.</summary>
    public static string WithdrawalPath(string storeId, string rowId) =>
        $"/plugins/{Uri.EscapeDataString(storeId)}/exchangepay/payouts/withdrawals/{Uri.EscapeDataString(rowId)}";

    private static JObject? TryParse(string json)
    {
        try
        {
            return JObject.Parse(json);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }
}
