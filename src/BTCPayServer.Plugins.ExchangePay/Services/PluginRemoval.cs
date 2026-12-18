using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What stands in BTCPay Server's own tables under the plugin's payment and payout methods.</summary>
/// <param name="Stores">Stores whose settings name the plugin: a payment method, a limit, the default method or a rate source.</param>
/// <param name="StoresWithOwnScript">Stores whose own rate script names a rate source of the plugin. The script is not changed.</param>
/// <param name="TemplateNamesPlugin">True when the settings new stores start with name the plugin.</param>
/// <param name="Invoices">Invoices that carry a prompt of the plugin.</param>
/// <param name="OpenInvoices">Of those, the ones still open on which a payer was shown a deposit address.</param>
/// <param name="Payments">Payments received through the plugin. They stay.</param>
/// <param name="UnsettledPayments">Of those, the ones the exchange has not made final yet.</param>
/// <param name="PayoutsWaiting">Payouts through the plugin that wait to be approved or paid. They are cancelled.</param>
/// <param name="PayoutsInProgress">Payouts through the plugin that are being paid. They stay as they are.</param>
/// <param name="PayoutsCompleted">Payouts through the plugin that were paid. They stay.</param>
public sealed record BTCPayTraces(
    int Stores, int StoresWithOwnScript, bool TemplateNamesPlugin,
    int Invoices, int OpenInvoices, int Payments, int UnsettledPayments,
    int PayoutsWaiting, int PayoutsInProgress, int PayoutsCompleted);

public sealed record StoresCleaned(int Stores, bool Template);

public sealed record PayoutsCleaned(int Cancelled, int LeftInProgress);

public sealed record InvoicesCleaned(int PromptsRemoved, int PromptsKept);

/// <summary>
/// The removal's side in BTCPay Server's own tables. Every step can be taken again: what it already took
/// out it does not find a second time.
/// </summary>
public interface IBTCPayRemoval
{
    Task<BTCPayTraces> CountAsync(CancellationToken cancellationToken = default);

    /// <summary>Takes the plugin out of every store's settings and out of the settings new stores start with.</summary>
    Task<StoresCleaned> CleanStoresAsync(CancellationToken cancellationToken = default);

    /// <summary>Cancels the payouts through the plugin that nobody has begun to pay.</summary>
    Task<PayoutsCleaned> CancelPayoutsAsync(CancellationToken cancellationToken = default);

    /// <summary>Takes the plugin's prompts out of the invoices, as <see cref="RemovalEdits.CleanInvoice"/> says.</summary>
    Task<InvoicesCleaned> CleanInvoicesAsync(CancellationToken cancellationToken = default);
}

/// <summary>BTCPay Server's own way of taking a plugin's files away, which it does when it starts the next time.</summary>
public interface IPluginUninstall
{
    /// <summary>True when BTCPay Server already has the order to take the plugin's files away.</summary>
    bool Queued { get; }

    void Queue();
}

/// <summary>What a removal would find, for the page that asks before it starts.</summary>
/// <param name="Accounts">Exchange accounts the stores connected. Their API keys go with the tables.</param>
/// <param name="Deposits">Deposits the plugin has seen.</param>
/// <param name="OpenRuns">Settlement runs that have not ended.</param>
/// <param name="OpenWithdrawals">Withdrawals for payouts that have not ended.</param>
public sealed record RemovalPreview(BTCPayTraces BTCPay, int Accounts, int Deposits, int OpenRuns, int OpenWithdrawals, bool UninstallQueued)
{
    /// <summary>
    /// Gift cards whose code was sent and of which nobody knows yet whether the exchange redeemed it: the
    /// answer is still being looked up, or the entry waits for a person. What such a card held may be on
    /// the exchange account with nothing written on its invoice.
    /// </summary>
    public int OpenGiftCards { get; init; }

    /// <summary>
    /// True when something is still under way that the removal cuts off: a payer who may still pay to an
    /// address nobody will read any more, money that has not arrived for good, a payout somebody waits
    /// for, a gift card of which nobody would find out any more what became of it.
    /// </summary>
    public bool InTheWay =>
        BTCPay.OpenInvoices + BTCPay.UnsettledPayments + BTCPay.PayoutsWaiting + BTCPay.PayoutsInProgress + OpenRuns + OpenWithdrawals +
        OpenGiftCards > 0;
}

public enum RemovalStage
{
    NotStarted,
    Running,
    Done,
    Failed
}

/// <summary>The steps of a removal, in the order they are taken: what can be put back first, what cannot last.</summary>
public enum RemovalStep
{
    StopWork,
    Stores,
    Payouts,
    Invoices,
    Tables,
    Uninstall
}

/// <summary>Where a removal stands and what it has done so far.</summary>
/// <param name="Step">The step being taken, or the one that failed.</param>
/// <param name="Error">Why the removal stopped, when it failed.</param>
/// <param name="UninstallError">Why BTCPay Server could not be told to take the plugin's files away. The data is gone all the same.</param>
public sealed record RemovalProgress(
    RemovalStage Stage, RemovalStep? Step = null, StoresCleaned? Stores = null, PayoutsCleaned? Payouts = null,
    InvoicesCleaned? Invoices = null, bool TablesDropped = false, bool UninstallQueued = false,
    string? Error = null, string? UninstallError = null)
{
    /// <summary>Whether a step is behind. The last one is behind only when BTCPay Server took the order.</summary>
    public bool Reached(RemovalStep step) => Stage == RemovalStage.Done
        ? step != RemovalStep.Uninstall || UninstallQueued
        : Step is { } now && step < now;
}

/// <summary>
/// Removes everything the plugin keeps on a server: its own tables with everything in them, and what it
/// wrote into BTCPay Server's stores, invoices and payouts as far as those can do without it. BTCPay
/// Server's own "Uninstall" only takes the plugin's files away and asks the plugin nothing, so this has to
/// run first, while the plugin is still there.
/// <para>
/// The order goes from what can be put back to what cannot: the plugin stops working, the stores stop
/// naming it, waiting payouts are cancelled, the invoices lose its prompts, and only then the tables go.
/// Last, BTCPay Server is told to take the files away at its next start, so that no start finds the
/// plugin without its tables and creates them again. A removal that failed can be started again.
/// </para>
/// </summary>
public sealed class PluginRemoval(
    RemovalState state,
    IEnumerable<PluginWorker> workers,
    IBTCPayRemoval btcpay,
    IPluginUninstall uninstall,
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ILogger<PluginRemoval> logger)
{
    /// <summary>What the person types to say that the removal is meant.</summary>
    public const string ConfirmationPhrase = "REMOVE EXCHANGEPAY";

    /// <summary>How long one worker gets to end, and how long the requests under way get to finish.</summary>
    internal TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(30);

    private const string DropSchema = "DROP SCHEMA IF EXISTS \"" + ExchangePayConstants.DatabaseSchema + "\" CASCADE";
    // Without a schema in front: where it was created, the first schema of the connection's search path.
    private const string DropHistory = "DROP TABLE IF EXISTS \"" + ExchangePayConstants.MigrationsHistoryTable + "\"";

    private readonly Lock _gate = new();
    private RemovalProgress _progress = new(RemovalStage.NotStarted);
    private Task _run = Task.CompletedTask;

    public RemovalProgress Progress
    {
        get
        {
            lock (_gate)
                return _progress;
        }
    }

    /// <summary>The run under way or the last one; done when none was started.</summary>
    internal Task Run
    {
        get
        {
            lock (_gate)
                return _run;
        }
    }

    public async Task<RemovalPreview> PreviewAsync(CancellationToken cancellationToken = default)
    {
        var traces = await btcpay.CountAsync(cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var accounts = await db.Accounts.CountAsync(cancellationToken);
        var deposits = await db.Deposits.CountAsync(cancellationToken);
        var openRuns = await db.SettlementRuns.CountAsync(run =>
            run.State == SettlementRunState.AwaitingApproval || run.State == SettlementRunState.Ready
            || run.State == SettlementRunState.Running || run.State == SettlementRunState.NeedsPerson, cancellationToken);
        var openWithdrawals = await db.PayoutWithdrawals.CountAsync(withdrawal =>
            withdrawal.State == PayoutWithdrawalState.Created || withdrawal.State == PayoutWithdrawalState.Queued
            || withdrawal.State == PayoutWithdrawalState.Sending || withdrawal.State == PayoutWithdrawalState.Accepted
            || withdrawal.State == PayoutWithdrawalState.Unknown, cancellationToken);
        var openGiftCards = await db.GiftCardRedemptions.CountAsync(card =>
            card.State == GiftCardRedemptionState.Sending || card.State == GiftCardRedemptionState.Unknown
            || card.State == GiftCardRedemptionState.Undecided, cancellationToken);
        return new RemovalPreview(traces, accounts, deposits, openRuns, openWithdrawals, uninstall.Queued) { OpenGiftCards = openGiftCards };
    }

    /// <summary>Starts the removal, or starts it again after it failed. False when one is running or is done.</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (_progress.Stage is RemovalStage.Running or RemovalStage.Done)
                return false;
            _progress = new RemovalProgress(RemovalStage.Running, RemovalStep.StopWork);
            // From here on nothing of the plugin starts new work, whatever becomes of the run.
            state.Begin();
            _run = Task.Run(RunAsync);
            return true;
        }
    }

    private async Task RunAsync()
    {
        try
        {
            await StopWorkAsync();

            Advance(progress => progress with { Step = RemovalStep.Stores });
            var stores = await btcpay.CleanStoresAsync();
            Advance(progress => progress with { Step = RemovalStep.Payouts, Stores = stores });
            var payouts = await btcpay.CancelPayoutsAsync();
            Advance(progress => progress with { Step = RemovalStep.Invoices, Payouts = payouts });
            var invoices = await btcpay.CleanInvoicesAsync();
            Advance(progress => progress with { Step = RemovalStep.Tables, Invoices = invoices });
            await DropTablesAsync();
            Advance(progress => progress with { Step = RemovalStep.Uninstall, TablesDropped = true });

            string? uninstallError = null;
            try
            {
                uninstall.Queue();
            }
            catch (Exception ex)
            {
                // The data is gone either way. The page says what to do by hand.
                logger.LogError(ex, "ExchangePay's data was removed, but BTCPay Server could not be told to uninstall the plugin");
                uninstallError = Describe(ex);
            }
            Advance(progress => progress with
            {
                Stage = RemovalStage.Done,
                Step = null,
                UninstallQueued = uninstallError is null,
                UninstallError = uninstallError
            });
            logger.LogWarning("ExchangePay's data was removed from this server: {Stores} stores cleaned, {Cancelled} payouts cancelled, "
                + "{Removed} prompts removed from invoices and {Kept} kept, the plugin's tables dropped",
                stores.Stores, payouts.Cancelled, invoices.PromptsRemoved, invoices.PromptsKept);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The removal of ExchangePay's data stopped at the step {Step}", Progress.Step);
            Advance(progress => progress with { Stage = RemovalStage.Failed, Error = Describe(ex) });
        }
    }

    /// <summary>
    /// Why a run stopped, for the page: the kind of error and, where the database refused, the database's
    /// own words for it. Anything else may carry a row's content; the server's log has the whole of it.
    /// </summary>
    private static string Describe(Exception exception)
    {
        for (var inner = exception; inner is not null; inner = inner.InnerException)
        {
            if (inner is PostgresException refused)
                return $"The database refused a step ({refused.SqlState}: {refused.MessageText}).";
        }
        return exception switch
        {
            OperationCanceledException or TimeoutException => "A step did not finish in time.",
            DbUpdateException or System.Data.Common.DbException => "The database could not be written.",
            _ => $"Unexpected error ({exception.GetType().Name})."
        };
    }

    private async Task StopWorkAsync()
    {
        await Task.WhenAll(workers.Select(StopAsync));
        if (!await state.WaitUntilIdleAsync(Patience))
            logger.LogWarning("{AtWork} requests of ExchangePay were still under way when its data was removed", state.AtWork);
    }

    private async Task StopAsync(PluginWorker worker)
    {
        using var limit = new CancellationTokenSource(Patience);
        try
        {
            try
            {
                // The limit holds for a worker that does not look at the token, too.
                await worker.StopAsync(limit.Token).WaitAsync(Patience);
            }
            finally
            {
                // The wait can give up a moment before the token itself runs out, and a token that is
                // put away first never does: a worker that waits for it is told to end here at the latest.
                await limit.CancelAsync();
            }
        }
        catch (Exception ex)
        {
            // A worker that does not end cleanly must not keep the data on the server: it is stopped as
            // far as it can be, and whatever it still tries finds the tables gone.
            logger.LogWarning(ex, "The worker {Worker} did not stop cleanly before the removal", worker.Name);
        }
    }

    private async Task DropTablesAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            // Something that still holds one of the tables must not make the removal hang for good.
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '30s'");
            await db.Database.ExecuteSqlRawAsync(DropSchema);
            await db.Database.ExecuteSqlRawAsync(DropHistory);
            await transaction.CommitAsync();
        });
    }

    private void Advance(Func<RemovalProgress, RemovalProgress> change)
    {
        lock (_gate)
            _progress = change(_progress);
    }
}
