using BTCPayServer.Plugins.ExchangePay.Services;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The switch that says the plugin's data is being removed, and the count of the work that is in the
/// middle of something: what the removal waits for before the tables go.
/// </summary>
public sealed class RemovalStateTests
{
    [Fact]
    public void Work_gets_a_turn_until_the_removal_begins_and_none_after()
    {
        var state = new RemovalState();
        Assert.False(state.Begun);
        using (var turn = state.Enter())
        {
            Assert.NotNull(turn);
            Assert.Equal(1, state.AtWork);
            using var second = state.Enter();
            Assert.NotNull(second);
            Assert.Equal(2, state.AtWork);
        }
        Assert.Equal(0, state.AtWork);

        state.Begin();

        Assert.True(state.Begun);
        Assert.Null(state.Enter());
        // The try that was refused is not counted as work under way.
        Assert.Equal(0, state.AtWork);
    }

    [Fact]
    public void The_removal_never_goes_back_to_not_begun()
    {
        var state = new RemovalState();
        state.Begin();
        state.Begin();
        Assert.True(state.Begun);
        Assert.Null(state.Enter());
    }

    [Fact]
    public void A_turn_given_back_twice_is_counted_once()
    {
        var state = new RemovalState();
        var first = state.Enter()!;
        var second = state.Enter()!;

        first.Dispose();
        first.Dispose();

        Assert.Equal(1, state.AtWork);
        second.Dispose();
        Assert.Equal(0, state.AtWork);
    }

    [Fact]
    public async Task Work_that_began_before_the_removal_keeps_its_turn_and_the_removal_waits_for_it()
    {
        var state = new RemovalState();
        var turn = state.Enter()!;
        state.Begin();

        // Nobody new comes in beside the work that is still under way.
        Assert.Null(state.Enter());
        Assert.Equal(1, state.AtWork);
        // Not for longer than it is told to.
        Assert.False(await state.WaitUntilIdleAsync(TimeSpan.FromMilliseconds(150)));
        Assert.Equal(1, state.AtWork);

        var waiting = state.WaitUntilIdleAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(120);
        Assert.False(waiting.IsCompleted);
        turn.Dispose();
        Assert.True(await waiting);
    }

    [Fact]
    public async Task With_nobody_at_work_the_removal_does_not_wait_at_all()
    {
        var state = new RemovalState();
        state.Begin();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(await state.WaitUntilIdleAsync(TimeSpan.FromSeconds(30)));
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void However_work_and_the_removal_race_work_with_a_turn_is_in_the_count_the_removal_reads()
    {
        // One thread asks for a turn while another begins the removal and then counts who is at work. A
        // turn that was handed out and missed by that count would let the tables go under work that
        // still reads them.
        for (var round = 0; round < 3000; round++)
        {
            var state = new RemovalState();
            using var start = new Barrier(2);
            using var entered = new ManualResetEventSlim();
            using var counted = new ManualResetEventSlim();
            IDisposable? turn = null;
            var seen = -1;
            var worker = new Thread(() =>
            {
                start.SignalAndWait();
                turn = state.Enter();
                entered.Set();
                // Kept until the removal has counted.
                counted.Wait();
                turn?.Dispose();
            });
            var remover = new Thread(() =>
            {
                start.SignalAndWait();
                state.Begin();
                seen = state.AtWork;
            });
            worker.Start();
            remover.Start();
            remover.Join();
            entered.Wait();

            if (turn is not null)
                Assert.True(seen >= 1, $"Round {round}: a turn was handed out and the removal counted nobody at work.");

            counted.Set();
            worker.Join();
            Assert.Equal(0, state.AtWork);
        }
    }
}
