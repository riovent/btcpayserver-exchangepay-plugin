namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// The turn at an exchange account for whatever decides about one of its deposits or writes a deposit's
/// payment: one at a time per account. A write from what is stored (a person's decision, a payment that
/// is made up for) then never works on a row that a read of the account is changing at that moment, and
/// never overtakes what that read has just learnt from the exchange.
/// </summary>
/// <remarks>
/// One object for the whole server process. What takes deposits in (<see cref="DepositService"/>) and
/// what carries out a person's decision (<see cref="DepositDecisions"/>) wait for each other only because
/// both are handed the same one.
/// </remarks>
public sealed class DepositLocks
{
    private readonly KeyedLock _accounts = new();

    /// <summary>Waits for the turn at the account. Disposing what is returned gives the turn back.</summary>
    /// <param name="accountKey">The exchange account, whichever store connected it.</param>
    public Task<IDisposable> AcquireAsync(string accountKey, CancellationToken cancellationToken = default) =>
        _accounts.AcquireAsync(accountKey, cancellationToken);
}
