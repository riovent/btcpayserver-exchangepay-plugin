using BTCPayServer.HostedServices;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// What BTCPay Server says about a set of invoices, with the invoices it could not be asked about kept apart
/// from the ones that do not exist. Not knowing what became of an invoice is never taken for the invoice
/// being gone.
/// </summary>
/// <param name="Known">The invoices that exist.</param>
/// <param name="Unreadable">The invoices BTCPay Server could not be asked about, with what went wrong.</param>
internal sealed record InvoiceAnswers(
    IReadOnlyDictionary<string, InvoiceSnapshot> Known,
    IReadOnlyDictionary<string, Exception> Unreadable)
{
    /// <summary>
    /// How many invoices one question covers at most. BTCPay Server is asked about that many with one
    /// query, so a question that fails costs the answers of that many invoices and not of all of them.
    /// </summary>
    internal const int AtOnce = 200;

    /// <summary>
    /// What went wrong with the first question about invoices at once that failed; null when every such
    /// question was answered. It is the only trace of the failure when each invoice alone was answered for.
    /// </summary>
    public Exception? AtOnceFailure { get; init; }

    /// <summary>How many invoices were asked about alone, because the question that covered them failed.</summary>
    public int AskedAlone { get; init; }

    /// <summary>
    /// Asks about the invoices at once, <see cref="AtOnce"/> of them with one question. The invoices of a
    /// question that fails are asked about one by one, because a single invoice that cannot be read makes
    /// the question about all of them fail.
    /// </summary>
    /// <remarks>
    /// Nothing ends the single questions early, however many of them fail one after the other: invoices that
    /// can be read must not wait behind a row of invoices that cannot, and the plugin's own tables are in
    /// BTCPay Server's database, so a database that is not there fails the read of the claims before the
    /// first question is asked. Only the server stopping ends them.
    /// </remarks>
    internal static async Task<InvoiceAnswers> AskAsync(IInvoiceLookup invoices, IReadOnlyCollection<string> invoiceIds,
        CancellationToken cancellationToken)
    {
        var known = new Dictionary<string, InvoiceSnapshot>(StringComparer.Ordinal);
        var unreadable = new Dictionary<string, Exception>(StringComparer.Ordinal);
        Exception? atOnceFailure = null;
        var askedAlone = 0;
        foreach (var part in invoiceIds.Chunk(AtOnce))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var (id, invoice) in await invoices.GetManyAsync(part, cancellationToken))
                    known[id] = invoice;
                continue;
            }
            // A lookup that gives up by itself, with the exception of a cancellation, has not answered either.
            // Only the server stopping ends the run, and that is read from the token, here and in every other
            // place of the releaser and the start-up check.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                atOnceFailure ??= ex;
            }
            foreach (var id in part)
            {
                // BTCPay Server's repository takes no token for a single invoice, so the stop is looked for
                // here: before every question, not after all of them.
                cancellationToken.ThrowIfCancellationRequested();
                askedAlone++;
                try
                {
                    if (await invoices.GetAsync(id, cancellationToken) is { } invoice)
                        known[id] = invoice;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    unreadable[id] = ex;
                }
            }
        }
        return new InvoiceAnswers(known, unreadable) { AtOnceFailure = atOnceFailure, AskedAlone = askedAlone };
    }
}

/// <summary>Gives claims back once their planned release time has passed.</summary>
public sealed class ReservationReleaser(
    ReservationService reservations,
    StoreSettingsService storeSettings,
    IInvoiceLookup invoices,
    RemovalState removal,
    TimeProvider time,
    ILogger<ReservationReleaser> logger) : IPeriodicTask
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    /// <summary>
    /// How many claims one run writes to the log as errors when it could not deal with them. A run that
    /// fails for many claims at once has one cause, and one error each would bury it.
    /// </summary>
    internal const int MaxFaultLines = 3;
    /// <summary>
    /// How many of the claims beyond those the line that counts them lists. Every one of them is also
    /// written at debug level with what went wrong: a claim that is marked as logged for the next hour
    /// was named somewhere.
    /// </summary>
    internal const int MaxFaultNames = 20;
    /// <summary>
    /// How many due claims a run reads at a time. A run that finds a great many due, after the server was
    /// down for long, works through them page by page and never holds more than this many of them.
    /// </summary>
    internal const int PageSize = 500;
    private const string WholeRun = "run";
    private const string AtOnce = "at once";

    // A claim that cannot be dealt with stays due, and the releaser comes back to it every fifteen seconds.
    private readonly FaultLog _claimFaults = new(time);
    // The same for a run that cannot even read what is due.
    private readonly FaultLog _runFaults = new(time);

    public async Task Do(CancellationToken cancellationToken)
    {
        // The server goes on calling this until it restarts; once the plugin's data is being removed
        // there is nothing to release, and soon no table to read.
        using var turn = removal.Enter();
        if (turn is null)
            return;
        try
        {
            await RunAsync(cancellationToken);
            if (_runFaults.Clear(WholeRun))
                logger.LogInformation("Releasing due reservations works again");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (_runFaults.IsNews(WholeRun))
                logger.LogError(ex, "Releasing due reservations failed; it is tried again shortly");
        }
    }

    /// <summary>
    /// Releases what is due. A claim that cannot be dealt with, or whose invoice cannot be read, is left as
    /// it is, written to the log once and tried again in the next run; the other claims are not held up by it.
    /// A claim whose invoice can still not be read when BTCPay Server no longer watches that invoice is
    /// given back with a warning: see <see cref="ReservationData.LateUntil"/>. What is due is read
    /// <see cref="PageSize"/> claims at a time, the one that is due for longest first, and a claim that is
    /// left as it is does not keep the run from the claims behind it.
    /// </summary>
    /// <returns>How many claims were given back.</returns>
    internal async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var atFault = new HashSet<string>(StringComparer.Ordinal);
        var released = 0;
        var named = 0;
        var unnamed = new List<string>();
        var unnamedInAll = 0;
        // What asking about invoices at once came to, over every page of the run.
        var asked = false;
        Exception? atOnceFailure = null;
        var askedAlone = 0;
        var someUnreadable = false;
        DuePosition? after = null;
        while (true)
        {
            // A claim this run moved or gave back is no longer due, and one it left is behind the place
            // the next page starts at: no claim is read twice, however many pages there are.
            var due = await reservations.GetDueAsync(after, PageSize, cancellationToken);
            if (due.Count == 0)
                break;
            var answers = await InvoiceAnswers.AskAsync(invoices, due.Select(r => r.InvoiceId).Distinct(StringComparer.Ordinal).ToArray(), cancellationToken);
            asked = true;
            atOnceFailure ??= answers.AtOnceFailure;
            askedAlone += answers.AskedAlone;
            someUnreadable |= answers.Unreadable.Count > 0;
            released += await ReleasePageAsync(due, answers, LevelOfNews, cancellationToken);
            if (due.Count < PageSize)
                break;
            after = new DuePosition(due[^1].ReleaseAt, due[^1].Id);
        }
        if (asked && atOnceFailure is null)
        {
            if (_runFaults.Clear(AtOnce))
                logger.LogInformation("BTCPay Server can be asked about invoices at once again");
        }
        // An invoice that could not be asked about alone either has its own line, and that line says why.
        // When every invoice alone was answered for, this is the only trace of what went wrong: nothing is
        // held up by it, but every run pays for it with one question for every claim.
        else if (asked && !someUnreadable && _runFaults.IsNews(AtOnce))
            logger.LogWarning(atOnceFailure, "BTCPay Server could not be asked about {Count} invoice(s) at once, so each of them was asked about alone. It is tried again with every run and logged again after an hour if it lasts.", askedAlone);
        if (unnamedInAll > 0)
            logger.LogError("{Count} more claim(s) could not be dealt with in this run and stay as they are for now: {Claims}. They are tried again with every run, and what went wrong with each of them is logged at debug level.",
                unnamedInAll, FaultLog.Names(unnamed, MaxFaultNames, unnamedInAll));
        _claimFaults.KeepOnly(atFault);
        return released;

        // Where the fault of a claim is written in this run: as an error for the first few, at debug level
        // and in the line that counts them for the others, and nowhere when it was written within the hour.
        LogLevel? LevelOfNews(ReservationData reservation)
        {
            atFault.Add(reservation.Id);
            if (!_claimFaults.IsNews(reservation.Id))
                return null;
            if (named < MaxFaultLines)
            {
                named++;
                return LogLevel.Error;
            }
            // The line that counts them names the first of them; the names of the others are not kept.
            unnamedInAll++;
            if (unnamed.Count < MaxFaultNames)
                unnamed.Add($"invoice {reservation.InvoiceId} on account {reservation.AccountId} for {reservation.Asset}");
            return LogLevel.Debug;
        }
    }

    /// <summary>Deals with one page of the claims that are due.</summary>
    /// <param name="levelOfNews">Where the fault of a claim is written in this run; null for nowhere.</param>
    /// <returns>How many claims of the page were given back.</returns>
    private async Task<int> ReleasePageAsync(IReadOnlyList<ReservationData> due, InvoiceAnswers answers,
        Func<ReservationData, LogLevel?> levelOfNews, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var released = 0;
        foreach (var reservation in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            answers.Unreadable.TryGetValue(reservation.InvoiceId, out var unreadable);
            // Without knowing what became of the invoice nothing is given back for as long as a payment
            // can still count for it: a payment that arrives at the last moment BTCPay Server watches the
            // invoice is still credited to it by the late rule.
            if (unreadable is not null && now <= reservation.LateUntil)
            {
                if (levelOfNews(reservation) is { } level)
                    logger.Log(level, unreadable, "Invoice {InvoiceId}: BTCPay Server could not be asked about it, so its claim on account {AccountId} for {Asset} is kept for now. It is tried again with every run and logged again after an hour if it lasts.",
                        reservation.InvoiceId, reservation.AccountId, reservation.Asset);
                continue;
            }
            try
            {
                if (unreadable is not null)
                {
                    // After that moment the late rule credits nothing to the invoice any more, whatever
                    // became of it. Kept longer, the claim would only keep the account from every other
                    // invoice and the exchange read for it, without an end and with no way to end it from a
                    // page. Given back, it is in the state of any claim that was given back on time and
                    // whose late time is over: a deposit that still comes before another invoice holds the
                    // address is left for a person to decide. Nothing is given back when another process of
                    // the server was answered about the invoice meanwhile and moved the claim.
                    if (await reservations.ReleaseUnreadAsync(reservation.Id, cancellationToken))
                    {
                        released++;
                        logger.LogWarning(unreadable, "Invoice {InvoiceId}: BTCPay Server could still not be asked about it, and a late payment has not counted for it since {LateUntil:u}, so its claim on account {AccountId} for {Asset} was given back",
                            reservation.InvoiceId, reservation.LateUntil, reservation.AccountId, reservation.Asset);
                    }
                }
                else if (await ReleaseOrPostponeAsync(reservation, answers.Known, now, cancellationToken))
                {
                    released++;
                    logger.LogInformation("Invoice {InvoiceId}: the claim on account {AccountId} for {Asset} was given back",
                        reservation.InvoiceId, reservation.AccountId, reservation.Asset);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (levelOfNews(reservation) is { } level)
                    logger.Log(level, ex, "Invoice {InvoiceId}: its claim on account {AccountId} for {Asset} could not be given back or moved, so it stays as it is for now. It is tried again with every run and logged again after an hour if it lasts.",
                        reservation.InvoiceId, reservation.AccountId, reservation.Asset);
            }
        }
        return released;
    }

    /// <returns>True when the claim was given back.</returns>
    private async Task<bool> ReleaseOrPostponeAsync(ReservationData reservation, IReadOnlyDictionary<string, InvoiceSnapshot> known,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        // An invoice that is still waiting for payment keeps its claim: its expiry was moved after the
        // reservation was made, and the end of BTCPay Server's monitoring time with it, so the claim's late
        // time moves as well. Everything else (paid, expired, invalid, deleted) is given back.
        if (known.TryGetValue(reservation.InvoiceId, out var invoice) && invoice.Stage == InvoiceStage.Open)
        {
            // The wait of the account that holds the claim: the store's, its exchange's or its own.
            var grace = (await storeSettings.GetForAccountAsync(reservation.StoreId, AccountService.ExchangeOfKey(reservation.AccountKey),
                reservation.AccountId, cancellationToken)).ReleaseGrace;
            var planned = invoice.ExpiresAt + grace;
            if (planned > now)
            {
                await reservations.PostponeAsync(reservation.Id, planned, invoice.MonitoringUntil, cancellationToken);
                return false;
            }
        }
        return await reservations.ReleaseAsync(reservation.Id, cancellationToken);
    }
}

/// <summary>
/// Run once when the server starts: while it was down, invoices may have been paid, expired or deleted
/// without this plugin hearing of it.
/// </summary>
public sealed class ReservationReconciler(
    ReservationService reservations,
    ReservationReleaser releaser,
    IInvoiceLookup invoices,
    ILogger<ReservationReconciler> logger)
{
    /// <summary>
    /// Brings the claims in line with their invoices. An invoice that cannot be read or dealt with is
    /// written to the log and its claims stay as they are; the other invoices are not held up by it. The
    /// run of the releaser that ends the check then gives back what is due, by the releaser's own rules.
    /// </summary>
    internal async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var active = await reservations.ListAllActiveAsync(cancellationToken);
        if (active.Count == 0)
            return 0;
        var answers = await InvoiceAnswers.AskAsync(invoices, active.Select(r => r.InvoiceId).Distinct(StringComparer.Ordinal).ToArray(), cancellationToken);
        // Said only when no line about a single invoice says it: see the releaser.
        if (answers.AtOnceFailure is not null && answers.Unreadable.Count == 0)
            logger.LogWarning(answers.AtOnceFailure, "BTCPay Server could not be asked about {Count} invoice(s) at once at start-up, so each of them was asked about alone", answers.AskedAlone);
        var changed = 0;
        var named = 0;
        var unnamed = new List<string>();
        foreach (var group in active.GroupBy(r => r.InvoiceId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (answers.Unreadable.TryGetValue(group.Key, out var unreadable))
            {
                // When in doubt the claims stay with their invoice.
                logger.Log(LevelOf(group.Key), unreadable, "Invoice {InvoiceId}: BTCPay Server could not be asked about it at start-up, so its claims stay as they are", group.Key);
                continue;
            }
            if (!answers.Known.TryGetValue(group.Key, out var invoice))
            {
                // The invoice is gone: nothing can be credited to it any more.
                var gone = await ReleaseAllAsync(group, cancellationToken);
                changed += gone.Released;
                if (gone.Failure is not null)
                    logger.Log(LevelOf(group.Key), gone.Failure, "Invoice {InvoiceId} no longer exists, but {Failed} of its {Count} claim(s) could not be given back at start-up. What could not be given back stays as it is and is given back when it is due",
                        group.Key, gone.Failed, group.Count());
                // Not said when somebody else gave them back in the meantime: this check did nothing then.
                else if (gone.Released > 0)
                    logger.LogInformation("Invoice {InvoiceId} no longer exists; its claims were given back", group.Key);
                continue;
            }
            try
            {
                changed += await ReconcileAsync(invoice, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // What was planned for the claims before still stands.
                logger.Log(LevelOf(group.Key), ex, "Invoice {InvoiceId}: its claims could not be brought in line with it at start-up, so they stay as they are", group.Key);
            }
        }
        if (unnamed.Count > 0)
            logger.LogError("The claims of {Count} more invoice(s) could not be brought in line with them at start-up and stay as they are: {Invoices}. What went wrong with each of them is logged at debug level.",
                unnamed.Count, FaultLog.Names(unnamed, ReservationReleaser.MaxFaultNames));
        // What is due by now is given back before the server takes requests. This is a run of the releaser
        // like any other: when it fails, the releaser says so and comes again in a few seconds, and what the
        // check above did is neither undone nor lost from the report.
        await releaser.Do(cancellationToken);
        return changed;

        // As in the releaser: an error for the first few invoices, and the others at debug level and in the
        // line that counts them.
        LogLevel LevelOf(string invoiceId)
        {
            if (named < ReservationReleaser.MaxFaultLines)
            {
                named++;
                return LogLevel.Error;
            }
            unnamed.Add(invoiceId);
            return LogLevel.Debug;
        }
    }

    /// <summary>
    /// Gives back every claim of an invoice that is gone. A claim that cannot be given back does not keep
    /// the other claims of the invoice, and what was given back is counted whatever became of the rest.
    /// </summary>
    private async Task<(int Released, int Failed, Exception? Failure)> ReleaseAllAsync(IEnumerable<ReservationData> claims,
        CancellationToken cancellationToken)
    {
        var released = 0;
        var failed = 0;
        Exception? failure = null;
        foreach (var reservation in claims)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await reservations.ReleaseAsync(reservation.Id, cancellationToken))
                    released++;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failed++;
                failure ??= ex;
            }
        }
        return (released, failed, failure);
    }

    private async Task<int> ReconcileAsync(InvoiceSnapshot invoice, CancellationToken cancellationToken)
    {
        if (invoice.Stage is InvoiceStage.Paid or InvoiceStage.Settled)
            return await reservations.OnInvoicePaidAsync(invoice.Id, cancellationToken);
        if (invoice.IsFinal)
            return await reservations.OnInvoiceEndedAsync(invoice.Id, cancellationToken);
        return 0;
    }
}
