using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The migration that gives a payout's withdrawal the amount the exchange lists runs on servers that have
/// paid payouts. Their rows stay as they are, the database computes for each of them whether it shows a
/// difference nobody noted, and taken back the database is the one the version before left.
/// </summary>
public sealed class PayoutReportedAmountMigrationTests
{
    private const string Schema = ExchangePayConstants.DatabaseSchema;
    private const string Before = "20261216135354_CreditedSince";
    private const string Added = "20261216161001_PayoutReportedAmount";
    private const string Store = "store-before";

    /// <summary>A database as the version before the migration left it.</summary>
    private sealed class DatabaseBeforeTheColumn : TestDatabase
    {
        protected override string? LastMigration => Before;
    }

    [Fact]
    public async Task Withdrawals_paid_before_the_column_was_there_keep_their_figures_and_a_higher_fee_on_top_is_listed_from_then_on()
    {
        await using var database = new DatabaseBeforeTheColumn();
        await database.InitializeAsync();
        var s = $"\"{Schema}\"";
        // Written as SQL, as the version before wrote them: it had no column for the listed amount.
        foreach (var (id, mode, request, fee, noted) in new (string, string, string, string, bool)[]
                 {
                     ("same-fee", "OnTop", "25", "1", false),
                     ("lower-fee", "OnTop", "25", "0.4", false),
                     ("higher-fee", "OnTop", "25", "2.5", false),
                     ("higher-fee-noted", "OnTop", "25", "2.5", true),
                     ("no-fee", "OnTop", "25", "NULL", false),
                     ("from-amount-same", "FromAmount", "26", "1", false),
                     ("from-amount-other", "FromAmount", "26", "1.5", false)
                 })
        {
            await database.ExecuteAsync(
                $"INSERT INTO {s}.\"PayoutWithdrawals\" (\"Id\", \"PayoutId\", \"StoreId\", \"AccountId\", \"AccountKey\", \"HoldKey\", \"Asset\", \"NetworkId\", " +
                "\"Chain\", \"Address\", \"PayoutAmount\", \"RequestAmount\", \"ConfirmedFee\", \"FeeMode\", \"ClientId\", \"PoolAmount\", \"State\", " +
                "\"SyncedState\", \"Fee\", \"LookupCount\", \"StartedBy\", \"NotedAt\", \"CreatedAt\", \"UpdatedAt\", \"FinishedAt\") " +
                $"VALUES ('{id}', 'payout-{id}', '{Store}', 'account', 'okx:1', 'okx:1', 'USDT', 'tron', 'TRX', 'TJRyWwFs9wTFGZg3JbrVriFbNfCug5tDeC', 25, " +
                $"{request}, 1, '{mode}', 'client-{id}', 0, 'Completed', 'Completed', {fee}, 0, 'user-1', {(noted ? "now()" : "NULL")}, " +
                "now() - interval '1 day', now() - interval '1 day', now() - interval '1 day')");
        }
        // One is on its way and BTCPay has no mark for it yet: a row no part of the rule is true for,
        // and for some parts neither true nor false.
        await database.ExecuteAsync(
            $"INSERT INTO {s}.\"PayoutWithdrawals\" (\"Id\", \"PayoutId\", \"StoreId\", \"AccountId\", \"AccountKey\", \"HoldKey\", \"Asset\", \"NetworkId\", " +
            "\"Chain\", \"Address\", \"PayoutAmount\", \"RequestAmount\", \"ConfirmedFee\", \"FeeMode\", \"ClientId\", \"PoolAmount\", \"State\", " +
            "\"LookupCount\", \"StartedBy\", \"CreatedAt\", \"UpdatedAt\") " +
            $"VALUES ('on-its-way', 'payout-on-its-way', '{Store}', 'account', 'okx:1', 'okx:1', 'USDT', 'tron', 'TRX', 'TJRyWwFs9wTFGZg3JbrVriFbNfCug5tDeC', 25, " +
            "25, 1, 'OnTop', 'client-on-its-way', 0, 'Accepted', 0, 'user-1', now(), now())");
        var before = await IndexAsync(database);
        Assert.DoesNotContain("WHERE \"Unnoted\"", before);
        Assert.Contains("'FromAmount'", before);
        Assert.DoesNotContain("'OnTop'", before);
        Assert.Equal((0L, 0L), (await ColumnsAsync(database, "ReportedAmount"), await ColumnsAsync(database, "Unnoted")));

        await using var db = database.CreateContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Added);

        // Every row is there with what it held, and none has a listed amount: nobody asks the exchange again.
        var rows = await db.PayoutWithdrawals.AsNoTracking().OrderBy(w => w.Id).ToListAsync();
        Assert.Equal(8, rows.Count);
        Assert.All(rows, row => Assert.Null(row.ReportedAmount));
        Assert.Equal((decimal?)2.5m, rows.Single(r => r.Id == "higher-fee").Fee);
        // The database computed the new column for the rows that were there, by the rule of today, and
        // the index holds the rows it is true for.
        var after = await IndexAsync(database);
        Assert.EndsWith("WHERE \"Unnoted\"", after);
        var rule = await database.ScalarAsync<string>(
            $"SELECT generation_expression FROM information_schema.columns WHERE table_schema = '{Schema}' AND table_name = 'PayoutWithdrawals' AND column_name = 'Unnoted'");
        Assert.Contains("\"ReportedAmount\"", rule);
        Assert.Contains("'OnTop'", rule);
        string[] expected = [.. rows.Where(r => PayoutWithdrawals.NeedsPerson(r, DateTimeOffset.UtcNow)).Select(r => r.Id).Order(StringComparer.Ordinal)];
        Assert.Equal(["from-amount-other", "higher-fee"], expected);
        Assert.Equal(expected, rows.Where(r => r.Unnoted).Select(r => r.Id).Order(StringComparer.Ordinal));
        var listed = await PayoutPages.ReadShortListAsync(db, Store);
        Assert.Equal(expected, listed.NeedsYou.Select(r => r.Id).Order(StringComparer.Ordinal));
        Assert.Equal(0, listed.NeedsYouMore);
        // The table was measured with its new column: the planner knows how few rows hold it.
        Assert.Equal(1L, await database.ScalarAsync<long>(
            $"SELECT count(*) FROM pg_stats WHERE schemaname = '{Schema}' AND tablename = 'PayoutWithdrawals' AND attname = 'Unnoted'"));
        Assert.False(db.Database.HasPendingModelChanges());

        // The server runs on: the exchange lists an amount for a new withdrawal, and the higher fee is noted.
        await db.PayoutWithdrawals.Where(w => w.Id == "same-fee").ExecuteUpdateAsync(set => set.SetProperty(w => w.ReportedAmount, 20m));
        await db.PayoutWithdrawals.Where(w => w.Id == "higher-fee").ExecuteUpdateAsync(set => set.SetProperty(w => w.NotedAt, DateTimeOffset.UtcNow));
        listed = await PayoutPages.ReadShortListAsync(db, Store);
        Assert.Equal(["from-amount-other", "same-fee"], listed.NeedsYou.Select(r => r.Id).Order(StringComparer.Ordinal));

        // Taken back, the columns are gone, the index asks what it asked, and the rows are all there.
        await migrator.MigrateAsync(Before);
        Assert.Equal((0L, 0L), (await ColumnsAsync(database, "ReportedAmount"), await ColumnsAsync(database, "Unnoted")));
        Assert.Equal(before, await IndexAsync(database));
        Assert.Equal(8L, await database.ScalarAsync<long>($"SELECT count(*) FROM {s}.\"PayoutWithdrawals\""));
        Assert.Equal(2.5m, await database.ScalarAsync<decimal>($"SELECT \"Fee\" FROM {s}.\"PayoutWithdrawals\" WHERE \"Id\" = 'higher-fee'"));

        // And applied again, it is the database of today.
        await migrator.MigrateAsync(Added);
        Assert.Equal((1L, 1L), (await ColumnsAsync(database, "ReportedAmount"), await ColumnsAsync(database, "Unnoted")));
        Assert.Equal(after, await IndexAsync(database));
        rows = await db.PayoutWithdrawals.AsNoTracking().OrderBy(w => w.Id).ToListAsync();
        Assert.All(rows, row => Assert.Null(row.ReportedAmount));
        // The note written in between stayed with its row, so that one is not listed again.
        Assert.Equal(["from-amount-other"], rows.Where(r => r.Unnoted).Select(r => r.Id));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    private static Task<long> ColumnsAsync(TestDatabase database, string column) =>
        database.ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.columns WHERE table_schema = '{Schema}' AND table_name = 'PayoutWithdrawals' AND column_name = '{column}'");

    private static Task<string> IndexAsync(TestDatabase database) =>
        database.ScalarAsync<string>(
            $"SELECT indexdef FROM pg_indexes WHERE schemaname = '{Schema}' AND indexname = '{ExchangePayDbContext.UnnotedPayoutIndex}'");
}
