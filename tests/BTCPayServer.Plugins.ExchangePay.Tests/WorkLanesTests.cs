using System.Collections.Concurrent;
using System.Diagnostics;
using BTCPayServer.Plugins.ExchangePay.Hosting;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// Work that is done side by side in lanes: a lane has one piece of work at a time, a group has room for a
/// set number of its lanes, groups do not wait for each other, and a lane is free again however its work
/// ended.
/// </summary>
public sealed class WorkLanesTests
{
    /// <summary>Far more than anything here takes; a test that waits this long has failed.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>Work that goes on until the test lets it end.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Ends once the work has started.</summary>
        public Task Reached => _reached.Task.WaitAsync(Patience);

        public Task WorkAsync()
        {
            _reached.TrySetResult();
            return _open.Task;
        }

        public void Open() => _open.TrySetResult();
    }

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(watch.Elapsed < Patience, $"Waited too long until {what}.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static Task IdleAsync(WorkLanes lanes) => lanes.WhenIdleAsync().WaitAsync(Patience);

    [Fact]
    public async Task A_lane_that_still_works_takes_nothing_new_and_takes_work_again_once_it_has_ended()
    {
        var lanes = new WorkLanes(4);
        var gate = new Gate();
        var later = 0;

        Assert.True(lanes.TryStart("a", "g", gate.WorkAsync));
        await gate.Reached;

        Assert.False(lanes.TryStart("a", "g", () => { Interlocked.Increment(ref later); return Task.CompletedTask; }));
        Assert.True(lanes.IsWorking("a"));
        Assert.Equal(1, lanes.Working);
        Assert.Equal("a", Assert.Single(lanes.WorkingLanes));

        gate.Open();
        await IdleAsync(lanes);
        Assert.Equal(0, later);
        Assert.False(lanes.IsWorking("a"));
        Assert.Equal(0, lanes.Working);
        Assert.Empty(lanes.WorkingLanes);

        Assert.True(lanes.TryStart("a", "g", () => { Interlocked.Increment(ref later); return Task.CompletedTask; }));
        await IdleAsync(lanes);
        Assert.Equal(1, later);
    }

    [Fact]
    public async Task Lanes_do_not_wait_for_each_other()
    {
        var lanes = new WorkLanes(4);
        var slow = new Gate();
        Assert.True(lanes.TryStart("slow", "g", slow.WorkAsync));
        await slow.Reached;

        var done = new List<string>();
        foreach (var lane in new[] { "b", "c", "d" })
        {
            Assert.True(lanes.TryStart(lane, "g", () =>
            {
                lock (done)
                    done.Add(lane);
                return Task.CompletedTask;
            }));
        }

        await UntilAsync(() => lanes.Working == 1, "the other lanes had ended");
        Assert.True(lanes.IsWorking("slow"));
        lock (done)
            Assert.Equal(["b", "c", "d"], done.Order());

        slow.Open();
        await IdleAsync(lanes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(8)]
    public async Task Never_more_lanes_of_a_group_work_at_once_than_it_has_room_for(int atOnce)
    {
        var lanes = new WorkLanes(atOnce);
        var gate = new Gate();
        var started = new ConcurrentQueue<int>();
        var working = 0;
        var most = 0;
        var given = atOnce + 3;

        for (var i = 0; i < given; i++)
        {
            var lane = i;
            Assert.True(lanes.TryStart($"lane-{lane}", "g", async () =>
            {
                var now = Interlocked.Increment(ref working);
                InterlockedMax(ref most, now);
                started.Enqueue(lane);
                await gate.WorkAsync();
                Interlocked.Decrement(ref working);
            }));
        }

        // As many as the group has room for start; the others have their work and wait for a place.
        await UntilAsync(() => started.Count == atOnce, "as many lanes worked as there is room for");
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.Equal(atOnce, started.Count);
        Assert.Equal(given, lanes.Working);

        gate.Open();
        await IdleAsync(lanes);
        Assert.Equal(Enumerable.Range(0, given), started.Order());
        Assert.Equal(atOnce, most);
        Assert.Equal(0, lanes.Working);
    }

    private static void InterlockedMax(ref int most, int now)
    {
        int seen;
        while (now > (seen = Volatile.Read(ref most)) && Interlocked.CompareExchange(ref most, now, seen) != seen)
        {
        }
    }

    [Fact]
    public async Task A_group_whose_work_does_not_end_holds_up_no_other_group()
    {
        var lanes = new WorkLanes(2);
        var stuck = new Gate();
        var reached = 0;
        for (var i = 0; i < 5; i++)
        {
            Assert.True(lanes.TryStart($"stuck-{i}", "stuck", async () =>
            {
                Interlocked.Increment(ref reached);
                await stuck.WorkAsync();
            }));
        }
        await UntilAsync(() => Volatile.Read(ref reached) == 2, "the group that does not end had filled its places");

        // Two other groups, each with more lanes than it has places for at once: all of them come to their end.
        var done = new ConcurrentQueue<string>();
        foreach (var group in new[] { "x", "y" })
        {
            for (var i = 0; i < 6; i++)
            {
                var lane = $"{group}-{i}";
                Assert.True(lanes.TryStart(lane, group, async () =>
                {
                    await Task.Yield();
                    done.Enqueue(lane);
                }));
            }
        }
        await UntilAsync(() => lanes.Working == 5, "every lane of the other groups had ended");
        Assert.Equal(12, done.Count);
        Assert.Equal(2, Volatile.Read(ref reached));
        Assert.All(Enumerable.Range(0, 5), i => Assert.True(lanes.IsWorking($"stuck-{i}")));

        stuck.Open();
        await IdleAsync(lanes);
        Assert.Equal(5, reached);
    }

    [Fact]
    public async Task The_same_lane_cannot_have_work_in_two_groups_at_once()
    {
        var lanes = new WorkLanes(2);
        var gate = new Gate();
        Assert.True(lanes.TryStart("a", "x", gate.WorkAsync));
        await gate.Reached;

        Assert.False(lanes.TryStart("a", "y", () => Task.CompletedTask));

        gate.Open();
        await IdleAsync(lanes);
    }

    [Fact]
    public async Task A_lane_that_waits_for_a_place_has_its_work_and_takes_no_other()
    {
        var lanes = new WorkLanes(1);
        var first = new Gate();
        var ran = 0;
        Assert.True(lanes.TryStart("a", "g", first.WorkAsync));
        await first.Reached;

        Assert.True(lanes.TryStart("b", "g", () => { Interlocked.Increment(ref ran); return Task.CompletedTask; }));
        Assert.False(lanes.TryStart("b", "g", () => { Interlocked.Add(ref ran, 10); return Task.CompletedTask; }));
        Assert.True(lanes.IsWorking("b"));
        Assert.Equal(2, lanes.Working);
        Assert.Equal(["a", "b"], lanes.WorkingLanes.Order());
        Assert.Equal(0, Volatile.Read(ref ran));

        first.Open();
        await IdleAsync(lanes);
        Assert.Equal(1, ran);
    }

    [Fact]
    public async Task Work_that_is_over_at_once_leaves_its_lane_free()
    {
        var lanes = new WorkLanes(2);
        var ran = 0;
        for (var i = 0; i < 200; i++)
        {
            Assert.True(lanes.TryStart("a", "g", () => { Interlocked.Increment(ref ran); return Task.CompletedTask; }));
            await IdleAsync(lanes);
            Assert.False(lanes.IsWorking("a"));
        }
        Assert.Equal(200, ran);
        Assert.Equal(0, lanes.Working);
    }

    /// <summary>What is handed over to be done later is done on the spot, before the one who handed it over goes on.</summary>
    private sealed class OnTheSpot : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    [Fact]
    public void A_lane_is_held_before_its_work_starts_so_work_that_is_over_first_leaves_it_free()
    {
        var lanes = new WorkLanes(1);
        var before = SynchronizationContext.Current;
        // The work of a lane is over before whoever gave it has gone one step further.
        SynchronizationContext.SetSynchronizationContext(new OnTheSpot());
        try
        {
            for (var i = 0; i < 3; i++)
            {
                bool? heldWhileItWorked = null;
                Assert.True(lanes.TryStart("a", "g", () =>
                {
                    heldWhileItWorked = lanes.IsWorking("a");
                    return Task.CompletedTask;
                }));

                Assert.True(heldWhileItWorked);
                Assert.False(lanes.IsWorking("a"));
                Assert.Equal(0, lanes.Working);
                Assert.Empty(lanes.WorkingLanes);
                Assert.True(lanes.WhenIdleAsync().IsCompletedSuccessfully);
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    [Fact]
    public async Task Whoever_gives_a_lane_its_work_does_not_do_it()
    {
        var lanes = new WorkLanes(2);
        using var release = new ManualResetEventSlim();
        var watch = Stopwatch.StartNew();

        // The first part of this work keeps its thread until it is released.
        Assert.True(lanes.TryStart("a", "g", () =>
        {
            release.Wait(Patience);
            return Task.CompletedTask;
        }));

        Assert.True(watch.Elapsed < Patience / 2, "Giving a lane its work waited for the work.");
        Assert.True(lanes.IsWorking("a"));
        release.Set();
        await IdleAsync(lanes);
    }

    [Fact]
    public async Task What_work_threw_is_told_once_with_its_lane_and_the_lane_is_free_again()
    {
        var faults = new ConcurrentQueue<(string Lane, string Message)>();
        var lanes = new WorkLanes(2, (lane, e) => faults.Enqueue((lane, e.Message)));

        Assert.True(lanes.TryStart("at-once", "g", () => throw new InvalidOperationException("thrown before any wait")));
        Assert.True(lanes.TryStart("later", "g", async () =>
        {
            await Task.Yield();
            throw new InvalidOperationException("thrown after a wait");
        }));
        await IdleAsync(lanes);

        Assert.Equal([("at-once", "thrown before any wait"), ("later", "thrown after a wait")], faults.Order());
        Assert.Equal(0, lanes.Working);

        var ran = 0;
        Assert.True(lanes.TryStart("at-once", "g", () => { Interlocked.Increment(ref ran); return Task.CompletedTask; }));
        Assert.True(lanes.TryStart("later", "g", () => { Interlocked.Increment(ref ran); return Task.CompletedTask; }));
        await IdleAsync(lanes);
        Assert.Equal(2, ran);
        Assert.Equal(2, faults.Count);
    }

    [Fact]
    public async Task Work_that_was_stopped_ends_its_lane_without_a_word()
    {
        var faults = new ConcurrentQueue<string>();
        var lanes = new WorkLanes(2, (lane, _) => faults.Enqueue(lane));
        using var stop = new CancellationTokenSource();

        Assert.True(lanes.TryStart("at-once", "g", () => throw new OperationCanceledException()));
        Assert.True(lanes.TryStart("waits", "g", () => Task.Delay(Timeout.Infinite, stop.Token)));
        await UntilAsync(() => !lanes.IsWorking("at-once"), "the lane whose work was stopped at once was free");
        Assert.True(lanes.IsWorking("waits"));

        stop.Cancel();
        await IdleAsync(lanes);
        Assert.Empty(faults);
        Assert.Equal(0, lanes.Working);
    }

    [Fact]
    public async Task A_lane_ends_and_gives_its_room_back_even_when_telling_its_failure_fails()
    {
        var told = 0;
        var lanes = new WorkLanes(1, (_, _) =>
        {
            Interlocked.Increment(ref told);
            throw new InvalidOperationException("the log is away");
        });

        for (var i = 0; i < 3; i++)
        {
            Assert.True(lanes.TryStart("a", "g", () => throw new InvalidOperationException("failed")));
            await IdleAsync(lanes);
            Assert.False(lanes.IsWorking("a"));
        }
        Assert.Equal(3, told);

        // The one place there is was given back each time.
        var ran = false;
        Assert.True(lanes.TryStart("b", "g", () => { ran = true; return Task.CompletedTask; }));
        await IdleAsync(lanes);
        Assert.True(ran);
    }

    [Fact]
    public async Task Room_is_given_back_by_work_that_was_stopped()
    {
        var lanes = new WorkLanes(1);
        for (var i = 0; i < 3; i++)
        {
            Assert.True(lanes.TryStart("a", "g", () => throw new OperationCanceledException()));
            await IdleAsync(lanes);
        }

        var ran = false;
        Assert.True(lanes.TryStart("b", "g", () => { ran = true; return Task.CompletedTask; }));
        await IdleAsync(lanes);
        Assert.True(ran);
    }

    [Fact]
    public async Task Waiting_until_all_is_done_ends_at_once_with_nothing_at_work_and_never_fails()
    {
        var lanes = new WorkLanes(2);
        Assert.True(lanes.WhenIdleAsync().IsCompletedSuccessfully);

        var a = new Gate();
        var b = new Gate();
        Assert.True(lanes.TryStart("a", "g", a.WorkAsync));
        Assert.True(lanes.TryStart("b", "g", async () =>
        {
            await b.WorkAsync();
            throw new InvalidOperationException("failed at the end");
        }));
        await a.Reached;
        await b.Reached;

        var idle = lanes.WhenIdleAsync();
        a.Open();
        await UntilAsync(() => !lanes.IsWorking("a"), "the first lane had ended");
        Assert.False(idle.IsCompleted);

        b.Open();
        await idle.WaitAsync(Patience);
        Assert.True(idle.IsCompletedSuccessfully);
        Assert.True(lanes.WhenIdleAsync().IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Waiting_until_all_is_done_does_not_wait_for_work_that_was_given_later()
    {
        var lanes = new WorkLanes(2);
        var first = new Gate();
        var later = new Gate();
        Assert.True(lanes.TryStart("first", "g", first.WorkAsync));
        await first.Reached;

        var idle = lanes.WhenIdleAsync();
        Assert.True(lanes.TryStart("later", "g", later.WorkAsync));
        await later.Reached;

        first.Open();
        await idle.WaitAsync(Patience);
        Assert.True(lanes.IsWorking("later"));

        later.Open();
        await IdleAsync(lanes);
    }

    [Fact]
    public async Task Many_who_give_one_lane_work_at_the_same_moment_start_one_piece_of_it()
    {
        for (var round = 0; round < 50; round++)
        {
            var lanes = new WorkLanes(4);
            var gate = new Gate();
            var ran = 0;
            using var go = new ManualResetEventSlim();
            var givers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                go.Wait(Patience);
                return lanes.TryStart("a", "g", async () =>
                {
                    Interlocked.Increment(ref ran);
                    await gate.WorkAsync();
                });
            })).ToArray();
            go.Set();
            var taken = await Task.WhenAll(givers).WaitAsync(Patience);

            Assert.Equal(1, taken.Count(t => t));
            await gate.Reached;
            gate.Open();
            await IdleAsync(lanes);
            Assert.Equal(1, ran);
        }
    }
}
