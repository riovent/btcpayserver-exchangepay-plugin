using BTCPayServer.Client.Models;
using MarkPayoutRequest = BTCPayServer.HostedServices.MarkPayoutRequest;
using BTCPayServer.Data;
using BTCPayServer.HostedServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Payouts;

/// <summary>A BTCPay payout as the plugin reads it.</summary>
public sealed record PayoutView
{
    public required string Id { get; init; }
    public required string StoreId { get; init; }
    public required string PayoutMethodId { get; init; }
    public required PayoutState State { get; init; }
    /// <summary>In the payout's asset; null until BTCPay has priced it (at approval).</summary>
    public decimal? Amount { get; init; }
    /// <summary>The destination as the claim wrote it.</summary>
    public string? Destination { get; init; }
    public JObject? Proof { get; init; }
    public string? PullPaymentId { get; init; }
}

public enum PayoutMarkResult
{
    Ok,
    NotFound,
    InvalidState
}

/// <summary>
/// The plugin's one way to BTCPay's payouts: read a payout by id and store,
/// and mark it. Faked in tests, so that a payout can change behind the plugin's back.
/// </summary>
public interface IPayoutGateway
{
    /// <summary>The payout of this store with this id, or null.</summary>
    Task<PayoutView?> GetAsync(string storeId, string payoutId, CancellationToken cancellationToken = default);

    /// <summary>The payouts with these ids, of any store; the caller decides which it may use.</summary>
    Task<IReadOnlyList<PayoutView>> GetManyAsync(IReadOnlyCollection<string> payoutIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the payout's state and proof through BTCPay. BTCPay accepts <see cref="PayoutState.InProgress"/>
    /// and <see cref="PayoutState.Completed"/> only from awaiting payment or in progress, and
    /// <see cref="PayoutState.AwaitingPayment"/> only from in progress, which removes the proof.
    /// </summary>
    Task<PayoutMarkResult> MarkAsync(string payoutId, PayoutState state, JObject? proof, CancellationToken cancellationToken = default);
}

/// <summary>Reads payouts from BTCPay's database and marks them through <see cref="PullPaymentHostedService"/>.</summary>
public sealed class BTCPayPayoutGateway(ApplicationDbContextFactory dbFactory, IServiceProvider services) : IPayoutGateway
{
    // Resolved when first needed: BTCPay's service depends on every payout handler, and the plugin's handlers
    // depend (through the Send page) on this class.
    private PullPaymentHostedService PullPayments => services.GetRequiredService<PullPaymentHostedService>();

    public async Task<PayoutView?> GetAsync(string storeId, string payoutId, CancellationToken cancellationToken = default)
    {
        await using var ctx = dbFactory.CreateContext();
        var payout = await ctx.Payouts.AsNoTracking()
            .Where(p => p.Id == payoutId && p.StoreDataId == storeId)
            .FirstOrDefaultAsync(cancellationToken);
        return payout is null ? null : ToView(payout);
    }

    public async Task<IReadOnlyList<PayoutView>> GetManyAsync(IReadOnlyCollection<string> payoutIds, CancellationToken cancellationToken = default)
    {
        if (payoutIds.Count == 0)
            return [];
        var ids = payoutIds.ToArray();
        await using var ctx = dbFactory.CreateContext();
        var payouts = await ctx.Payouts.AsNoTracking().Where(p => ids.Contains(p.Id)).ToListAsync(cancellationToken);
        return payouts.Select(ToView).ToList();
    }

    public async Task<PayoutMarkResult> MarkAsync(string payoutId, PayoutState state, JObject? proof, CancellationToken cancellationToken = default)
    {
        var result = await PullPayments.MarkPaid(new MarkPayoutRequest { PayoutId = payoutId, State = state, Proof = proof })
            .WaitAsync(cancellationToken);
        return result switch
        {
            MarkPayoutRequest.PayoutPaidResult.Ok => PayoutMarkResult.Ok,
            MarkPayoutRequest.PayoutPaidResult.NotFound => PayoutMarkResult.NotFound,
            _ => PayoutMarkResult.InvalidState
        };
    }

    private static PayoutView ToView(BTCPayServer.Data.PayoutData payout) => new()
    {
        Id = payout.Id,
        StoreId = payout.StoreDataId,
        PayoutMethodId = payout.PayoutMethodId,
        State = payout.State,
        Amount = payout.Amount,
        Destination = DestinationOf(payout.Blob),
        Proof = payout.Proof is { Length: > 0 } proof ? ParseObject(proof) : null,
        PullPaymentId = payout.PullPaymentDataId
    };

    /// <summary>The destination from the payout's blob; it is plain text, so no network's serializer is needed.</summary>
    internal static string? DestinationOf(string? blob)
    {
        if (string.IsNullOrEmpty(blob))
            return null;
        try
        {
            return JObject.Parse(blob).GetValue("Destination", StringComparison.OrdinalIgnoreCase) is JValue { Type: JTokenType.String } value
                ? (string?)value
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JObject? ParseObject(string json)
    {
        try
        {
            return JObject.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
