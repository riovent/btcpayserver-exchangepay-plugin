using System.Diagnostics;
using BTCPayServer.Plugins.ExchangePay.Services;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What a page keeps of what it read at the exchanges for its payouts: one answer about an account's
/// networks and one reading of its balances, shared by every plan of the page.
/// </summary>
public sealed class PayoutReadsTests
{
    private static PayoutBalances Reading(IReadOnlyCollection<string> assets, PayoutPlanResult? failure = null) =>
        new(DateTimeOffset.UnixEpoch, new HashSet<string>(assets, StringComparer.OrdinalIgnoreCase),
            assets.ToDictionary(a => a, _ => 1m, StringComparer.OrdinalIgnoreCase),
            assets.ToDictionary(a => a, _ => 100m, StringComparer.OrdinalIgnoreCase), failure);

    [Fact]
    public async Task The_networks_of_an_account_are_read_once_and_every_asker_gets_the_answer()
    {
        var reads = new PayoutReads();
        var calls = new List<string>();
        Func<Task<string?>> Read(string account, string? answer) => () =>
        {
            lock (calls)
                calls.Add(account);
            return Task.FromResult(answer);
        };

        Assert.Null(await reads.NetworksAsync("a", Read("a", null)));
        Assert.Null(await reads.NetworksAsync("a", Read("a", "not asked")));
        Assert.Equal("Down.", await reads.NetworksAsync("b", Read("b", "Down.")));
        Assert.Equal("Down.", await reads.NetworksAsync("b", Read("b", null)));

        Assert.Equal(["a", "b"], calls);
    }

    [Fact]
    public async Task Askers_that_come_while_the_networks_are_read_wait_for_the_one_read()
    {
        var reads = new PayoutReads();
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<string?> Read()
        {
            Interlocked.Increment(ref calls);
            return answer.Task;
        }

        var askers = Enumerable.Range(0, 5).Select(_ => reads.NetworksAsync("a", Read)).ToArray();
        Assert.All(askers, a => Assert.False(a.IsCompleted));
        answer.SetResult("Late.");

        Assert.All(await Task.WhenAll(askers), a => Assert.Equal("Late.", a));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Networks_that_do_not_come_within_the_patience_count_as_not_read_and_are_not_asked_for_again()
    {
        var reads = new PayoutReads(patience: TimeSpan.FromMilliseconds(200));
        var never = new TaskCompletionSource<string?>();
        var calls = 0;
        Task<string?> Read()
        {
            calls++;
            return never.Task;
        }

        var watch = Stopwatch.StartNew();
        var first = await reads.NetworksAsync("a", Read);
        var second = await reads.NetworksAsync("a", Read);

        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(10));
        Assert.Equal(("The exchange did not answer in time.", "The exchange did not answer in time."), (first, second));
        Assert.Equal(1, calls);
        Assert.Equal(TimeSpan.FromMilliseconds(200), reads.Patience);
    }

    [Fact]
    public async Task Without_a_patience_the_networks_are_waited_for()
    {
        var reads = new PayoutReads();
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var asked = reads.NetworksAsync("a", () => answer.Task);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(asked.IsCompleted);
        answer.SetResult(null);

        Assert.Null(await asked);
        Assert.Null(reads.Patience);
    }

    [Fact]
    public async Task The_balances_of_an_account_are_read_once_for_the_assets_the_page_named()
    {
        var reads = new PayoutReads(["usdt", "USDC", "USDT"]);
        var asked = new List<string>();
        Task<PayoutBalances> Read(IReadOnlyCollection<string> assets)
        {
            asked.Add(string.Join(",", assets.Order(StringComparer.Ordinal)));
            return Task.FromResult(Reading(assets));
        }

        var (first, firstKept) = await reads.BalancesAsync("a", "USDT", Read);
        var (second, secondKept) = await reads.BalancesAsync("a", "usdc", Read);
        var (other, otherKept) = await reads.BalancesAsync("b", "USDT", Read);

        Assert.Equal((false, true, false), (firstKept, secondKept, otherKept));
        Assert.Same(first, second);
        Assert.NotSame(first, other);
        Assert.Equal(["USDC,usdt", "USDC,usdt"], asked);
    }

    [Fact]
    public async Task An_asset_the_reading_does_not_cover_has_the_account_read_again_for_all_of_them()
    {
        var reads = new PayoutReads();
        var asked = new List<string>();
        Task<PayoutBalances> Read(IReadOnlyCollection<string> assets)
        {
            asked.Add(string.Join(",", assets.Order(StringComparer.Ordinal)));
            return Task.FromResult(Reading(assets));
        }

        var (first, _) = await reads.BalancesAsync("a", "USDT", Read);
        var (second, kept) = await reads.BalancesAsync("a", "USDC", Read);
        var (third, thirdKept) = await reads.BalancesAsync("a", "USDT", Read);

        Assert.Equal(["USDT", "USDC,USDT"], asked);
        Assert.NotSame(first, second);
        Assert.False(kept);
        Assert.Same(second, third);
        Assert.True(thirdKept);
    }

    [Fact]
    public async Task A_reading_that_is_forgotten_is_taken_anew_and_another_one_is_left_alone()
    {
        var reads = new PayoutReads();
        var calls = 0;
        Task<PayoutBalances> Read(IReadOnlyCollection<string> assets)
        {
            calls++;
            return Task.FromResult(Reading(assets));
        }
        var (first, _) = await reads.BalancesAsync("a", "USDT", Read);

        // Not the reading that is held: nothing is forgotten.
        reads.Forget("a", Reading(["USDT"]));
        reads.Forget("b", first);
        Assert.Same(first, (await reads.BalancesAsync("a", "USDT", Read)).Reading);
        Assert.Equal(1, calls);

        reads.Forget("a", first);
        var (second, kept) = await reads.BalancesAsync("a", "USDT", Read);
        Assert.NotSame(first, second);
        Assert.False(kept);
        Assert.Equal(2, calls);

        // Forgetting what is gone already does nothing.
        reads.Forget("a", first);
        Assert.Same(second, (await reads.BalancesAsync("a", "USDT", Read)).Reading);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_reading_that_says_the_account_was_not_read_is_kept_like_any_other()
    {
        var reads = new PayoutReads();
        var calls = 0;
        Task<PayoutBalances> Read(IReadOnlyCollection<string> assets)
        {
            calls++;
            return Task.FromResult(Reading(assets, PayoutPlanResult.NotRead("Not read.")));
        }

        var (first, _) = await reads.BalancesAsync("a", "USDT", Read);
        var (second, kept) = await reads.BalancesAsync("a", "USDT", Read);

        Assert.Equal("Not read.", second.Failure!.Refusal);
        Assert.Same(first, second);
        Assert.True(kept);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Askers_that_come_while_the_balances_are_read_wait_for_the_one_reading()
    {
        var reads = new PayoutReads(["USDT"]);
        var answer = new TaskCompletionSource<PayoutBalances>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<PayoutBalances> Read(IReadOnlyCollection<string> assets)
        {
            Interlocked.Increment(ref calls);
            return answer.Task;
        }

        var askers = Enumerable.Range(0, 5).Select(_ => reads.BalancesAsync("a", "USDT", Read)).ToArray();
        Assert.All(askers, a => Assert.False(a.IsCompleted));
        var reading = Reading(["USDT"]);
        answer.SetResult(reading);

        var answers = await Task.WhenAll(askers);
        Assert.All(answers, a => Assert.Same(reading, a.Reading));
        // Exactly one of them took the reading; the others were handed it.
        Assert.Equal(1, answers.Count(a => !a.Kept));
        Assert.Equal(1, calls);
    }
}
