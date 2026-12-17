using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// What the server notes on an exchange account while it works with it: that a read of its history went
/// through, that a call to the exchange failed and why, that an invoice was given the account. Each is
/// one statement on the account's row and loads nothing, so the readers, which note something with every
/// read, need nothing else of the accounts.
/// </summary>
public sealed class AccountMarks(IDbContextFactory<ExchangePayDbContext> dbFactory, TimeProvider time)
{
    /// <summary>
    /// A call to the exchange failed. A key the exchange refused is noted as such, and stays so until the
    /// account is saved again: a read that goes through later does not take it back.
    /// </summary>
    internal async Task MarkErrorAsync(string accountId, string error, bool authenticationFailed, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (authenticationFailed)
            await db.Accounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.LastError, error)
                .SetProperty(a => a.LastErrorAt, now)
                .SetProperty(a => a.AuthFailedAt, now), cancellationToken);
        else
            await db.Accounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.LastError, error)
                .SetProperty(a => a.LastErrorAt, now), cancellationToken);
    }

    /// <summary>
    /// A read of the history went through, for every account of this server that uses the exchange account.
    /// It clears the last error, except on an account whose key was refused.
    /// </summary>
    internal async Task MarkReadAsync(string accountKey, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Accounts.Where(a => a.AccountKey == accountKey && a.AuthFailedAt == null).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.LastReadAt, at)
            .SetProperty(a => a.LastError, (string?)null)
            .SetProperty(a => a.LastErrorAt, (DateTimeOffset?)null), cancellationToken);
    }

    /// <summary>An invoice was given the account.</summary>
    internal async Task MarkUsedAsync(string accountId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Accounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(s => s.SetProperty(a => a.LastUsedAt, at), cancellationToken);
    }
}
