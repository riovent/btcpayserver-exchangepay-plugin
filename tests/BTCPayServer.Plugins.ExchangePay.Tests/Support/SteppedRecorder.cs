using BTCPayServer.Plugins.ExchangePay.Services;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// A recorder a test can stop between two steps, or have fail after a write went through: the moments
/// another server process, or a fault, can fall into. Without a step set it is the recorder it wraps.
/// </summary>
internal sealed class SteppedRecorder(IPaymentRecorder inner) : IPaymentRecorder
{
    /// <summary>Runs before the payment is written or looked for.</summary>
    public Func<DepositPayment, Task>? BeforeAdd { get; set; }
    /// <summary>Runs after the write went through, with what it answered. Throwing here is "written, then an error".</summary>
    public Func<DepositPayment, PaymentRecordOutcome, Task>? AfterAdd { get; set; }
    public Func<DepositPayment, Task>? BeforeUpdate { get; set; }
    public Func<DepositPayment, PaymentRecordOutcome, Task>? AfterUpdate { get; set; }

    public async Task<PaymentRecordOutcome> AddAsync(DepositPayment payment, CancellationToken cancellationToken = default)
    {
        if (BeforeAdd is { } before)
            await before(payment);
        var outcome = await inner.AddAsync(payment, cancellationToken);
        if (AfterAdd is { } after)
            await after(payment, outcome);
        return outcome;
    }

    public async Task<PaymentRecordOutcome> UpdateAsync(DepositPayment payment, CancellationToken cancellationToken = default)
    {
        if (BeforeUpdate is { } before)
            await before(payment);
        var outcome = await inner.UpdateAsync(payment, cancellationToken);
        if (AfterUpdate is { } after)
            await after(payment, outcome);
        return outcome;
    }

    public Task<RecordedPaymentStatus?> FindAsync(DepositPayment payment, CancellationToken cancellationToken = default) =>
        inner.FindAsync(payment, cancellationToken);

    public Task WriteInvoiceLogAsync(string invoiceId, string message, bool warning, CancellationToken cancellationToken = default) =>
        inner.WriteInvoiceLogAsync(invoiceId, message, warning, cancellationToken);
}

/// <summary>A place a test holds a step at: the step says that it arrived and waits to be let go.</summary>
internal sealed class Pause
{
    private int _held;

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Holds the first step that arrives; every later one passes.</summary>
    public async Task HoldAsync()
    {
        if (Interlocked.Exchange(ref _held, 1) == 1)
            return;
        Entered.TrySetResult();
        await Release.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    public Task WaitUntilHeldAsync() => Entered.Task.WaitAsync(TimeSpan.FromSeconds(60));
}
