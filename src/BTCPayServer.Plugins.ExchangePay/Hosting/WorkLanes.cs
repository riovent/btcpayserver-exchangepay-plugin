using System.Collections.Concurrent;

namespace BTCPayServer.Plugins.ExchangePay.Hosting;

/// <summary>
/// Work that is done side by side, in lanes. What one lane is given is its own to do from start to end,
/// and a lane that still works takes nothing new: whoever has more for it comes back when it has ended.
/// Every lane belongs to a group. At most <c>atOnceInGroup</c> lanes of one group work at a time, the
/// others of that group wait for a place; lanes of different groups never wait for each other, so a group
/// whose work does not end holds up nobody else.
/// </summary>
/// <param name="atOnceInGroup">The most lanes of one group that work at the same time.</param>
/// <param name="onFault">
/// Told what the work of a lane threw, other than that it was stopped. Work is expected to deal with its
/// own failures; this is for the one it did not.
/// </param>
internal sealed class WorkLanes(int atOnceInGroup, Action<string, Exception>? onFault = null)
{
    private readonly ConcurrentDictionary<string, Task> _working = new(StringComparer.Ordinal);
    // One for each group there ever was: the groups are few, and a group is not forgotten.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _room = new(StringComparer.Ordinal);

    /// <summary>The lanes that were given work and have not ended it, waiting for a place or working.</summary>
    public int Working => _working.Count;

    public bool IsWorking(string lane) => _working.ContainsKey(lane);

    /// <summary>The lanes that have work at this moment.</summary>
    public IReadOnlyList<string> WorkingLanes => [.. _working.Keys];

    /// <summary>Gives a lane its work. False, and nothing is started, while the lane still has work.</summary>
    public bool TryStart(string lane, string group, Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The lane is taken before its work starts, so work that ends at once frees a lane that is held.
        if (!_working.TryAdd(lane, ended.Task))
            return false;
        _ = RunAsync(lane, group, work, ended);
        return true;
    }

    private async Task RunAsync(string lane, string group, Func<Task> work, TaskCompletionSource ended)
    {
        try
        {
            // Not on the turn of whoever starts the lanes: all of them are started before any of them works.
            await Task.Yield();
            var room = _room.GetOrAdd(group, _ => new SemaphoreSlim(atOnceInGroup, atOnceInGroup));
            await room.WaitAsync().ConfigureAwait(false);
            try
            {
                await work().ConfigureAwait(false);
            }
            finally
            {
                room.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped: the lane ends, and what was left is found again by whoever looks for work next.
        }
        catch (Exception e)
        {
            try
            {
                onFault?.Invoke(lane, e);
            }
            catch (Exception)
            {
                // A lane ends whatever happens while its failure is told.
            }
        }
        finally
        {
            _working.TryRemove(lane, out _);
            ended.SetResult();
        }
    }

    /// <summary>Ends when every lane that has work at this moment has ended it. It never fails.</summary>
    public Task WhenIdleAsync() => Task.WhenAll(_working.Values);
}
