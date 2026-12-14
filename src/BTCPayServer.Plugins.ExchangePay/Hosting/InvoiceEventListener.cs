using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Payments;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>What an invoice event means for the invoice's claims.</summary>
internal enum InvoiceEventEffect
{
    None,
    /// <summary>Paid in full: give the claims back after the cooldown.</summary>
    Paid,
    /// <summary>Expired or invalid: give the claims back after the grace time.</summary>
    Ended,
    /// <summary>A payment came in: in exact-amount mode the amount asked for may have to change.</summary>
    PaymentReceived
}

/// <summary>Follows BTCPay Server's invoice events to plan when claims are given back.</summary>
public sealed class InvoiceEventListener(
    EventAggregator eventAggregator,
    ReservationService reservations,
    ExchangePayPromptService prompts,
    ILogger<InvoiceEventListener> logger) : EventHostedServiceBase(eventAggregator, logger)
{
    internal static InvoiceEventEffect EffectOf(string? eventName) => eventName switch
    {
        InvoiceEvent.PaidInFull or InvoiceEvent.PaidAfterExpiration or InvoiceEvent.Confirmed or
            InvoiceEvent.Completed or InvoiceEvent.MarkedCompleted => InvoiceEventEffect.Paid,
        InvoiceEvent.Expired or InvoiceEvent.ExpiredPaidPartial or InvoiceEvent.MarkedInvalid or
            InvoiceEvent.FailedToConfirm => InvoiceEventEffect.Ended,
        InvoiceEvent.ReceivedPayment => InvoiceEventEffect.PaymentReceived,
        _ => InvoiceEventEffect.None
    };

    protected override void SubscribeToEvents()
    {
        Subscribe<InvoiceEvent>();
    }

    protected override async Task ProcessEvent(object evt, CancellationToken cancellationToken)
    {
        if (evt is not InvoiceEvent { Invoice: { } invoice } invoiceEvent)
            return;
        var effect = EffectOf(invoiceEvent.Name);
        // Most invoices of a server have nothing to do with this plugin: no database call for those.
        if (effect == InvoiceEventEffect.None ||
            !invoice.GetPaymentPrompts().Any(p => ExchangePayAssets.IsExchangePay(p.PaymentMethodId)))
            return;
        try
        {
            switch (effect)
            {
                case InvoiceEventEffect.Paid:
                    await reservations.OnInvoicePaidAsync(invoice.Id, cancellationToken);
                    break;
                case InvoiceEventEffect.Ended:
                    await reservations.OnInvoiceEndedAsync(invoice.Id, cancellationToken);
                    break;
                case InvoiceEventEffect.PaymentReceived:
                    await prompts.RenewExactAmountClaimsAsync(invoice.Id, cancellationToken);
                    break;
            }
        }
        // A call that gives up by itself is a failure like any other. Only the server stopping is not.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The planned release time still stands, and the start-up check catches what was missed.
            logger.LogError(ex, "Invoice {InvoiceId}: handling '{Event}' failed", invoice.Id, invoiceEvent.Name);
        }
    }
}

/// <summary>Runs the reconciliation before the server starts taking requests. Never stops the start-up.</summary>
public sealed class ReconcileStartupTask(ReservationReconciler reconciler, ILogger<ReconcileStartupTask> logger) : IStartupTask
{
    public async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var changed = await reconciler.RunAsync(cancellationToken);
            if (changed > 0)
                logger.LogInformation("ExchangePay: {Count} reservation(s) brought in line with their invoices", changed);
        }
        // The exception of a cancellation from a call that gave up by itself must not end the server's
        // start: only a server that is being stopped lets it through.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "ExchangePay: reservations could not be checked against their invoices at start-up");
        }
    }
}
