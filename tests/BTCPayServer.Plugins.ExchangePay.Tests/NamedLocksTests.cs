using System.Security.Cryptography;
using System.Text;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The locks no row stands for: every name has a number of its own, 64 bits of its SHA-256, and a name
/// one transaction holds is given to no other until that transaction ends.
/// </summary>
public sealed class NamedLocksTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    [Fact]
    public void The_names_of_every_kind_of_lock_have_numbers_of_their_own()
    {
        string[] names =
        [
            "invoice|x", "bucket|x", "deposit|binance|x", "deposits|x", "hourly",
            PayoutWithdrawals.PayoutLock("x"), SettlementDecisions.IdLock("x"), SettlementPlanner.PlanLock("x"), AccountService.RoleLock("x"),
            PayoutWithdrawals.PayoutLock("y"), SettlementDecisions.IdLock("y"), SettlementPlanner.PlanLock("y"), AccountService.RoleLock("y")
        ];

        Assert.Equal(names.Length, names.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(names.Length, names.Select(NamedLocks.Id).Distinct().Count());
    }

    [Theory]
    [InlineData("invoice|inv-1")]
    [InlineData("bucket|binance|USDT|tron|25.00")]
    [InlineData("deposit|okx|dep-1")]
    public void A_name_keeps_the_number_it_had_before_all_locks_came_to_one_place(string name)
    {
        // An update must not change the number of a lock that guards a reservation or a deposit: for the
        // moment two versions of the plugin's code run on one database, they have to mean the same lock.
        var expected = BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes("exchangepay|" + name)), 0);

        Assert.Equal(expected, NamedLocks.Id(name));
    }

    [Fact]
    public async Task A_name_one_transaction_holds_is_given_to_no_other_until_that_transaction_ends()
    {
        var again = false;
        await using var holding = await OpenTransaction.StartAsync(database, async db =>
        {
            await NamedLocks.TakeAsync(db, "test|held", CancellationToken.None);
            // The one who holds a name is given it again.
            again = await NamedLocks.TryTakeAsync(db, "test|held", CancellationToken.None);
        });
        Assert.True(again);

        var (held, free) = (true, false);
        await (await OpenTransaction.StartAsync(database, async db =>
        {
            held = await NamedLocks.TryTakeAsync(db, "test|held", CancellationToken.None);
            // Another name is another lock.
            free = await NamedLocks.TryTakeAsync(db, "test|free", CancellationToken.None);
        })).CommitAsync();
        Assert.False(held);
        Assert.True(free);

        // Whoever waits for the name gets it when the holder's transaction ends, and not before.
        var waiting = OpenTransaction.StartAsync(database, db => NamedLocks.TakeAsync(db, "test|held", CancellationToken.None));
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        await holding.CommitAsync();
        await (await waiting).CommitAsync();
    }
}
