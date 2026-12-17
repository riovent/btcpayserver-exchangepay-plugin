using BTCPayServer.Abstractions.Models;
using BTCPayServer.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// A database the plugin never touched: none of its tables, not its schema and not its history of
/// migrations. What a database must look like again after the plugin's data was removed.
/// </summary>
public sealed class DatabaseWithoutThePlugin : TestDatabase
{
    protected override string? LastMigration => Migration.InitialDatabase;

    /// <param name="withBTCPayServer">True for a database that holds BTCPay Server's own tables.</param>
    public static async Task<DatabaseWithoutThePlugin> CreateAsync(bool withBTCPayServer = false)
    {
        var database = new DatabaseWithoutThePlugin();
        await database.InitializeAsync();
        // Entity Framework makes the history table before the first migration; the plugin's first start does the same.
        await database.ExecuteAsync($"DROP TABLE \"{ExchangePayConstants.MigrationsHistoryTable}\"");
        if (withBTCPayServer)
        {
            var btcpay = new ApplicationDbContextFactory(
                Options.Create(new DatabaseOptions { ConnectionString = database.ConnectionString }), NullLoggerFactory.Instance);
            await using var db = btcpay.CreateContext();
            await db.Database.MigrateAsync();
        }
        return database;
    }
}
