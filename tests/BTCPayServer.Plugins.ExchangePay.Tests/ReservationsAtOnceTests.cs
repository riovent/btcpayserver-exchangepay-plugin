using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Reservations;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>A database whose transactions start at "repeatable read" unless they ask for a level.</summary>
public sealed class RepeatableReadDatabase : TestDatabase
{
    protected override string DefaultIsolation => "repeatable read";
}

/// <summary>A database whose transactions start at "serializable" unless they ask for a level.</summary>
public sealed class SerializableDatabase : TestDatabase
{
    protected override string DefaultIsolation => "serializable";
}

/// <summary>
/// Many payers pick at the same moment, served by several server processes on one database. No two of them
/// may end up holding claims that a single deposit could belong to: not in either mode, not when two stores
/// share an exchange account with different settings, and not on a database server whose administrator made
/// transactions stricter than PostgreSQL's default (the reservation must not depend on that default).
/// </summary>
public abstract class ReservationsAtOnceTests<TDatabase>(TDatabase database, string expectedDefault) where TDatabase : TestDatabase
{
    private static readonly string[] Networks = ["tron", "ethereum", "bsc"];

    private async Task<TestHost> HostAsync()
    {
        // The test is only worth its name when the sessions really start at the level the class is about.
        Assert.Equal(expectedDefault, await database.ScalarAsync<string>("SHOW default_transaction_isolation"));
        return await TestHost.CreateAsync(database);
    }

    private static void AssertNoOverlap(IReadOnlyList<ReservationData> rows)
    {
        var active = rows.Where(r => r.Active).ToArray();
        for (var i = 0; i < active.Length; i++)
        {
            for (var j = i + 1; j < active.Length; j++)
            {
                Assert.False(active[i].ToClaim().Overlaps(active[j].ToClaim()),
                    $"Invoices {active[i].InvoiceId} and {active[j].InvoiceId} both hold {active[i].LockKey} / {active[j].LockKey}");
            }
        }
    }

    /// <summary>Starts every request at the same moment, each on one of the given server processes.</summary>
    private static async Task<ReserveResult[]> RunTogetherAsync(TestHost[] processes, IReadOnlyList<ReserveRequest> requests)
    {
        using var start = new ManualResetEventSlim(false);
        var tasks = requests.Select((request, i) => Task.Run(async () =>
        {
            start.Wait();
            return await processes[i % processes.Length].Reservations.ReserveAsync(request);
        })).ToArray();
        start.Set();
        return await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task Two_payers_at_the_same_moment_never_get_the_same_account()
    {
        await using var host = await HostAsync();
        var first = await host.AddAccountAsync("store-a");
        var second = await host.AddAccountAsync("store-a");
        TestHost[] processes = [host, host.Fork()];

        // Many rounds: the two requests have to meet at the same instant at least a few times.
        for (var round = 0; round < 15; round++)
        {
            var results = await RunTogetherAsync(processes,
                [host.Request("store-a", $"inv-{round}-a"), host.Request("store-a", $"inv-{round}-b")]);

            Assert.All(results, r => Assert.Equal(ReserveOutcome.Reserved, r.Outcome));
            Assert.NotEqual(results[0].Reservation!.AccountId, results[1].Reservation!.AccountId);
            Assert.Equal(new[] { first.Id, second.Id }.Order(), results.Select(r => r.Reservation!.AccountId).Order());
            AssertNoOverlap(await host.AllReservationsAsync());
            foreach (var result in results)
                await host.Reservations.ReleaseAsync(result.Reservation!.Id);
        }
    }

    [Fact]
    public async Task Two_payers_at_the_same_moment_on_the_only_account_leave_one_of_them_with_the_busy_answer()
    {
        await using var host = await HostAsync();
        var only = await host.AddAccountAsync("store-a");
        TestHost[] processes = [host, host.Fork()];

        for (var round = 0; round < 15; round++)
        {
            var results = await RunTogetherAsync(processes,
                [host.Request("store-a", $"inv-{round}-a"), host.Request("store-a", $"inv-{round}-b")]);

            var winner = Assert.Single(results, r => r.Outcome == ReserveOutcome.Reserved);
            Assert.Equal(only.Id, winner.Reservation!.AccountId);
            Assert.Equal(ReserveOutcome.Busy, Assert.Single(results, r => !r.Ok).Outcome);
            Assert.Single(await host.AllReservationsAsync(), r => r.Active);
            await host.Reservations.ReleaseAsync(winner.Reservation!.Id);
        }
    }

    [Fact]
    public async Task Many_payers_at_once_each_get_an_account_of_their_own()
    {
        await using var host = await HostAsync();
        var accounts = new List<TestAccount>();
        for (var i = 0; i < 4; i++)
            accounts.Add(await host.AddAccountAsync("store-a"));
        TestHost[] processes = [host, host.Fork(), host.Fork()];
        var requests = Enumerable.Range(1, 24).Select(i => host.Request("store-a", "inv-" + i)).ToArray();

        var results = await RunTogetherAsync(processes, requests);

        Assert.Equal(4, results.Count(r => r.Outcome == ReserveOutcome.Reserved));
        Assert.Equal(20, results.Count(r => r.Outcome == ReserveOutcome.Busy));
        var rows = await host.AllReservationsAsync();
        Assert.Equal(accounts.Select(a => a.Id).Order(), rows.Select(r => r.AccountId).Order());
        Assert.Equal(4, rows.Select(r => r.InvoiceId).Distinct().Count());
        Assert.All(rows, r => Assert.NotNull(r.Address));
        AssertNoOverlap(rows);
    }

    [Fact]
    public async Task Many_payers_of_the_same_price_at_once_are_each_asked_for_an_amount_of_their_own()
    {
        await using var host = await HostAsync();
        await host.SaveSettingsAsync("store-a", s => s.Mode = MatchMode.ExactAmount);
        await host.AddAccountAsync("store-a");
        TestHost[] processes = [host, host.Fork(), host.Fork()];
        var requests = Enumerable.Range(1, 24).Select(i => host.Request("store-a", "inv-" + i, amount: 25m)).ToArray();

        var results = await RunTogetherAsync(processes, requests);

        Assert.All(results, r => Assert.Equal(ReserveOutcome.Reserved, r.Outcome));
        var rows = await host.AllReservationsAsync();
        Assert.Equal(24, rows.Count);
        Assert.Equal(24, rows.Select(r => r.ExpectedAmount).Distinct().Count());
        Assert.Equal(24, results.Select(r => r.Reservation!.ExpectedAmount).Distinct().Count());
        // Nobody is asked for more than needed: the twenty-four smallest amounts, each once.
        Assert.Equal(23, rows.Max(r => r.AmountSlot));
        AssertNoOverlap(rows);
    }

    [Fact]
    public async Task More_payers_of_the_same_price_than_the_account_has_amounts_leave_the_rest_with_the_busy_answer()
    {
        await using var host = await HostAsync();
        await host.SaveSettingsAsync("store-a", s =>
        {
            s.Mode = MatchMode.ExactAmount;
            s.MaxAmountSlots = 5;
        });
        await host.AddAccountAsync("store-a");
        TestHost[] processes = [host, host.Fork(), host.Fork()];
        var requests = Enumerable.Range(1, 18).Select(i => host.Request("store-a", "inv-" + i, amount: 25m)).ToArray();

        var results = await RunTogetherAsync(processes, requests);

        Assert.Equal(5, results.Count(r => r.Outcome == ReserveOutcome.Reserved));
        Assert.Equal(13, results.Count(r => r.Outcome == ReserveOutcome.Busy));
        var rows = await host.AllReservationsAsync();
        Assert.Equal(5, rows.Select(r => r.ExpectedAmount).Distinct().Count());
        AssertNoOverlap(rows);
    }

    [Fact]
    public async Task Two_stores_that_share_an_account_in_different_modes_never_both_hold_it()
    {
        await using var host = await HostAsync();
        await host.SaveSettingsAsync("store-exact", s => s.Mode = MatchMode.ExactAmount);
        await host.AddAccountAsync("store-reserved", uid: "shared");
        await host.AddAccountAsync("store-exact", uid: "shared");
        TestHost[] processes = [host, host.Fork(), host.Fork()];

        for (var round = 0; round < 6; round++)
        {
            var requests = Enumerable.Range(1, 20)
                .Select(i => i % 2 == 0
                    ? host.Request("store-reserved", $"inv-{round}-{i}")
                    : host.Request("store-exact", $"inv-{round}-{i}", amount: 10m))
                .ToArray();

            var results = await RunTogetherAsync(processes, requests);

            var rows = (await host.AllReservationsAsync()).Where(r => r.Active).ToList();
            AssertNoOverlap(rows);
            Assert.NotEmpty(rows);
            Assert.Equal(rows.Count, results.Count(r => r.Outcome == ReserveOutcome.Reserved));
            Assert.All(results.Where(r => !r.Ok), r => Assert.Equal(ReserveOutcome.Busy, r.Outcome));
            if (rows.Any(r => r.ClaimAmount is null))
            {
                // The store that sets the whole account aside got it: then nobody else holds anything on it.
                Assert.Equal("store-reserved", Assert.Single(rows).StoreId);
            }
            else
            {
                // The store that tells payments apart by their amount got it: every invoice has its own amount.
                Assert.All(rows, r => Assert.Equal("store-exact", r.StoreId));
                Assert.Equal(rows.Count, rows.Select(r => r.ClaimAmount).Distinct().Count());
            }
            foreach (var row in rows)
                await host.Reservations.ReleaseAsync(row.Id);
        }
    }

    [Fact]
    public async Task Two_stores_that_share_an_account_under_different_locks_never_both_hold_it()
    {
        await using var host = await HostAsync();
        await host.SaveSettingsAsync("store-network", s => s.LockScope = LockScope.Network);
        Action<FakeExchange> offers = e => e.Offer("USDT", "tron").Offer("USDT", "ethereum").Offer("USDT", "bsc");
        await host.AddAccountAsync("store-asset", uid: "shared", configure: offers);
        await host.AddAccountAsync("store-network", uid: "shared", configure: offers);
        TestHost[] processes = [host, host.Fork(), host.Fork()];

        for (var round = 0; round < 6; round++)
        {
            var requests = Enumerable.Range(1, 20)
                .Select(i => host.Request(i % 2 == 0 ? "store-asset" : "store-network", $"inv-{round}-{i}", networkId: Networks[i % 3]))
                .ToArray();

            var results = await RunTogetherAsync(processes, requests);

            var rows = (await host.AllReservationsAsync()).Where(r => r.Active).ToList();
            AssertNoOverlap(rows);
            Assert.NotEmpty(rows);
            Assert.Equal(rows.Count, results.Count(r => r.Outcome == ReserveOutcome.Reserved));
            Assert.All(results.Where(r => !r.Ok), r => Assert.Equal(ReserveOutcome.Busy, r.Outcome));
            if (rows.Any(r => r.ClaimNetworkId is null))
            {
                // The store that holds the asset on every network got it: then nobody holds a single network.
                Assert.Equal("store-asset", Assert.Single(rows).StoreId);
            }
            else
            {
                // At most one invoice per network.
                Assert.All(rows, r => Assert.Equal("store-network", r.StoreId));
                Assert.Equal(rows.Count, rows.Select(r => r.ClaimNetworkId).Distinct().Count());
            }
            foreach (var row in rows)
                await host.Reservations.ReleaseAsync(row.Id);
        }
    }
}

public sealed class ReservationsAtOnceReadCommittedTests(TestDatabase database)
    : ReservationsAtOnceTests<TestDatabase>(database, "read committed"), IClassFixture<TestDatabase>;

public sealed class ReservationsAtOnceRepeatableReadTests(RepeatableReadDatabase database)
    : ReservationsAtOnceTests<RepeatableReadDatabase>(database, "repeatable read"), IClassFixture<RepeatableReadDatabase>;

public sealed class ReservationsAtOnceSerializableTests(SerializableDatabase database)
    : ReservationsAtOnceTests<SerializableDatabase>(database, "serializable"), IClassFixture<SerializableDatabase>;
