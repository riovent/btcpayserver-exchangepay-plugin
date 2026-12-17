using BTCPayServer.Plugins.ExchangePay.Services;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// BTCPay Server's side of a removal as a test sets it: what a count would find, and steps that note that
/// they were taken and can be made to wait, to look at the database, or to fail.
/// </summary>
internal sealed class FakeBTCPayRemoval : IBTCPayRemoval
{
    public const string StoresStep = "stores";
    public const string PayoutsStep = "payouts";
    public const string InvoicesStep = "invoices";

    private readonly List<string> _taken = [];

    public BTCPayTraces Traces { get; set; } = new(0, 0, false, 0, 0, 0, 0, 0, 0, 0);
    public StoresCleaned Stores { get; set; } = new(2, true);
    public PayoutsCleaned Payouts { get; set; } = new(3, 1);
    public InvoicesCleaned Invoices { get; set; } = new(5, 4);

    /// <summary>What a step does before it answers.</summary>
    public Func<string, Task>? OnStep { get; set; }

    /// <summary>The steps in the order they were taken, one entry for each time.</summary>
    public IReadOnlyList<string> Taken
    {
        get
        {
            lock (_taken)
                return [.. _taken];
        }
    }

    public Task<BTCPayTraces> CountAsync(CancellationToken cancellationToken = default) => Task.FromResult(Traces);

    public async Task<StoresCleaned> CleanStoresAsync(CancellationToken cancellationToken = default)
    {
        await StepAsync(StoresStep);
        return Stores;
    }

    public async Task<PayoutsCleaned> CancelPayoutsAsync(CancellationToken cancellationToken = default)
    {
        await StepAsync(PayoutsStep);
        return Payouts;
    }

    public async Task<InvoicesCleaned> CleanInvoicesAsync(CancellationToken cancellationToken = default)
    {
        await StepAsync(InvoicesStep);
        return Invoices;
    }

    private async Task StepAsync(string step)
    {
        lock (_taken)
            _taken.Add(step);
        if (OnStep is { } onStep)
            await onStep(step);
    }
}

/// <summary>BTCPay Server's order to take the plugin's files away, as a test sets it.</summary>
internal sealed class FakePluginUninstall : IPluginUninstall
{
    public bool Queued { get; set; }

    /// <summary>How often the order was asked for.</summary>
    public int Asked { get; private set; }

    /// <summary>What BTCPay Server answers the order with instead of taking it.</summary>
    public Exception? Refuses { get; set; }

    public Action? OnQueue { get; set; }

    public void Queue()
    {
        Asked++;
        OnQueue?.Invoke();
        if (Refuses is { } refusal)
            throw refusal;
        Queued = true;
    }
}
