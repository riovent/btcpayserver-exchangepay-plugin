using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The migration that gives the lists of the accounts a table of their own runs on servers that have
/// lists stored. It must move every one of them, and move them back when it is taken back.
/// </summary>
public sealed class AccountCataloguesMigrationTests
{
    private const string Schema = ExchangePayConstants.DatabaseSchema;
    private const string Before = "20261216100000_ListPages";
    private const string Moved = "20261216124450_AccountCatalogues";

    /// <summary>A database as the version before the migration left it.</summary>
    private sealed class DatabaseBeforeTheMove : TestDatabase
    {
        protected override string? LastMigration => Before;
    }

    private static readonly AssetNetwork Tron = new() { Asset = "USDT", Chain = "TRX", NetworkId = "tron", ChainName = "Tron (TRC20)", MinDeposit = 1m, WithdrawFee = 1.5m };
    private static readonly AssetNetwork Ethereum = new() { Asset = "USDT", Chain = "ETH", NetworkId = "ethereum", WithdrawEnabled = false, MemoRequired = false };
    private static readonly AssetNetwork Bitcoin = new() { Asset = "BTC", Chain = "BTC", NetworkId = "bitcoin", Confirmations = 2 };

    [Fact]
    public async Task The_stored_lists_move_into_their_table_and_back_into_the_accounts_rows()
    {
        await using var database = new DatabaseBeforeTheMove();
        await database.InitializeAsync();
        var s = $"\"{Schema}\"";
        // Written as SQL: the model of today no longer has the column the lists were in.
        foreach (var (id, catalogue) in new (string, string?)[]
                 {
                     ("a1", AccountCatalogues.Serialize([Tron, Ethereum])),
                     ("a2", "[]"),
                     ("a3", null)
                 })
        {
            var stored = catalogue is null ? "NULL" : $"'{catalogue}'::jsonb";
            await database.ExecuteAsync(
                $"INSERT INTO {s}.\"Accounts\" (\"Id\", \"StoreId\", \"Exchange\", \"Label\", \"Role\", \"Enabled\", \"Priority\", \"Credentials\", " +
                "\"AccountKey\", \"Catalogue\", \"CatalogueAt\", \"CreatedAt\") " +
                $"VALUES ('{id}', 'store', 'binance', '{id}', 'Receive', true, 1, 'protected', 'binance:{id}', {stored}, " +
                "'2026-03-01T12:00:00Z', '2026-02-01T08:00:00Z')");
        }

        await using var db = database.CreateContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Moved);

        // Every list that was stored is a row now, the empty one too. An account without a list has none.
        Assert.Equal(0L, await ColumnsAsync(database, "Accounts", "Catalogue"));
        var rows = await db.AccountCatalogues.AsNoTracking().OrderBy(c => c.AccountId).ToListAsync();
        Assert.Equal([("a1", 1L), ("a2", 1L)], rows.Select(c => (c.AccountId, c.Stamp)));
        Assert.Equal([Tron, Ethereum], AccountCatalogues.Parse(rows[0].Networks));
        Assert.Empty(AccountCatalogues.Parse(rows[1].Networks));
        // The accounts themselves are as they were. Read as SQL: the accounts of today have columns that
        // later migrations add.
        Assert.Equal("a1,a2,a3", await database.ScalarAsync<string>($"SELECT string_agg(\"Id\", ',' ORDER BY \"Id\") FROM {s}.\"Accounts\""));
        Assert.Equal(3L, await database.ScalarAsync<long>(
            $"SELECT count(*) FROM {s}.\"Accounts\" WHERE \"CatalogueAt\" = '2026-03-01T12:00:00Z'"));

        // The server runs on: one list is read again, one account gets its first, one account is deleted.
        Assert.True(await AccountCatalogues.WriteAsync(db, "a1", [Tron, Ethereum, Bitcoin]));
        Assert.True(await AccountCatalogues.WriteAsync(db, "a3", [Bitcoin]));
        await db.Accounts.Where(a => a.Id == "a2").ExecuteDeleteAsync();
        Assert.Equal([("a1", 2L), ("a3", 1L)],
            (await db.AccountCatalogues.AsNoTracking().OrderBy(c => c.AccountId).ToListAsync()).Select(c => (c.AccountId, c.Stamp)));

        // Taken back, the lists are in the accounts' rows again, as they were last stored.
        await migrator.MigrateAsync(Before);
        Assert.Equal(1L, await ColumnsAsync(database, "Accounts", "Catalogue"));
        Assert.Equal(0L, await database.ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = '{Schema}' AND table_name = 'AccountCatalogues'"));
        Assert.Equal([Tron, Ethereum, Bitcoin], AccountCatalogues.Parse(await CatalogueColumnAsync(database, "a1")));
        Assert.Equal([Bitcoin], AccountCatalogues.Parse(await CatalogueColumnAsync(database, "a3")));
        Assert.Equal(2L, await database.ScalarAsync<long>($"SELECT count(*) FROM {s}.\"Accounts\""));

        // And applied again, they are rows again. The number of a list starts over.
        await migrator.MigrateAsync(Moved);
        rows = await db.AccountCatalogues.AsNoTracking().OrderBy(c => c.AccountId).ToListAsync();
        Assert.Equal([("a1", 1L), ("a3", 1L)], rows.Select(c => (c.AccountId, c.Stamp)));
        Assert.Equal([Tron, Ethereum, Bitcoin], AccountCatalogues.Parse(rows[0].Networks));
        Assert.Equal([Bitcoin], AccountCatalogues.Parse(rows[1].Networks));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    private static Task<long> ColumnsAsync(TestDatabase database, string table, string column) =>
        database.ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.columns WHERE table_schema = '{Schema}' AND table_name = '{table}' AND column_name = '{column}'");

    private static Task<string> CatalogueColumnAsync(TestDatabase database, string accountId) =>
        database.ScalarAsync<string>($"SELECT \"Catalogue\"::text FROM \"{Schema}\".\"Accounts\" WHERE \"Id\" = '{accountId}'");
}
