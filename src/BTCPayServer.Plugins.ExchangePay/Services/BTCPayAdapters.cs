using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using PaymentStatus = BTCPayServer.Data.PaymentStatus;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>Writes deposits into BTCPay Server's own payments and raises the events BTCPay expects.</summary>
public sealed class BTCPayPaymentRecorder(
    InvoiceRepository invoices,
    EventAggregator events,
    IServiceProvider services,
    ILogger<BTCPayPaymentRecorder> logger) : IPaymentRecorder
{
    // Resolved when first needed: both depend on every payment method handler, and the handlers of this
    // plugin depend (through reserving and reading) on this class.
    private PaymentService Payments => services.GetRequiredService<PaymentService>();
    private PaymentMethodHandlerDictionary Handlers => services.GetRequiredService<PaymentMethodHandlerDictionary>();

    public async Task<PaymentRecordOutcome> AddAsync(DepositPayment payment, CancellationToken cancellationToken = default)
    {
        var paymentMethodId = new PaymentMethodId(payment.PaymentMethodId);
        var invoice = await invoices.GetInvoice(payment.InvoiceId);
        if (invoice?.GetPaymentPrompt(paymentMethodId) is not { } prompt || !Handlers.TryGetValue(paymentMethodId, out var handler))
            return PaymentRecordOutcome.InvoiceUnavailable;
        if (Find(invoice, paymentMethodId, payment.PaymentId) is not null)
            return Found(payment);

        var blob = new PaymentBlob
        {
            // The address this payer was shown, which is not always the one the prompt shows now. A gift
            // card's money was redeemed into the account and went to no address, so its payment names none,
            // whatever address the prompt of its asset shows at that moment.
            Destination = payment.Destination ??
                (payment.Details.DepositId is { } depositId && DepositService.GiftCardEntryId(depositId) is not null ? null : prompt.Destination),
            PaymentMethodFee = payment.AmountOffset,
            Divisibility = prompt.Divisibility
        }.SetDetails(handler, payment.Details);
        var data = new PaymentData
        {
            Id = payment.PaymentId,
            Created = payment.ReceivedAt.ToUniversalTime(),
            Status = ToBTCPay(payment.Status),
            Amount = payment.Amount,
            Currency = payment.Asset,
            InvoiceDataId = invoice.Id
        }.SetBlob(paymentMethodId, blob);

        var searchTerms = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(payment.Details.DepositId))
            searchTerms.Add(payment.Details.DepositId);
        if (!string.IsNullOrEmpty(payment.Details.TxId))
            searchTerms.Add(payment.Details.TxId);

        var entity = await Payments.AddPayment(data, searchTerms);
        var current = await invoices.GetInvoice(payment.InvoiceId);
        if (entity is null)
        {
            // BTCPay Server did not store the payment and does not say why: the invoice is gone, the
            // payment's id is taken (it is unique for the payment method), or its database failed.
            if (current is null)
                return PaymentRecordOutcome.InvoiceUnavailable;
            if (Find(current, paymentMethodId, payment.PaymentId) is not null)
                return Found(payment);
            if (await ExistsElsewhereAsync(payment, paymentMethodId, cancellationToken))
                return PaymentRecordOutcome.Conflict;
            // On no invoice at all: a fault of the write. Said as one, so that the next try writes the
            // payment and nobody is told of a payment on another invoice that does not exist.
            throw new InvalidOperationException("BTCPay Server could not store the payment, and no invoice has it.");
        }
        logger.LogInformation("Invoice {InvoiceId}: payment {PaymentId} of {Amount} {Asset} recorded ({Status})",
            payment.InvoiceId, payment.PaymentId, payment.Amount, payment.Asset, payment.Status);
        if (current is not null)
            events.Publish(new InvoiceEvent(current, InvoiceEvent.ReceivedPayment) { Payment = entity });
        return PaymentRecordOutcome.Added;
    }

    /// <summary>True when a payment with this id and payment method is stored for another invoice.</summary>
    private async Task<bool> ExistsElsewhereAsync(DepositPayment payment, PaymentMethodId paymentMethodId, CancellationToken cancellationToken)
    {
        // As BTCPay Server stores it.
        var method = paymentMethodId.ToString();
        await using var context = invoices.DbContextFactory.CreateContext();
        return await context.Payments.AsNoTracking().AnyAsync(p =>
            p.Id == payment.PaymentId && p.PaymentMethodId == method && p.InvoiceDataId != payment.InvoiceId, cancellationToken);
    }

    /// <summary>
    /// The invoice has the payment already. Whoever wrote it may have stopped before BTCPay Server looked
    /// at the invoice, and BTCPay Server decides an invoice's state only when it is told to look or when
    /// the invoice runs out: without a word here a paid invoice would stay open until then and count as
    /// expired and paid late. One look more than needed changes nothing.
    /// </summary>
    private PaymentRecordOutcome Found(DepositPayment payment)
    {
        events.Publish(new InvoiceNeedUpdateEvent(payment.InvoiceId));
        return PaymentRecordOutcome.AlreadyRecorded;
    }

    public async Task<PaymentRecordOutcome> UpdateAsync(DepositPayment payment, CancellationToken cancellationToken = default)
    {
        var paymentMethodId = new PaymentMethodId(payment.PaymentMethodId);
        var invoice = await invoices.GetInvoice(payment.InvoiceId);
        if (invoice is null || !Handlers.TryGetValue(paymentMethodId, out var handler))
            return PaymentRecordOutcome.InvoiceUnavailable;
        if (Find(invoice, paymentMethodId, payment.PaymentId) is not { } entity)
            return PaymentRecordOutcome.InvoiceUnavailable;

        var status = ToBTCPay(payment.Status);
        // A payment BTCPay already treats as final does not go back to waiting because an exchange repeats
        // an older status. It does stop counting when the exchange says the deposit failed.
        if (entity.Status == PaymentStatus.Settled && status == PaymentStatus.Processing)
            status = PaymentStatus.Settled;
        var details = JToken.FromObject(payment.Details, handler.Serializer);
        if (entity.Status == status && entity.Value == payment.Amount && JToken.DeepEquals(entity.Details, details))
        {
            // Nothing is left to write. Whoever wrote it may have stopped before BTCPay Server looked at
            // the invoice, so the invoice is looked at once more, as for a payment that is found.
            events.Publish(new InvoiceNeedUpdateEvent(payment.InvoiceId));
            return PaymentRecordOutcome.Updated;
        }

        entity.Status = status;
        entity.Value = payment.Amount;
        entity.Details = details;
        await Payments.UpdatePayments([entity]);
        // The invoice's own state depends on its payments: have BTCPay look at it again.
        events.Publish(new InvoiceNeedUpdateEvent(payment.InvoiceId));
        return PaymentRecordOutcome.Updated;
    }

    public async Task<RecordedPaymentStatus?> FindAsync(DepositPayment payment, CancellationToken cancellationToken = default)
    {
        var invoice = await invoices.GetInvoice(payment.InvoiceId);
        if (invoice is null || Find(invoice, new PaymentMethodId(payment.PaymentMethodId), payment.PaymentId) is not { } entity)
            return null;
        return entity.Status switch
        {
            PaymentStatus.Settled => RecordedPaymentStatus.Settled,
            PaymentStatus.Unaccounted => RecordedPaymentStatus.Unaccounted,
            _ => RecordedPaymentStatus.Processing
        };
    }

    public async Task WriteInvoiceLogAsync(string invoiceId, string message, bool warning, CancellationToken cancellationToken = default)
    {
        var logs = new InvoiceLogs();
        logs.Write($"{ExchangePayConstants.DisplayName}: {message}",
            warning ? InvoiceEventData.EventSeverity.Warning : InvoiceEventData.EventSeverity.Info);
        await invoices.AddInvoiceLogs(invoiceId, logs);
    }

    private static PaymentEntity? Find(InvoiceEntity invoice, PaymentMethodId paymentMethodId, string paymentId) =>
        invoice.GetPayments(false).FirstOrDefault(p => p.Id == paymentId && p.PaymentMethodId == paymentMethodId);

    internal static PaymentStatus ToBTCPay(RecordedPaymentStatus status) => status switch
    {
        RecordedPaymentStatus.Settled => PaymentStatus.Settled,
        RecordedPaymentStatus.Unaccounted => PaymentStatus.Unaccounted,
        _ => PaymentStatus.Processing
    };
}

/// <summary>Reads invoices from BTCPay Server's repository.</summary>
public sealed class BTCPayInvoiceLookup(InvoiceRepository invoices) : IInvoiceLookup
{
    public async Task<InvoiceSnapshot?> GetAsync(string invoiceId, CancellationToken cancellationToken = default)
    {
        var invoice = await invoices.GetInvoice(invoiceId);
        return invoice is null ? null : ToSnapshot(invoice);
    }

    public async Task<IReadOnlyDictionary<string, InvoiceSnapshot>> GetManyAsync(IReadOnlyCollection<string> invoiceIds, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, InvoiceSnapshot>(StringComparer.Ordinal);
        foreach (var chunk in invoiceIds.Distinct(StringComparer.Ordinal).Chunk(200))
        {
            var found = await invoices.GetInvoices(new InvoiceQuery
            {
                InvoiceId = chunk,
                IncludeArchived = true,
                Take = chunk.Length
            }, cancellationToken);
            foreach (var invoice in found)
                result[invoice.Id] = ToSnapshot(invoice);
        }
        return result;
    }

    internal static InvoiceSnapshot ToSnapshot(InvoiceEntity invoice) => new()
    {
        Id = invoice.Id,
        StoreId = invoice.StoreId,
        Stage = ToStage(invoice.Status),
        ExpiresAt = invoice.ExpirationTime,
        MonitoringUntil = invoice.MonitoringExpiration,
        PaymentMethodIds = invoice.GetPaymentPrompts().Select(p => p.PaymentMethodId.ToString()).ToArray(),
        // A top-up invoice has no price until it is paid.
        Price = invoice.IsUnsetTopUp() ? null : invoice.Price,
        Currency = invoice.Currency,
        CreatedAt = invoice.InvoiceTime,
        Archived = invoice.Archived
    };

    internal static InvoiceStage ToStage(InvoiceStatus status) => status switch
    {
        InvoiceStatus.New => InvoiceStage.Open,
        InvoiceStatus.Processing => InvoiceStage.Paid,
        InvoiceStatus.Settled => InvoiceStage.Settled,
        InvoiceStatus.Expired => InvoiceStage.Expired,
        _ => InvoiceStage.Invalid
    };
}
