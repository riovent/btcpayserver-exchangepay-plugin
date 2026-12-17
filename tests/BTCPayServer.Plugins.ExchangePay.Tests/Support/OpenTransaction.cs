using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// A transaction that did its work and has not ended: what somebody else is in the middle of while the
/// test goes on. It holds what it took until the test commits it, or leaves it.
/// </summary>
public sealed class OpenTransaction : IAsyncDisposable
{
    private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _running = Task.CompletedTask;

    private OpenTransaction()
    {
    }

    /// <summary>Starts a transaction on a connection of its own, does the work in it and leaves it open.</summary>
    public static async Task<OpenTransaction> StartAsync(TestDatabase database, Func<ExchangePayDbContext, Task> work)
    {
        var open = new OpenTransaction();
        var worked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        open._running = Task.Run(async () =>
        {
            await using var db = database.CreateContext();
            // The contexts retry on their own, so a transaction is one unit handed to that.
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await work(db);
                worked.TrySetResult();
                await open._end.Task;
                await transaction.CommitAsync();
            });
        });
        await await Task.WhenAny(worked.Task, open._running);
        return open;
    }

    public async Task CommitAsync()
    {
        _end.TrySetResult();
        await _running;
    }

    public async ValueTask DisposeAsync()
    {
        _end.TrySetResult();
        try
        {
            await _running;
        }
        catch (Exception)
        {
            // The test already failed over what the work threw when it was started.
        }
    }
}
