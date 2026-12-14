using System.Data.Common;
using System.Diagnostics;
using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>Another server process kept the turn at an exchange account's deposits for too long to wait for.</summary>
public sealed class AccountBusyException() : Exception("Another server process is still at work on the deposits of this exchange account.");

/// <summary>
/// The turn of one server process at an exchange account's deposits. While a process holds it, no other
/// process asks the exchange about the account or acts on what it was told.
///
/// Inside one process the reader's own lock does that. Two processes on one database (a restart that
/// overlaps, a server started twice) do not see each other's locks, and without a turn one of them could
/// be told that a deposit is settled, the other a moment later that the exchange took it back, and the
/// older answer be acted on last: the payment of a rejected deposit would count, with nothing left to
/// correct it once the invoice is no longer watched.
///
/// The turn is an advisory lock of PostgreSQL that lasts as long as a transaction on a connection of its
/// own, so the database gives it up by itself when the process or the connection is gone. Nothing is
/// written in that transaction.
/// </summary>
internal sealed class AccountTurn : IAsyncDisposable
{
    /// <summary>How often a process that waits for its turn asks again.</summary>
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);

    private readonly ExchangePayDbContext _db;
    private readonly DbConnection _connection;
    private readonly DbTransaction _transaction;

    private AccountTurn(ExchangePayDbContext db, DbConnection connection, DbTransaction transaction)
    {
        _db = db;
        _connection = connection;
        _transaction = transaction;
    }

    /// <summary>Waits for the turn at an account, on the connection of <paramref name="db"/>, which it keeps open until disposed.</summary>
    /// <param name="limit">How long to wait for another process. After that an <see cref="AccountBusyException"/> says who is in the way.</param>
    public static async Task<AccountTurn> TakeAsync(ExchangePayDbContext db, string accountKey, TimeSpan limit, CancellationToken cancellationToken)
    {
        var id = ReservationService.LockId("deposits|" + accountKey);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = db.Database.GetDbConnection();
        DbTransaction? transaction = null;
        try
        {
            // The connection's own transaction, not one of the context: nothing the context does is part of it.
            transaction = await connection.BeginTransactionAsync(cancellationToken);
            var waited = Stopwatch.StartNew();
            while (true)
            {
                await using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = "SELECT pg_try_advisory_xact_lock(@id)";
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = "id";
                    parameter.Value = id;
                    command.Parameters.Add(parameter);
                    if (await command.ExecuteScalarAsync(cancellationToken) is true)
                        return new AccountTurn(db, connection, transaction);
                }
                if (waited.Elapsed >= limit)
                    throw new AccountBusyException();
                await Task.Delay(Poll, cancellationToken);
            }
        }
        catch
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
            await db.Database.CloseConnectionAsync();
            throw;
        }
    }

    /// <summary>
    /// Throws when the turn is lost. It lasts as long as its transaction, and that ends with the
    /// connection: one answer from it shows both are still there.
    /// </summary>
    public async Task EnsureHeldAsync(CancellationToken cancellationToken)
    {
        await using var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = "SELECT 1";
        await command.ExecuteScalarAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            // The connection is gone, and the turn with it.
        }
        await _transaction.DisposeAsync();
        await _db.Database.CloseConnectionAsync();
    }
}
