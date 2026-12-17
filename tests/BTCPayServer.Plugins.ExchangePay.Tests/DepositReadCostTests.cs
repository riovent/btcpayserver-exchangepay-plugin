using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What a read of an account's history costs the database. An account that keeps receiving is read every
/// few seconds, and each read returns every deposit of about a day: what a read asks and writes for a
/// deposit that has not changed is paid that many times, around the clock.
/// </summary>
public sealed class DepositReadCostTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-read-cost";

    private sealed record World(TestHost Host, TestAccount Account, RecordingDatabase Recording, DateTimeOffset Start);

    private async Task<World> WorldAsync()
    {
        var recording = new RecordingDatabase(database);
        var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(recording));
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        var account = await host.AddAccountAsync(Store);
        return new World(host, account, recording, host.Now);
    }

    /// <summary>Invoices that were paid one after the other on the account, each by one deposit.</summary>
    private static async Task CreditAsync(World world, int from, int to, DepositState state = DepositState.Settled)
    {
        for (var i = from; i <= to; i++)
        {
            var reservation = await world.Host.ReserveAsync(Store, "inv-" + i);
            world.Host.Advance(TimeSpan.FromSeconds(15));
            world.Account.Exchange.Put(world.Host.Deposit("dep-" + i, 10m + i, state: state));
            Assert.Equal(1, await world.Host.WatchAsync());
            var deposit = await world.Host.DepositAsync("dep-" + i);
            Assert.Equal(("inv-" + i, true), (deposit.InvoiceId, deposit.PaymentId is not null));
            await world.Host.Reservations.ReleaseAsync(reservation.Id);
        }
    }

    /// <summary>One read of the whole stretch, and what it sent to the database.</summary>
    private static async Task<(ProcessSummary Summary, IReadOnlyList<SentStatement> Sent)> ReadAsync(World world)
    {
        world.Host.Advance(TimeSpan.FromSeconds(15));
        world.Recording.Clear();
        var result = await world.Host.Reader.ReadAsync(new HistoryRead(world.Account.AccountKey,
            world.Start - DepositAttributor.ClockSkew, world.Host.Now, ["USDT"]));
        return (result.Summary, world.Recording.Sent);
    }

    private static IReadOnlyCollection<DepositPayment> Payments(TestHost host) => host.Payments.Payments.Values.ToArray();

    private static IEnumerable<SentStatement> On(IReadOnlyList<SentStatement> sent, string table) =>
        sent.Where(s => s.Text.Contains($"\"{table}\"", StringComparison.Ordinal));

    /// <summary>The statements that change rows of a table.</summary>
    private static IEnumerable<SentStatement> Writes(IReadOnlyList<SentStatement> sent, string table) =>
        On(sent, table).Where(s => !s.Text.TrimStart().StartsWith("SELECT", StringComparison.Ordinal));

    private static async Task<Dictionary<string, DateTimeOffset>> LastSeenAsync(TestHost host) =>
        (await host.AllDepositsAsync()).ToDictionary(d => d.DepositId, d => d.LastSeen, StringComparer.Ordinal);

    [Fact]
    public async Task A_read_that_returns_only_finished_deposits_asks_nothing_about_their_claims()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await CreditAsync(world, 1, 12);

        var (summary, sent) = await ReadAsync(world);

        Assert.Equal((12, 0, 0, 0, 0), (summary.Records, summary.NewDeposits, summary.Attributed, summary.PaymentsAdded, summary.PaymentsUpdated));
        Assert.Empty(On(sent, "Reservations"));
        Assert.Equal(12, Payments(host).Count);
        Assert.All(Payments(host), p => Assert.Equal(RecordedPaymentStatus.Settled, p.Status));
    }

    [Fact]
    public async Task The_claims_of_the_deposits_that_changed_are_read_in_one_statement()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await CreditAsync(world, 1, 8);
        await CreditAsync(world, 9, 12, DepositState.Processing);
        Assert.Equal(4, Payments(host).Count(p => p.Status == RecordedPaymentStatus.Processing));

        // The exchange finishes three of the four in the same answer.
        foreach (var id in new[] { "dep-9", "dep-10", "dep-12" })
        {
            var deposit = await host.DepositAsync(id);
            world.Account.Exchange.Put(host.Deposit(id, deposit.Amount, state: DepositState.Settled, timestamp: deposit.Timestamp));
        }
        var (summary, sent) = await ReadAsync(world);

        Assert.Equal((12, 0, 3), (summary.Records, summary.NewDeposits, summary.PaymentsUpdated));
        var claims = Assert.Single(On(sent, "Reservations"));
        Assert.StartsWith("SELECT", claims.Text.TrimStart(), StringComparison.Ordinal);
        Assert.Equal(11, Payments(host).Count(p => p.Status == RecordedPaymentStatus.Settled));
        Assert.Equal("dep-11", Assert.Single(await host.AllDepositsAsync(), d => d.PaymentStatus == nameof(RecordedPaymentStatus.Processing)).DepositId);

        // Nothing changed since: the one that is not finished is still followed, and asks for nothing.
        (summary, sent) = await ReadAsync(world);
        Assert.Equal(0, summary.PaymentsUpdated);
        Assert.Empty(On(sent, "Reservations"));
    }

    [Fact]
    public async Task A_deposit_whose_payment_was_never_noted_gets_it_from_a_read_with_its_claim_s_address()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await CreditAsync(world, 1, 3);
        var address = (await host.AllReservationsAsync()).Single(r => r.InvoiceId == "inv-2").Address;
        await database.ExecuteAsync(
            $"UPDATE \"{ExchangePayConstants.DatabaseSchema}\".\"Deposits\" SET \"PaymentId\" = NULL, \"PaymentStatus\" = NULL WHERE \"DepositId\" = 'dep-2'");

        var (_, sent) = await ReadAsync(world);

        Assert.Single(On(sent, "Reservations"));
        var deposit = await host.DepositAsync("dep-2");
        Assert.NotNull(deposit.PaymentId);
        Assert.Equal(address, Payments(host).Single(p => p.InvoiceId == "inv-2").Destination);
    }

    // ---- What a read writes ----------------------------------------------------------------------------

    [Fact]
    public async Task A_read_writes_nothing_for_finished_deposits_the_exchange_says_nothing_new_about()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await CreditAsync(world, 1, 12);
        // A deposit nobody waited for is finished as well.
        world.Account.Exchange.Put(host.Deposit("dep-stray", 3m));
        await ReadAsync(world);
        var before = await LastSeenAsync(host);

        var (summary, sent) = await ReadAsync(world);

        Assert.Equal(13, summary.Records);
        Assert.Empty(Writes(sent, "Deposits"));
        Assert.Equal(before, await LastSeenAsync(host));
    }

    [Fact]
    public async Task The_time_a_finished_deposit_was_last_returned_is_written_once_in_a_while()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await CreditAsync(world, 1, 3);
        var before = await LastSeenAsync(host);

        // Just short of the step since the newest of them was written: nothing yet for that one.
        host.Advance(DepositService.LastSeenStep - TimeSpan.FromSeconds(16));
        await ReadAsync(world);
        Assert.Equal(before["dep-3"], (await LastSeenAsync(host))["dep-3"]);

        host.Advance(TimeSpan.FromSeconds(15));
        var (_, sent) = await ReadAsync(world);

        Assert.NotEmpty(Writes(sent, "Deposits"));
        Assert.All(await LastSeenAsync(host), seen => Assert.InRange(seen.Value, host.Now - TimeSpan.FromSeconds(31), host.Now));
        Assert.Equal(host.Now, (await LastSeenAsync(host))["dep-3"]);

        // Written, they are left alone again.
        (_, sent) = await ReadAsync(world);
        Assert.Empty(Writes(sent, "Deposits"));
    }

    [Fact]
    public async Task The_time_of_a_deposit_the_exchange_has_not_finished_is_written_by_every_read()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await CreditAsync(world, 1, 2);
        await CreditAsync(world, 3, 3, DepositState.Processing);
        world.Account.Exchange.Put(host.Deposit("dep-held", 3m, state: DepositState.Held));
        await ReadAsync(world);
        var before = await LastSeenAsync(host);

        for (var read = 0; read < 2; read++)
        {
            var (_, sent) = await ReadAsync(world);

            Assert.Single(Writes(sent, "Deposits"));
            var now = await LastSeenAsync(host);
            Assert.Equal((host.Now, host.Now), (now["dep-3"], now["dep-held"]));
            Assert.Equal((before["dep-1"], before["dep-2"]), (now["dep-1"], now["dep-2"]));
        }
    }

    [Fact]
    public async Task A_finished_deposit_the_exchange_tells_something_new_about_is_written_with_the_time_of_that_read()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await CreditAsync(world, 1, 3);
        var before = await LastSeenAsync(host);
        var deposit = await host.DepositAsync("dep-2");
        // The same state and amount; the exchange now writes the transaction's id another way.
        world.Account.Exchange.Put(host.Deposit("dep-2", deposit.Amount, timestamp: deposit.Timestamp, txId: "0xabc"));

        var (_, sent) = await ReadAsync(world);

        Assert.NotEmpty(Writes(sent, "Deposits"));
        var now = await host.DepositAsync("dep-2");
        Assert.Equal(("0xabc", host.Now), (now.TxId, now.LastSeen));
        Assert.Equal((before["dep-1"], before["dep-3"]), ((await LastSeenAsync(host))["dep-1"], (await LastSeenAsync(host))["dep-3"]));
    }

    [Fact]
    public async Task A_time_that_lies_ahead_of_the_server_s_clock_is_put_right_by_the_next_read()
    {
        var world = await WorldAsync();
        await using var host = world.Host;
        await CreditAsync(world, 1, 1);
        await database.ExecuteAsync(
            $"UPDATE \"{ExchangePayConstants.DatabaseSchema}\".\"Deposits\" SET \"LastSeen\" = \"LastSeen\" + interval '2 days' WHERE \"DepositId\" = 'dep-1'");

        await ReadAsync(world);

        Assert.Equal(host.Now, (await host.DepositAsync("dep-1")).LastSeen);
    }
}
