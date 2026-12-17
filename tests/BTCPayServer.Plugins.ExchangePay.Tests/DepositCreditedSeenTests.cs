using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// Since when a deposit is known as credited: the time a read writes on a deposit the exchange has put
/// into the account's balance, and what is counted from it. A balance read after that time holds the
/// deposit; a balance read before it may not.
/// </summary>
public sealed class DepositCreditedSeenTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-credited";
    private const string S = ExchangePayConstants.DatabaseSchema;

    private sealed record World(TestHost Host, TestAccount Account);

    private async Task<World> WorldAsync(Action<IServiceCollection>? configure = null)
    {
        var host = await TestHost.CreateAsync(database, configure: configure);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        return new World(host, await host.AddAccountAsync(Store));
    }

    private static Task ReadAsync(World world) =>
        world.Host.Reader.ReadAsync(new HistoryRead(world.Account.AccountKey, world.Host.Now.AddHours(-1), world.Host.Now.AddMinutes(1), ["USDT"]));

    private async Task<DateTimeOffset> DbNowAsync() =>
        new(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    private static async Task<DateTimeOffset?> SeenAsync(World world, string id) => (await world.Host.DepositAsync(id)).CreditedSeenAt;

    private async Task<decimal> SinceAsync(World world, DateTimeOffset since, string asset = "USDT")
    {
        await using var db = database.CreateContext();
        return await CreditedSince.StoredAsync(db, world.Account.AccountKey, asset, since);
    }

    // ---- The time a read writes ---------------------------------------------------------------------

    [Fact]
    public async Task A_deposit_first_read_as_credited_gets_the_databases_time_taken_after_the_exchange_answered()
    {
        var world = await WorldAsync();
        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m));
        DateTimeOffset? asked = null;
        world.Account.Exchange.BeforeRead = async (_, _) => asked = await DbNowAsync();

        await ReadAsync(world);

        var after = await DbNowAsync();
        var seen = await SeenAsync(world, "dep-1");
        Assert.NotNull(asked);
        // Not before the exchange was asked: a balance read before this read may not hold the deposit.
        Assert.InRange(seen!.Value, asked.Value, after);
    }

    [Fact]
    public async Task The_time_is_the_databases_and_not_the_clock_of_the_server_that_read()
    {
        var world = await WorldAsync();
        // The server's clock is a day ahead of the database's.
        world.Host.Time.Now = (await DbNowAsync()).AddDays(1);
        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m));
        var before = await DbNowAsync();

        await ReadAsync(world);

        var row = await world.Host.DepositAsync("dep-1");
        Assert.InRange(row.CreditedSeenAt!.Value, before, await DbNowAsync());
        Assert.True(row.FirstSeen > row.CreditedSeenAt.Value.AddHours(12), "The time first seen is the server's.");
    }

    [Theory]
    [InlineData(DepositState.Pending)]
    [InlineData(DepositState.Held)]
    [InlineData(DepositState.Failed)]
    public async Task A_deposit_the_exchange_has_not_credited_has_no_time(DepositState state)
    {
        var world = await WorldAsync();
        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m, state: state));

        await ReadAsync(world);

        Assert.Null(await SeenAsync(world, "dep-1"));
        Assert.Equal(0m, await SinceAsync(world, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public async Task A_deposit_gets_its_time_when_it_is_credited_and_a_new_one_when_it_becomes_final()
    {
        var world = await WorldAsync();
        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m, state: DepositState.Pending));
        await ReadAsync(world);
        Assert.Null(await SeenAsync(world, "dep-1"));

        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m, state: DepositState.Processing));
        var beforeCredit = await DbNowAsync();
        await ReadAsync(world);
        var credited = await SeenAsync(world, "dep-1");
        Assert.InRange(credited!.Value, beforeCredit, await DbNowAsync());

        // A read that returns it unchanged leaves the time as it is.
        await ReadAsync(world);
        Assert.Equal(credited, await SeenAsync(world, "dep-1"));

        // An exchange may put a deposit into the balance only when it is final: the time moves with the state.
        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m, state: DepositState.Settled));
        await ReadAsync(world);
        var final = await SeenAsync(world, "dep-1");
        Assert.True(final > credited);
        Assert.Equal(10m, await SinceAsync(world, credited.Value));
        Assert.Equal(0m, await SinceAsync(world, final!.Value));
    }

    [Theory]
    [InlineData(DepositState.Failed)]
    [InlineData(DepositState.Held)]
    [InlineData(DepositState.Pending)]
    public async Task A_deposit_the_exchange_takes_back_loses_its_time(DepositState to)
    {
        var world = await WorldAsync();
        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m, state: DepositState.Processing));
        await ReadAsync(world);
        Assert.NotNull(await SeenAsync(world, "dep-1"));

        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m, state: to));
        await ReadAsync(world);

        Assert.Equal(to, (await world.Host.DepositAsync("dep-1")).State);
        Assert.Null(await SeenAsync(world, "dep-1"));
        Assert.Equal(0m, await SinceAsync(world, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public async Task A_credited_deposit_whose_amount_the_exchange_changes_counts_from_that_change()
    {
        var world = await WorldAsync();
        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m));
        await ReadAsync(world);
        var first = await SeenAsync(world, "dep-1");

        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 40m));
        await ReadAsync(world);

        // The whole amount counts as credited since: more than arrived since, and never less.
        var changed = await SeenAsync(world, "dep-1");
        Assert.True(changed > first);
        Assert.Equal(40m, await SinceAsync(world, first!.Value));
    }

    [Fact]
    public async Task What_the_exchange_says_besides_the_state_and_the_amount_does_not_move_the_time()
    {
        var world = await WorldAsync();
        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m, txId: "tx-a"));
        await ReadAsync(world);
        var first = await SeenAsync(world, "dep-1");

        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m, txId: "tx-b") with { RawStatus = "done" });
        await ReadAsync(world);

        var row = await world.Host.DepositAsync("dep-1");
        Assert.Equal(("tx-b", "done"), (row.TxId, row.RawStatus));
        Assert.Equal(first, row.CreditedSeenAt);
    }

    [Fact]
    public async Task A_deposit_stored_before_the_time_was_kept_is_given_none_by_a_read_that_returns_it_unchanged()
    {
        var world = await WorldAsync();
        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m));
        await ReadAsync(world);
        // As a server that was upgraded left the row.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Deposits\" SET \"CreditedSeenAt\" = NULL");

        await ReadAsync(world);

        // It was credited before the upgrade, so it is in every balance read after it.
        Assert.Null(await SeenAsync(world, "dep-1"));
        Assert.Equal(0m, await SinceAsync(world, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public async Task Deposits_of_one_read_that_are_credited_get_the_same_time_and_the_others_none()
    {
        var world = await WorldAsync();
        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m));
        world.Account.Exchange.Put(world.Host.Deposit("dep-2", 20m, state: DepositState.Processing));
        world.Account.Exchange.Put(world.Host.Deposit("dep-3", 30m, state: DepositState.Pending));

        await ReadAsync(world);

        var first = await SeenAsync(world, "dep-1");
        Assert.NotNull(first);
        Assert.Equal(first, await SeenAsync(world, "dep-2"));
        Assert.Null(await SeenAsync(world, "dep-3"));
    }

    // ---- What is counted from it --------------------------------------------------------------------

    [Fact]
    public async Task What_was_credited_since_a_time_is_the_sum_of_the_accounts_deposits_of_the_asset_known_as_credited_after_it()
    {
        var world = await WorldAsync();
        var other = await world.Host.AddAccountAsync(Store, uid: "uid-other");
        world.Account.Exchange.Put(world.Host.Deposit("dep-old", 5m));
        await ReadAsync(world);
        var between = await DbNowAsync();
        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 10m));
        world.Account.Exchange.Put(world.Host.Deposit("dep-2", 20.5m, state: DepositState.Processing));
        world.Account.Exchange.Put(world.Host.Deposit("dep-3", 40m, state: DepositState.Pending));
        world.Account.Exchange.Put(world.Host.Deposit("dep-usdc", 80m, asset: "USDC"));
        other.Exchange.Put(world.Host.Deposit("dep-other", 160m));
        await world.Host.Reader.ReadAsync(new HistoryRead(world.Account.AccountKey, world.Host.Now.AddHours(-1), world.Host.Now.AddMinutes(1), ["USDT", "USDC"]));
        await world.Host.Reader.ReadAsync(new HistoryRead(other.AccountKey, world.Host.Now.AddHours(-1), world.Host.Now.AddMinutes(1), ["USDT"]));

        Assert.Equal(30.5m, await SinceAsync(world, between));
        Assert.Equal(80m, await SinceAsync(world, between, "USDC"));
        Assert.Equal(35.5m, await SinceAsync(world, DateTimeOffset.UnixEpoch));
        // Exactly at the time a deposit was credited, the balance may not hold it yet: only later counts as before.
        var seen = (await SeenAsync(world, "dep-1"))!.Value;
        Assert.Equal(0m, await SinceAsync(world, seen));
        Assert.Equal(30.5m, await SinceAsync(world, seen.AddTicks(-10)));
        Assert.Equal(0m, await SinceAsync(world, await DbNowAsync()));
    }

    [Fact]
    public async Task Counting_what_was_credited_since_a_time_reads_the_index_and_not_the_accounts_history()
    {
        var recording = new RecordingDatabase(database);
        var world = await WorldAsync(services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(recording));
        // A year of payments on the account, one a minute at the busiest, and all of them credited long ago.
        await database.ExecuteAsync(
            $"""
             INSERT INTO "{S}"."Deposits" ("Id","AccountId","AccountKey","DepositId","Asset","NetworkId","Amount","State","RawStatus",
                 "IsInternal","Timestamp","FirstSeen","LastSeen","CreditedSeenAt","AssignedManually")
             SELECT 'history-d' || i, '{world.Account.Id}', '{world.Account.AccountKey}', 'history-dep' || i,
                 CASE WHEN i % 4 = 0 THEN 'USDC' ELSE 'USDT' END, 'tron', 10 + i % 7, CASE WHEN i % 50 = 0 THEN 'Failed' ELSE 'Settled' END, 'ok',
                 false, t, t, t, CASE WHEN i % 50 = 0 OR i % 3 = 0 THEN NULL ELSE t END, false
             FROM (SELECT i, now() - interval '1 hour' - i * interval '1 minute' AS t FROM generate_series(1, 40000) i) history;
             ANALYZE "{S}"."Deposits";
             """);
        var since = await DbNowAsync();
        world.Account.Exchange.Put(world.Host.Deposit("dep-1", 12.5m));
        await ReadAsync(world);
        recording.Clear();

        await using (var db = recording.CreateDbContext())
            Assert.Equal(12.5m, await CreditedSince.StoredAsync(db, world.Account.AccountKey, "USDT", since));

        var plan = Assert.Single(await recording.PlansAsync(), p => p.Touches("Deposits"));
        Assert.True(plan.Uses(ExchangePayDbContext.CreditedIndex), plan.ToString());
        Assert.False(plan.ReadsAllOf("Deposits"), plan.ToString());
    }

    // ---- The reading ----------------------------------------------------------------------------------

    [Theory]
    // Before, now, credited since: lower, hidden.
    [InlineData("100", "99.99", null, true, false)]
    [InlineData("100", "100", null, false, false)]
    [InlineData("100", "100", "0", false, false)]
    [InlineData("100", "130", "30", false, false)]
    [InlineData("100", "140", "30", false, false)]
    [InlineData("100", "129.99", "30", false, true)]
    [InlineData("100", "100", "30", false, true)]
    [InlineData("100", "100", "0.00000001", false, true)]
    // Lower than before is lower, whatever was credited.
    [InlineData("100", "90", "30", true, false)]
    // A balance nobody read before the request shows nothing.
    [InlineData(null, "100", null, true, false)]
    [InlineData(null, "100", "30", true, false)]
    public void A_reading_objects_when_the_balance_is_lower_than_before_or_lower_than_what_was_credited_would_make_it(
        string? before, string now, string? credited, bool lower, bool hidden)
    {
        var reading = new BalanceReading(Parse(before), Parse(now)!.Value, Parse(credited));

        Assert.Equal((lower, hidden, lower || hidden), (reading.Lower, reading.Hidden, reading.Objects));
        Assert.Equal(Parse(before) + Parse(credited), reading.Expected);
    }

    [Fact]
    public void A_reading_whose_deposits_could_not_be_counted_objects_though_the_balance_is_not_lower()
    {
        var reading = new BalanceReading(100m, 100m, null) { Uncounted = "The exchange is down." };

        Assert.Equal((false, false, true), (reading.Lower, reading.Hidden, reading.Objects));
        Assert.Null(reading.Expected);
        Assert.False(new BalanceReading(100m, 100m, null).Objects);
    }

    private static decimal? Parse(string? value) =>
        value is null ? null : decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
}
