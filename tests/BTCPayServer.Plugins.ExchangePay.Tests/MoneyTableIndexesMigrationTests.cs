using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The migration that adds the indexes of runs, steps and payout withdrawals runs on servers that hold
/// years of them. Their rows stay as they are, the database computes for each run whether it is a
/// transfer nobody awaits yet, and taken back the database is the one the version before left.
/// </summary>
public sealed class MoneyTableIndexesMigrationTests
{
    private const string Schema = ExchangePayConstants.DatabaseSchema;
    private const string Before = "20261216161001_PayoutReportedAmount";
    private const string Added = "20261216185552_MoneyTableIndexes";
    private const string Replaced = "IX_PayoutWithdrawals_StoreId_PayoutId";
    private const string Store = "store-before";
    private const string MixedTxId = "0xAbCdEf0123456789";

    private static readonly string[] AddedIndexes =
    [
        ExchangePayDbContext.UnsyncedPayoutIndex,
        "IX_PayoutWithdrawals_AccountKey_RequestedAt",
        ExchangePayDbContext.OpenPayoutsOfAccountIndex,
        ExchangePayDbContext.LookedForPayoutIndex,
        "IX_PayoutWithdrawals_HoldKey_ExternalId",
        ExchangePayDbContext.PayoutRowsIndex,
        ExchangePayDbContext.PayoutTxIdIndex,
        ExchangePayDbContext.OpenRunsOfAccountIndex,
        "IX_SettlementRuns_PoolId_FinishedAt",
        "IX_SettlementRuns_StoreId_Kind_CreatedAt",
        ExchangePayDbContext.NotAwaitedRunIndex,
        "IX_SettlementSteps_RequestedAt",
        "IX_SettlementSteps_ExternalId",
        ExchangePayDbContext.LookedForStepIndex,
        ExchangePayDbContext.StepTxIdIndex
    ];

    /// <summary>A database as the version before the migration left it.</summary>
    private sealed class DatabaseBeforeTheIndexes : TestDatabase
    {
        protected override string? LastMigration => Before;
    }

    [Fact]
    public async Task Runs_steps_and_payout_withdrawals_that_were_there_stay_as_they_are_and_get_their_indexes_and_lose_them_when_it_is_taken_back()
    {
        await using var database = new DatabaseBeforeTheIndexes();
        await database.InitializeAsync();
        var s = $"\"{Schema}\"";
        // Written as SQL, as the version before wrote them: a run of every kind in every state of arrival.
        var kinds = Enum.GetValues<SettlementRunKind>();
        var arrivals = Enum.GetValues<ArrivalState>();
        foreach (var kind in kinds)
        {
            foreach (var arrival in arrivals)
            {
                await database.ExecuteAsync(
                    $"INSERT INTO {s}.\"SettlementRuns\" (\"Id\", \"StoreId\", \"AccountId\", \"AccountKey\", \"HoldKey\", \"Kind\", \"Asset\", \"PoolId\", " +
                    "\"Amount\", \"ReservedAmount\", \"State\", \"Reason\", \"IsProof\", \"ArrivalState\", \"CreatedAt\", \"UpdatedAt\", \"FinishedAt\") " +
                    $"VALUES ('{kind}-{arrival}', '{Store}', 'account', 'okx:1', 'okx:1', '{kind}', 'USDT', 'pool-{kind}-{arrival}', 25, 0, 'Done', '', FALSE, " +
                    $"'{arrival}', now() - interval '1 day', now() - interval '1 day', now() - interval '1 day')");
            }
        }
        // A withdrawal to a main account and one that paid a payout, each with a transaction id in
        // letters of both cases, as some exchanges list them.
        await database.ExecuteAsync(
            $"INSERT INTO {s}.\"SettlementSteps\" (\"Id\", \"RunId\", \"Seq\", \"Kind\", \"ClientId\", \"Asset\", \"Amount\", \"State\", \"TxId\", \"LookupCount\", " +
            "\"CreatedAt\", \"UpdatedAt\") " +
            $"VALUES ('step-before', 'Forward-Arrived', 1, 'Withdraw', 'client-step-before', 'USDT', 25, 'Done', '{MixedTxId}', 0, now(), now())");
        await database.ExecuteAsync(
            $"INSERT INTO {s}.\"PayoutWithdrawals\" (\"Id\", \"PayoutId\", \"StoreId\", \"AccountId\", \"AccountKey\", \"HoldKey\", \"Asset\", \"NetworkId\", " +
            "\"Chain\", \"Address\", \"PayoutAmount\", \"RequestAmount\", \"ConfirmedFee\", \"FeeMode\", \"ClientId\", \"PoolAmount\", \"State\", " +
            "\"SyncedState\", \"TxId\", \"LookupCount\", \"StartedBy\", \"CreatedAt\", \"UpdatedAt\", \"FinishedAt\") " +
            $"VALUES ('payout-before', 'payout-1', '{Store}', 'account', 'okx:1', 'okx:1', 'USDT', 'tron', 'TRX', 'TJRyWwFs9wTFGZg3JbrVriFbNfCug5tDeC', 25, " +
            $"25, 1, 'OnTop', 'client-payout-before', 0, 'Completed', 'Completed', '{MixedTxId}', 0, 'user-1', now(), now(), now())");
        var before = await IndexesAsync(database);
        Assert.All(AddedIndexes, index => Assert.DoesNotContain($"\"{index}\"", before));
        Assert.Contains($"\"{Replaced}\"", before);
        Assert.Equal(0L, await ColumnsAsync(database));

        await using var db = database.CreateContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Added);

        // Every run is there, and the database computed for each what the code asked row by row before:
        // the column says the same as the two properties it is made from, whatever they hold.
        var runs = await db.SettlementRuns.AsNoTracking().ToListAsync();
        Assert.Equal(kinds.Length * arrivals.Length, runs.Count);
        Assert.All(runs, run => Assert.Equal(run.Kind == SettlementRunKind.Forward && run.ArrivalState == ArrivalState.None, run.NotAwaited));
        Assert.Equal([$"{SettlementRunKind.Forward}-{ArrivalState.None}"], runs.Where(r => r.NotAwaited).Select(r => r.Id));
        Assert.Equal(1L, await ColumnsAsync(database));
        // Each index is there under its name, the one over two columns that was replaced is gone, and
        // the two the model cannot describe are over the id in small letters.
        var after = await IndexesAsync(database);
        Assert.All(AddedIndexes, index => Assert.Contains($"\"{index}\"", after));
        Assert.DoesNotContain($"\"{Replaced}\"", after);
        Assert.All(new[] { ExchangePayDbContext.PayoutTxIdIndex, ExchangePayDbContext.StepTxIdIndex }, index =>
            Assert.Contains("lower(\"TxId\")", Assert.Single(after.Split('\n'), line => line.Contains($"\"{index}\"", StringComparison.Ordinal))));
        // The tables were measured with what is new: the planner knows how few runs the column holds,
        // and what the ids in small letters are.
        foreach (var (table, column) in new[]
                 {
                     ("SettlementRuns", "NotAwaited"), (ExchangePayDbContext.PayoutTxIdIndex, "lower"), (ExchangePayDbContext.StepTxIdIndex, "lower")
                 })
        {
            Assert.Equal(1L, await database.ScalarAsync<long>(
                $"SELECT count(*) FROM pg_stats WHERE schemaname = '{Schema}' AND tablename = '{table}' AND attname = '{column}'"));
        }
        Assert.False(db.Database.HasPendingModelChanges());
        // The rows that were there are found by the id in other letters than they were stored with.
        var small = MixedTxId.ToLowerInvariant();
        Assert.Equal("step-before", await db.SettlementSteps.Where(x => x.TxId != null && x.TxId.ToLower() == small).Select(x => x.Id).SingleAsync());
        Assert.Equal("payout-before", await db.PayoutWithdrawals.Where(w => w.TxId != null && w.TxId.ToLower() == small).Select(w => w.Id).SingleAsync());

        // The server runs on: a transfer starts to be awaited, and the column follows without anybody writing it.
        var awaited = $"{SettlementRunKind.Forward}-{ArrivalState.None}";
        await db.SettlementRuns.Where(r => r.Id == awaited).ExecuteUpdateAsync(set => set.SetProperty(r => r.ArrivalState, ArrivalState.Waiting));
        Assert.Equal(0, await db.SettlementRuns.CountAsync(r => r.NotAwaited));

        // Taken back, the column is gone, the indexes are the ones of the version before, and the rows
        // are all there with what was written in between.
        await migrator.MigrateAsync(Before);
        Assert.Equal(0L, await ColumnsAsync(database));
        Assert.Equal(before, await IndexesAsync(database));
        Assert.Equal((long)(kinds.Length * arrivals.Length), await database.ScalarAsync<long>($"SELECT count(*) FROM {s}.\"SettlementRuns\""));
        Assert.Equal("Waiting", await database.ScalarAsync<string>($"SELECT \"ArrivalState\" FROM {s}.\"SettlementRuns\" WHERE \"Id\" = '{awaited}'"));
        Assert.Equal(MixedTxId, await database.ScalarAsync<string>($"SELECT \"TxId\" FROM {s}.\"SettlementSteps\" WHERE \"Id\" = 'step-before'"));
        Assert.Equal(MixedTxId, await database.ScalarAsync<string>($"SELECT \"TxId\" FROM {s}.\"PayoutWithdrawals\" WHERE \"Id\" = 'payout-before'"));

        // And applied again, it is the database of today.
        await migrator.MigrateAsync(Added);
        Assert.Equal(1L, await ColumnsAsync(database));
        Assert.Equal(after, await IndexesAsync(database));
        Assert.Equal(0, await db.SettlementRuns.CountAsync(r => r.NotAwaited));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    private static Task<long> ColumnsAsync(TestDatabase database) =>
        database.ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.columns WHERE table_schema = '{Schema}' AND table_name = 'SettlementRuns' AND column_name = 'NotAwaited'");

    /// <summary>Every index of the three tables as PostgreSQL describes it, one a line, in the order of the names.</summary>
    private static Task<string> IndexesAsync(TestDatabase database) =>
        database.ScalarAsync<string>(
            $"SELECT string_agg(indexdef, E'\\n' ORDER BY indexname) FROM pg_indexes WHERE schemaname = '{Schema}' " +
            "AND tablename IN ('PayoutWithdrawals', 'SettlementRuns', 'SettlementSteps')");
}
