using System.Collections.Concurrent;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// BTCPay's payouts without a running BTCPay: a test puts payouts in, the plugin reads and marks them by
/// the rules of <c>PullPaymentHostedService.HandleMarkPaid</c>, and a test can change one behind the
/// plugin's back.
/// </summary>
public sealed class FakePayoutGateway : IPayoutGateway
{
    private readonly ConcurrentDictionary<string, PayoutView> _payouts = new(StringComparer.Ordinal);

    public List<(string PayoutId, PayoutState State, JObject? Proof)> Marks { get; } = [];

    public PayoutView Put(string storeId, string id, string asset, decimal? amount, string destination,
        PayoutState state = PayoutState.AwaitingPayment, JObject? proof = null)
    {
        var payout = new PayoutView
        {
            Id = id, StoreId = storeId, PayoutMethodId = PayoutNetworks.PayoutMethodIdOf(asset), State = state,
            Amount = amount, Destination = destination, Proof = proof
        };
        _payouts[id] = payout;
        return payout;
    }

    /// <summary>A change made elsewhere: BTCPay's page or its API.</summary>
    public void Change(string id, Func<PayoutView, PayoutView> change) => _payouts[id] = change(_payouts[id]);

    public PayoutView this[string id] => _payouts[id];

    public Task<PayoutView?> GetAsync(string storeId, string payoutId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_payouts.TryGetValue(payoutId, out var p) && p.StoreId == storeId ? p : null);

    public Task<IReadOnlyList<PayoutView>> GetManyAsync(IReadOnlyCollection<string> payoutIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<PayoutView>>(payoutIds.Where(_payouts.ContainsKey).Select(id => _payouts[id]).ToList());

    public Task<PayoutMarkResult> MarkAsync(string payoutId, PayoutState state, JObject? proof, CancellationToken cancellationToken = default)
    {
        lock (Marks)
        {
            Marks.Add((payoutId, state, proof));
            if (!_payouts.TryGetValue(payoutId, out var payout))
                return Task.FromResult(PayoutMarkResult.NotFound);
            if (payout.State is PayoutState.Completed or PayoutState.Cancelled)
                return Task.FromResult(PayoutMarkResult.InvalidState);
            var refused = state switch
            {
                PayoutState.Completed or PayoutState.InProgress => payout.State is not (PayoutState.AwaitingPayment or PayoutState.InProgress),
                PayoutState.AwaitingPayment => payout.State is not PayoutState.InProgress,
                _ => false
            };
            if (refused)
                return Task.FromResult(PayoutMarkResult.InvalidState);
            _payouts[payoutId] = payout with
            {
                State = state,
                Proof = state is PayoutState.InProgress or PayoutState.Completed ? proof : null
            };
            return Task.FromResult(PayoutMarkResult.Ok);
        }
    }
}
