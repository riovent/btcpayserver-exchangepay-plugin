using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using ExchangePay.Core.Matching;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What a deposit still waits for once it belongs to an invoice.</summary>
public enum DepositNeed
{
    /// <summary>Nothing: no invoice owns it, or its payment is on record and is the one its state calls for.</summary>
    Nothing,
    /// <summary>
    /// A payment: the deposit is final at the exchange and has none on record. The payment can be written
    /// from what is stored, by the watcher or by a person on the deposit's page.
    /// </summary>
    Payment,
    /// <summary>
    /// A read of its account that returns it: the exchange has not finished the deposit, or the payment on
    /// record is not the one its state calls for (<see cref="DepositService.PaymentCanChange"/>). Nothing
    /// about such a deposit is written from what is stored.
    /// </summary>
    Read
}

/// <summary>Why the watcher does nothing for the sake of a deposit that still waits for something.</summary>
public enum DepositLeftAlone
{
    /// <summary>The deposit was first read longer ago than <see cref="DepositWatcher.FollowLimit"/>.</summary>
    FirstReadTooLongAgo,
    /// <summary>The exchange dates the deposit further back than <see cref="DepositWatcher.FollowReach"/>.</summary>
    DatedTooFarBack,
    /// <summary>No key of the deposit's exchange account works, so the account is not read.</summary>
    NoWorkingKey
}

/// <summary>What the watcher's reads for invoices ask of one exchange account at the moment.</summary>
/// <param name="Assets">The assets invoices wait for there or can still be paid late with.</param>
/// <param name="From">Start of the oldest reservation that can still get a payment there.</param>
public sealed record InvoiceReads(IReadOnlySet<string> Assets, DateTimeOffset From);

/// <summary>
/// What a deposit still waits for and what the server does about it by itself. The pages take every
/// sentence about "the server still tries" or "still asks the exchange" from here, and it says what
/// <see cref="DepositWatcher"/> does: its tries to write a missing payment, its reads for deposits that are
/// not finished, and its reads for invoices that can still be paid.
/// </summary>
/// <param name="Until">
/// Until when the watcher acts for the sake of this deposit: tries to write its payment
/// (<see cref="DepositNeed.Payment"/>) or reads its account to ask about it (<see cref="DepositNeed.Read"/>).
/// Null when it does not, or no longer.
/// </param>
/// <param name="WithInvoiceReads">
/// True when the account is read for invoices that can still be paid there and that read reaches back to
/// the deposit. A read that returns the deposit writes a missing payment and brings one that is there in
/// line with what the exchange says, whatever else is over for the deposit.
/// </param>
/// <param name="LeftAlone">Why <paramref name="Until"/> is null for a deposit that waits for something.</param>
public sealed record DepositOutlook(DepositNeed Need, DateTimeOffset? Until, bool WithInvoiceReads, DepositLeftAlone? LeftAlone)
{
    public static DepositOutlook Nothing { get; } = new(DepositNeed.Nothing, null, false, null);

    /// <summary>True while the server still does something by itself about what the deposit waits for.</summary>
    public bool ByItself => Until is not null || WithInvoiceReads;

    private static readonly Func<DepositData, bool> CanChange = DepositService.PaymentCanChange.Compile();

    public static DepositNeed NeedOf(DepositData deposit)
    {
        ArgumentNullException.ThrowIfNull(deposit);
        if (!deposit.HasOwner)
            return DepositNeed.Nothing;
        if (deposit.PaymentId is null && DepositService.IsFinal(deposit.State))
            return DepositNeed.Payment;
        return CanChange(deposit) ? DepositNeed.Read : DepositNeed.Nothing;
    }

    /// <param name="keyWorks">True when a key of the deposit's exchange account works, whichever store saved it.</param>
    /// <param name="invoiceReads">What the watcher reads the deposit's account for on behalf of invoices. Null when no invoice can be paid there.</param>
    public static DepositOutlook Of(DepositData deposit, DateTimeOffset now, bool keyWorks, InvoiceReads? invoiceReads)
    {
        var need = NeedOf(deposit);
        if (need == DepositNeed.Nothing)
            return Nothing;

        // DepositWatcher.LoadTargetsAsync: the read for invoices returns a deposit of one of its assets
        // that arrived no earlier than the clock tolerance before the oldest reservation.
        var arrived = deposit.Timestamp < deposit.FirstSeen ? deposit.Timestamp : deposit.FirstSeen;
        var withInvoiceReads = keyWorks && invoiceReads is not null && invoiceReads.Assets.Contains(deposit.Asset) &&
                               arrived >= invoiceReads.From - DepositAttributor.ClockSkew;
        // DepositWatcher.WriteOwedPaymentsAsync and LoadUnfinishedAsync: both count from the first read.
        var recent = deposit.FirstSeen > now - DepositWatcher.FollowLimit;
        var followedUntil = deposit.FirstSeen + DepositWatcher.FollowLimit;
        if (need == DepositNeed.Payment)
        {
            // Written from what is stored: no key is needed for that.
            return recent
                ? new DepositOutlook(need, followedUntil, withInvoiceReads, null)
                : new DepositOutlook(need, null, withInvoiceReads, DepositLeftAlone.FirstReadTooLongAgo);
        }

        if (!recent)
            return new DepositOutlook(need, null, withInvoiceReads, DepositLeftAlone.FirstReadTooLongAgo);
        if (deposit.Timestamp < now - DepositWatcher.FollowReach)
            return new DepositOutlook(need, null, withInvoiceReads, DepositLeftAlone.DatedTooFarBack);
        if (!keyWorks)
            return new DepositOutlook(need, null, false, DepositLeftAlone.NoWorkingKey);
        var reachedUntil = deposit.Timestamp + DepositWatcher.FollowReach;
        return new DepositOutlook(need, reachedUntil < followedUntil ? reachedUntil : followedUntil, withInvoiceReads, null);
    }
}
