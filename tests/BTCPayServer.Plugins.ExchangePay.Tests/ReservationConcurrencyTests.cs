using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Reservations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// Many checkouts at once, served by several server processes on one database. Whatever the timing, two
/// active reservations must never be able to claim the same deposit.
/// </summary>
public sealed class ReservationConcurrencyTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";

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
        Assert.Equal(active.Length, active.Select(r => r.LockKey).Distinct(StringComparer.Ordinal).Count());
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
    public async Task Many_invoices_at_once_get_each_account_exactly_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var accounts = new List<TestAccount>();
        for (var i = 0; i < 5; i++)
            accounts.Add(await host.AddAccountAsync(Store));
        TestHost[] processes = [host, host.Fork(), host.Fork()];
        var requests = Enumerable.Range(1, 40).Select(i => host.Request(Store, "inv-" + i)).ToArray();

        var results = await RunTogetherAsync(processes, requests);

        Assert.Equal(5, results.Count(r => r.Outcome == ReserveOutcome.Reserved));
        Assert.Equal(35, results.Count(r => r.Outcome == ReserveOutcome.Busy));
        var rows = await host.AllReservationsAsync();
        Assert.Equal(5, rows.Count);
        Assert.All(rows, r => Assert.NotNull(r.Address));
        Assert.Equal(accounts.Select(a => a.Id).Order(), rows.Select(r => r.AccountId).Order());
        Assert.Equal(5, rows.Select(r => r.InvoiceId).Distinct().Count());
        AssertNoOverlap(rows);
    }

    [Fact]
    public async Task Many_invoices_at_once_under_the_network_lock_get_each_network_exactly_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.LockScope = LockScope.Network);
        for (var i = 0; i < 2; i++)
            await host.AddAccountAsync(Store, configure: e => e.Offer("USDT", "tron").Offer("USDT", "ethereum").Offer("USDT", "bsc"));
        TestHost[] processes = [host, host.Fork(), host.Fork()];
        string[] networks = ["tron", "ethereum", "bsc"];
        var requests = Enumerable.Range(1, 36).Select(i => host.Request(Store, "inv-" + i, networkId: networks[i % 3])).ToArray();

        var results = await RunTogetherAsync(processes, requests);

        // Two accounts, three networks each.
        Assert.Equal(6, results.Count(r => r.Outcome == ReserveOutcome.Reserved));
        var rows = await host.AllReservationsAsync();
        Assert.Equal(6, rows.Count);
        Assert.All(networks, n => Assert.Equal(2, rows.Count(r => r.ClaimNetworkId == n)));
        AssertNoOverlap(rows);
    }

    [Fact]
    public async Task Many_invoices_of_the_same_amount_at_once_are_all_asked_for_different_amounts()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s => s.Mode = MatchMode.ExactAmount);
        await host.AddAccountAsync(Store);
        await host.AddAccountAsync(Store);
        TestHost[] processes = [host, host.Fork(), host.Fork()];
        var requests = Enumerable.Range(1, 30).Select(i => host.Request(Store, "inv-" + i, amount: 10m)).ToArray();

        var results = await RunTogetherAsync(processes, requests);

        Assert.All(results, r => Assert.Equal(ReserveOutcome.Reserved, r.Outcome));
        var rows = await host.AllReservationsAsync();
        Assert.Equal(30, rows.Count);
        Assert.Equal(30, rows.Select(r => (r.AccountKey, r.ClaimAmount)).Distinct().Count());
        // Fifteen amounts per account are enough for thirty invoices: nobody is asked for more than needed.
        Assert.Equal(14, rows.Max(r => r.AmountSlot));
        AssertNoOverlap(rows);
    }

    [Fact]
    public async Task The_same_request_sent_many_times_at_once_gives_one_reservation()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        await host.AddAccountAsync(Store);
        TestHost[] processes = [host, host.Fork(), host.Fork()];
        var request = host.Request(Store, "inv-1");

        var results = await RunTogetherAsync(processes, Enumerable.Repeat(request, 24).ToArray());

        var rows = await host.AllReservationsAsync();
        var row = Assert.Single(rows);
        Assert.True(row.Active);
        Assert.Contains(results, r => r.Outcome == ReserveOutcome.Reserved);
        // Whoever got an answer got the one reservation; a request that came while another server process
        // was still completing it was told to try again.
        Assert.All(results.Where(r => r.Ok), r => Assert.Equal(row.Id, r.Reservation!.Id));
        Assert.All(results.Where(r => !r.Ok), r => Assert.Equal(ReserveOutcome.Busy, r.Outcome));
        Assert.Equal(1, results.Count(r => r.Outcome == ReserveOutcome.Reserved));

        var afterwards = await processes[2].Reservations.ReserveAsync(request);
        Assert.Equal(ReserveOutcome.Existing, afterwards.Outcome);
        Assert.Equal(row.Id, afterwards.Reservation!.Id);
    }

    [Fact]
    public async Task One_invoice_asking_for_many_networks_at_once_stays_inside_its_limit()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.SaveSettingsAsync(Store, s =>
        {
            s.LockScope = LockScope.Network;
            s.MaxReservationsPerInvoice = 2;
        });
        string[] networks = ["tron", "ethereum", "bsc", "arbitrum", "optimism", "base", "polygon", "solana"];
        await host.AddAccountAsync(Store, configure: e =>
        {
            foreach (var network in networks)
                e.Offer("USDT", network);
        });
        TestHost[] processes = [host, host.Fork(), host.Fork()];
        host.OpenInvoice(Store, "inv-1");
        var requests = Enumerable.Range(0, 24).Select(i => host.Request(Store, "inv-1", networkId: networks[i % networks.Length])).ToArray();

        var results = await RunTogetherAsync(processes, requests);

        var rows = await host.AllReservationsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(2, results.Count(r => r.Outcome == ReserveOutcome.Reserved));
        Assert.Contains(results, r => r.Outcome == ReserveOutcome.LimitReached);
        AssertNoOverlap(rows);
    }

    [Fact]
    public async Task Two_stores_sharing_an_exchange_account_never_both_get_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync("store-1", uid: "shared");
        await host.AddAccountAsync("store-2", uid: "shared");
        TestHost[] processes = [host, host.Fork()];
        var requests = Enumerable.Range(1, 20)
            .Select(i => host.Request(i % 2 == 0 ? "store-1" : "store-2", "inv-" + i)).ToArray();

        var results = await RunTogetherAsync(processes, requests);

        Assert.Equal(1, results.Count(r => r.Outcome == ReserveOutcome.Reserved));
        Assert.Single(await host.AllReservationsAsync());
    }

    [Fact]
    public async Task Reserving_and_releasing_in_a_loop_never_leaves_two_holders()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        await host.AddAccountAsync(Store);
        TestHost[] processes = [host, host.Fork()];

        var workers = Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            var process = processes[worker % processes.Length];
            for (var round = 0; round < 6; round++)
            {
                var result = await process.Reservations.ReserveAsync(host.Request(Store, $"inv-{worker}-{round}"));
                if (!result.Ok)
                    continue;
                AssertNoOverlap(await host.AllReservationsAsync());
                await process.Reservations.ReleaseAsync(result.Reservation!.Id);
            }
        })).ToArray();
        await Task.WhenAll(workers);

        var rows = await host.AllReservationsAsync();
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.False(r.Active));
        Assert.All(rows, r => Assert.NotNull(r.ReleasedAt));
    }

    [Fact]
    public async Task The_database_itself_refuses_a_second_active_reservation_with_the_same_claim()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var held = await host.ReserveAsync(Store, "inv-1");

        await using var db = database.CreateContext();
        db.Reservations.Add(Copy(held, "rogue-active", active: true));
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        db.ChangeTracker.Clear();

        // Released reservations are history: any number of them may share a claim.
        db.Reservations.Add(Copy(held, "old-1", active: false));
        db.Reservations.Add(Copy(held, "old-2", active: false));
        await db.SaveChangesAsync();

        // Making a released reservation active again while someone else holds the claim is refused too.
        var reactivate = await Assert.ThrowsAnyAsync<Exception>(() =>
            db.Reservations.Where(r => r.Id == "old-1").ExecuteUpdateAsync(s => s.SetProperty(r => r.Active, true)));
        var postgres = reactivate as PostgresException ?? Assert.IsType<PostgresException>(reactivate.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
    }

    [Fact]
    public async Task A_claim_written_by_someone_else_is_respected()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync(Store);
        var template = await host.ReserveAsync(Store, "inv-1");
        await host.Reservations.ReleaseAsync(template.Id);
        await using (var db = database.CreateContext())
        {
            // A claim this process did not take itself: the database is what counts, not what a process remembers.
            db.Reservations.Add(Copy(template, "foreign", active: true));
            await db.SaveChangesAsync();
        }

        var result = await host.Reservations.ReserveAsync(host.Request(Store, "inv-2"));

        Assert.Equal(ReserveOutcome.Busy, result.Outcome);
        Assert.Equal(2, (await host.AllReservationsAsync()).Count);
    }

    private static ReservationData Copy(ReservationData source, string id, bool active) => new()
    {
        Id = id,
        StoreId = source.StoreId,
        InvoiceId = "invoice-of-" + id,
        PaymentMethodId = source.PaymentMethodId,
        AccountId = source.AccountId,
        AccountKey = source.AccountKey,
        Asset = source.Asset,
        NetworkId = source.NetworkId,
        Chain = source.Chain,
        Address = source.Address,
        Mode = source.Mode,
        Scope = source.Scope,
        ClaimNetworkId = source.ClaimNetworkId,
        ClaimAmount = source.ClaimAmount,
        BucketKey = source.BucketKey,
        LockKey = source.LockKey,
        Active = active,
        ReleasedAt = active ? null : source.CreatedAt,
        From = source.From,
        ReleaseAt = source.ReleaseAt,
        LateUntil = source.LateUntil,
        CreatedAt = source.CreatedAt
    };
}
