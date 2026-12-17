using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Payments;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What crediting a deposit to an invoice by hand came to.</summary>
/// <param name="Ok">True when the deposit belongs to the invoice now.</param>
/// <param name="Error">Why nothing was credited, for the person who asked. Null when the deposit was credited.</param>
/// <param name="Deposit">The deposit as it stands after the decision. Null when nothing was credited.</param>
public sealed record AssignResult(bool Ok, string? Error, DepositData? Deposit)
{
    /// <summary>
    /// True when the deposit belongs to the invoice and its payment is not on record: writing it failed
    /// with an error, so that it is not known whether the invoice has it, or it is on the invoice and
    /// could not be noted on the deposit. The deposit stays with the invoice, and the payment is made up
    /// for like every other payment that was never written.
    /// </summary>
    public bool PaymentOwed => Ok && Deposit is { PaymentId: null };

    public static AssignResult Failed(string error) => new(false, error, null);
}

/// <summary>
/// What a person decides about a deposit on the store's pages: to which invoice a deposit goes that the
/// rules could not credit, that a deposit is no payment at all, and that the payment of a deposit which
/// has none on record is written now. The payment itself is written by <see cref="DepositService"/>, the
/// same way as for a deposit the rules credited, and a decision waits its turn at the deposit's exchange
/// account like a read of that account does (<see cref="DepositLocks"/>).
/// </summary>
public sealed class DepositDecisions(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    DepositService deposits,
    DepositLocks locks,
    IInvoiceLookup invoices,
    IPaymentRecorder recorder,
    TimeProvider time,
    ILogger<DepositDecisions> logger)
{
    /// <summary>
    /// Writes the payment of a deposit that belongs to an invoice of the store and has none on record,
    /// because a person asked for it on the deposit's page.
    /// </summary>
    /// <param name="depositId">The id of the deposit row, as returned by the lists.</param>
    public Task<PaymentWriteResult> WritePaymentAsync(string storeId, string depositId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(depositId);
        return deposits.WriteOwedAsync(storeId, depositId, cancellationToken);
    }

    /// <summary>
    /// Sets an ownerless deposit aside because a person said it is not a payment for an invoice, or puts
    /// it back among the deposits that wait for a decision.
    /// </summary>
    /// <returns>False when the store can't see the deposit or an invoice owns it.</returns>
    public async Task<bool> SetAsideAsync(string storeId, string depositId, bool aside, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(depositId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await DepositQueries.Visible(db, storeId).FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
        if (row is null || row.HasOwner)
            return false;
        DateTimeOffset? at = aside ? row.SetAsideAt ?? time.GetUtcNow() : null;
        var updated = await db.Deposits.Where(d => d.Id == row.Id && d.InvoiceId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.SetAsideAt, at), cancellationToken);
        if (updated > 0)
            logger.LogInformation("Store {StoreId}: deposit {DepositId} was {Action} by hand", storeId, row.DepositId,
                aside ? "set aside" : "put back among the deposits to decide on");
        return updated > 0;
    }

    public const string AmountChangedText =
        "The exchange reports another amount for this deposit than the page you confirmed showed. Look at the deposit again.";

    /// <summary>
    /// Why a person can't credit the deposit to an invoice right now. Null when nothing about the deposit
    /// itself stands in the way.
    /// </summary>
    public static string? WhyNotAssignable(DepositData deposit)
    {
        ArgumentNullException.ThrowIfNull(deposit);
        if (deposit.HasOwner)
            return $"The deposit already belongs to invoice {deposit.InvoiceId}.";
        if (deposit.Amount <= 0)
            return "The deposit has no amount.";
        return deposit.State switch
        {
            DepositState.Settled => null,
            DepositState.Failed => "The exchange rejected or returned this deposit, so it can't be credited.",
            DepositState.Held => "The exchange is holding this deposit until the account's owner acts. Sign in at the exchange and complete what it asks for; the deposit can be credited after that.",
            _ => "The exchange has not finished this deposit yet. It can be credited once the exchange counts it as final."
        };
    }

    /// <summary>
    /// Credits an ownerless deposit to an invoice of the store because a person said so. The deposit must be
    /// on one of the store's accounts and final at the exchange, and the invoice must accept the deposit's
    /// asset through this plugin. A deposit the exchange has not finished is refused: after a decision by
    /// hand nothing may be left that can still fail, because an unfinished deposit is only followed for a
    /// limited time. The deposit is given back to the deposits that wait for a decision only when BTCPay
    /// Server answered that the invoice does not get the payment. When writing the payment ends in an
    /// error the deposit stays with the invoice (<see cref="AssignResult.PaymentOwed"/>).
    /// </summary>
    /// <param name="depositId">The id of the deposit row, as returned by the lists.</param>
    public Task<AssignResult> AssignDepositAsync(string storeId, string depositId, string invoiceId, CancellationToken cancellationToken = default) =>
        AssignDepositAsync(storeId, depositId, invoiceId, null, cancellationToken);

    /// <summary>
    /// <see cref="AssignDepositAsync(string, string, string, CancellationToken)"/> for a person who was shown
    /// an amount: the deposit is credited only while it still has that amount.
    /// </summary>
    /// <param name="shownAmount">The amount the page that asked showed; null when no page asked.</param>
    public async Task<AssignResult> AssignDepositAsync(string storeId, string depositId, string invoiceId, decimal? shownAmount,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(depositId);
        ArgumentException.ThrowIfNullOrWhiteSpace(invoiceId);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await DepositQueries.Visible(db, storeId).FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
        if (row is null)
            return AssignResult.Failed("The deposit was not found.");
        // Decided on the deposit as it stands once no read of its account is at work on it: a read that
        // has just learnt that the exchange rejected the deposit must not be overtaken by this decision.
        using var accountLock = await locks.AcquireAsync(row.AccountKey, cancellationToken);
        row = await DepositQueries.Visible(db, storeId).FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
        if (row is null)
            return AssignResult.Failed("The deposit was not found.");
        if (WhyNotAssignable(row) is { } obstacle)
            return AssignResult.Failed(obstacle);
        // The person decided on the amount the page showed. Asked here, once no read of the account is at
        // work, so that an amount the exchange has corrected since is not credited unseen.
        if (shownAmount is { } shown && row.Amount != shown)
            return AssignResult.Failed(AmountChangedText);
        // One deposit pays one invoice: a person cannot credit a second time what another API key of
        // the same exchange account has already read and credited.
        if (await DepositService.OwnedTwins(db, row.AccountKey, row.DepositId, row.Asset, row.Address).AnyAsync(cancellationToken))
            return AssignResult.Failed(DepositService.CreditedThroughAnotherKeyReason);

        var invoice = await invoices.GetAsync(invoiceId, cancellationToken);
        if (invoice is null || !string.Equals(invoice.StoreId, storeId, StringComparison.Ordinal))
            return AssignResult.Failed("The invoice was not found in this store.");
        var paymentMethodId = ExchangePayAssets.IdOf(row.Asset);
        if (!invoice.PaymentMethodIds.Contains(paymentMethodId, StringComparer.OrdinalIgnoreCase))
            return AssignResult.Failed($"The invoice does not accept {row.Asset} through ExchangePay.");

        // The reservation the invoice had on this account, when there was one, gives the payment its address.
        var reservations = await db.Reservations.AsNoTracking()
            .Where(r => r.InvoiceId == invoiceId && r.PaymentMethodId == paymentMethodId && r.Address != null)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(cancellationToken);
        var reservation = reservations.FirstOrDefault(r => r.AccountKey == row.AccountKey) ?? reservations.FirstOrDefault();

        if (!await DepositService.TakeOwnershipAsync(db, row, storeId, invoice.Id, paymentMethodId, reservation?.Id, AttributionKind.Matched,
                "Credited to the invoice by hand.", true, cancellationToken))
        {
            // The deposit is not what this decision went by any more. The person is told what it is now.
            var changed = await db.Deposits.AsNoTracking().FirstOrDefaultAsync(d => d.Id == depositId, cancellationToken);
            if (changed is null)
                return AssignResult.Failed("The deposit was not found.");
            if (changed.HasOwner)
                return AssignResult.Failed("The deposit was credited to an invoice in the meantime.");
            if (await DepositService.OwnedTwins(db, changed.AccountKey, changed.DepositId, changed.Asset, changed.Address).AnyAsync(cancellationToken))
                return AssignResult.Failed(DepositService.CreditedThroughAnotherKeyReason);
            return AssignResult.Failed(WhyNotAssignable(changed) ??
                "What the exchange reports about this deposit changed while it was being credited, so nothing was credited. Have a look at the deposit as it is now and decide again.");
        }
        // The deposit has its owner. What follows belongs to that and does not end with the request: a
        // request that is given up at this point would leave the deposit without its payment.
        var uncancelled = CancellationToken.None;
        // The payment is written from the row as it stands with its owner: another server process may have
        // saved more about the deposit since this request read it.
        row = await db.Deposits.AsNoTracking().FirstOrDefaultAsync(d => d.Id == depositId, uncancelled) ?? row;

        var accounts = await db.Accounts.AsNoTracking().Where(a => a.AccountKey == row.AccountKey)
            .ToDictionaryAsync(a => a.Id, StringComparer.Ordinal, uncancelled);
        var outcome = await deposits.RecordAsync(db, row, reservation, accounts, false, uncancelled);
        if (outcome is PaymentRecordOutcome.Conflict or PaymentRecordOutcome.InvoiceUnavailable)
        {
            // BTCPay Server answered, and the answer is that this invoice does not get the payment:
            // nothing was credited, and the deposit waits for a decision again.
            await DepositService.GiveBackAsync(db, row.Id, invoice.Id,
                "Crediting it to an invoice by hand failed, so it waits for a decision again.", uncancelled);
            return AssignResult.Failed(outcome == PaymentRecordOutcome.Conflict
                ? "A payment for this deposit already exists on another invoice."
                : $"Invoice {invoice.Id} can't take the payment: it no longer exists, or it can no longer be paid with {row.Asset} through ExchangePay.");
        }
        logger.LogInformation("Store {StoreId}: deposit {DepositId} was assigned by hand to invoice {InvoiceId}", storeId, row.DepositId, invoice.Id);
        if (row.PaymentId is null)
        {
            // An error, and no answer: the invoice may have the payment or not. The deposit is not given
            // back, because a deposit without an owner whose payment is on an invoice could be credited or
            // set aside a second time. It stays with the invoice, and the payment is made up for: the next
            // try finds it under its id or writes it.
            logger.LogWarning("Store {StoreId}: deposit {DepositId} belongs to invoice {InvoiceId} now, but its payment is not on record. It is made up for like every payment that was never written.",
                storeId, row.DepositId, invoice.Id);
        }
        try
        {
            await recorder.WriteInvoiceLogAsync(invoice.Id,
                $"Deposit {row.DepositId} ({row.Amount} {row.Asset}) was assigned to this invoice by hand.", false, uncancelled);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Invoice {InvoiceId}: the note about a manual assignment could not be written", invoice.Id);
        }
        return new AssignResult(true, null, await db.Deposits.AsNoTracking().FirstOrDefaultAsync(d => d.Id == row.Id, uncancelled) ?? row);
    }
}
