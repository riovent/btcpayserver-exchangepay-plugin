namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>Where an invoice stands, in the few terms reservations care about.</summary>
public enum InvoiceStage
{
    /// <summary>Waiting for payment.</summary>
    Open,
    /// <summary>Paid in full, not final yet.</summary>
    Paid,
    Settled,
    Expired,
    Invalid
}

public sealed record InvoiceSnapshot
{
    public required string Id { get; init; }
    public required string StoreId { get; init; }
    public required InvoiceStage Stage { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    /// <summary>End of BTCPay's monitoring time.</summary>
    public required DateTimeOffset MonitoringUntil { get; init; }
    /// <summary>The payment method ids the invoice has a prompt for.</summary>
    public IReadOnlyCollection<string> PaymentMethodIds { get; init; } = [];
    /// <summary>What the invoice asks for, in <see cref="Currency"/>. Null when it has no fixed price.</summary>
    public decimal? Price { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    /// <summary>The merchant put the invoice away: its checkout is closed to payers.</summary>
    public bool Archived { get; init; }

    public bool IsFinal => Stage is InvoiceStage.Settled or InvoiceStage.Expired or InvoiceStage.Invalid;
}

/// <summary>Reads invoices from BTCPay Server. Behind an interface so the plugin's own logic can be tested alone.</summary>
public interface IInvoiceLookup
{
    Task<InvoiceSnapshot?> GetAsync(string invoiceId, CancellationToken cancellationToken = default);

    /// <summary>The invoices that exist among the given ids. Missing ids are simply absent from the result.</summary>
    Task<IReadOnlyDictionary<string, InvoiceSnapshot>> GetManyAsync(IReadOnlyCollection<string> invoiceIds, CancellationToken cancellationToken = default);
}
