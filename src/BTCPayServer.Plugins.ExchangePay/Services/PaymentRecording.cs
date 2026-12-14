using BTCPayServer.Plugins.ExchangePay.Payments;
using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>The status a BTCPay payment gets for a deposit.</summary>
public enum RecordedPaymentStatus
{
    /// <summary>Seen, not final: counts towards the invoice, the invoice does not settle on it yet.</summary>
    Processing,
    /// <summary>Final.</summary>
    Settled,
    /// <summary>Does not count: the exchange rejected or returned the deposit.</summary>
    Unaccounted
}

/// <summary>A deposit as a payment of an invoice.</summary>
public sealed record DepositPayment
{
    public required string InvoiceId { get; init; }
    public required string PaymentMethodId { get; init; }
    /// <summary>Stable id built from the account and the exchange's deposit id, so recording twice is harmless.</summary>
    public required string PaymentId { get; init; }
    public required string Asset { get; init; }
    public required decimal Amount { get; init; }
    public required RecordedPaymentStatus Status { get; init; }
    public required DateTimeOffset ReceivedAt { get; init; }
    /// <summary>The address the payer was shown.</summary>
    public string? Destination { get; init; }
    /// <summary>
    /// The part of the amount that is not payment for the invoice: in exact-amount mode the extra units that
    /// told this invoice's payment apart. Zero otherwise.
    /// </summary>
    public decimal AmountOffset { get; init; }
    public required ExchangePayPaymentDetails Details { get; init; }
}

public enum PaymentRecordOutcome
{
    /// <summary>A new payment was written.</summary>
    Added,
    /// <summary>The invoice already has this payment.</summary>
    AlreadyRecorded,
    /// <summary>An existing payment was changed.</summary>
    Updated,
    /// <summary>The invoice or its payment method is gone; nothing was written.</summary>
    InvoiceUnavailable,
    /// <summary>A payment with this id exists on another invoice; nothing was written.</summary>
    Conflict
}

/// <summary>
/// The only way deposits reach BTCPay Server's payments. Behind an interface so the deposit logic can be
/// tested without a BTCPay database.
/// </summary>
public interface IPaymentRecorder
{
    /// <summary>Writes the payment unless the invoice already has it.</summary>
    Task<PaymentRecordOutcome> AddAsync(DepositPayment payment, CancellationToken cancellationToken = default);

    /// <summary>Brings an existing payment in line with the deposit: status, amount and details.</summary>
    Task<PaymentRecordOutcome> UpdateAsync(DepositPayment payment, CancellationToken cancellationToken = default);

    /// <summary>
    /// The status the payment of this deposit has on its invoice right now, which is not always the one
    /// that was asked for last. Null when the invoice has no such payment, or is gone.
    /// </summary>
    Task<RecordedPaymentStatus?> FindAsync(DepositPayment payment, CancellationToken cancellationToken = default);

    /// <summary>Adds a line to the invoice's log, where the merchant looks when something is odd.</summary>
    Task WriteInvoiceLogAsync(string invoiceId, string message, bool warning, CancellationToken cancellationToken = default);
}

public static class DepositPaymentMapping
{
    /// <summary>
    /// A deposit only settles a payment once the exchange calls it final, and a deposit the exchange
    /// rejected never counts.
    /// </summary>
    public static RecordedPaymentStatus ToPaymentStatus(DepositState state) => state switch
    {
        DepositState.Settled => RecordedPaymentStatus.Settled,
        DepositState.Failed => RecordedPaymentStatus.Unaccounted,
        _ => RecordedPaymentStatus.Processing
    };

    /// <summary>The stable payment id of a deposit: exchange id, account part and the exchange's deposit id.</summary>
    public static string PaymentId(string accountKey, string depositId) => $"{accountKey}:{depositId}";
}
