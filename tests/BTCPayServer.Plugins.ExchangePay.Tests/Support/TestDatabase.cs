using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// A PostgreSQL database of its own for one test class: created with a unique name, brought up with the
/// plugin's migrations the way BTCPay Server configures a plugin database, and dropped afterwards.
/// </summary>
public class TestDatabase : IAsyncLifetime
{
    public const string ConnectionVariable = "EXCHANGEPAY_TEST_POSTGRES";
    public const string DefaultConnection = "Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres";

    private static string ServerConnection =>
        Environment.GetEnvironmentVariable(ConnectionVariable) is { Length: > 0 } configured ? configured : DefaultConnection;

    /// <summary>
    /// The level a transaction starts at when nobody names one, for every connection to this database, or
    /// null for PostgreSQL's own default. A server's administrator can change that default for everyone.
    /// </summary>
    protected virtual string? DefaultIsolation => null;

    /// <summary>
    /// The migration the database is brought up to, or null for all of them. A test of a migration starts
    /// at the one before it, fills the tables, and applies the rest itself.
    /// </summary>
    protected virtual string? LastMigration => null;

    public string Name { get; } = "exchangepay_test_" + Guid.NewGuid().ToString("N");
    public string ConnectionString { get; private set; } = "";
    public IDbContextFactory<ExchangePayDbContext> Factory { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await ExecuteOnServerAsync($"CREATE DATABASE \"{Name}\"");
        var connection = new NpgsqlConnectionStringBuilder(ServerConnection)
        {
            Database = Name,
            // Several test classes run at once against one server with 100 connections.
            MaxPoolSize = 40,
            IncludeErrorDetail = true
        };
        if (DefaultIsolation is { } level)
            connection.Options = "-c default_transaction_isolation=" + level.Replace(" ", "\\ ");
        ConnectionString = connection.ConnectionString;

        Factory = new ContextFactory(Options().Options);

        await using var db = await Factory.CreateDbContextAsync();
        if (LastMigration is { } target)
            await db.GetService<IMigrator>().MigrateAsync(target);
        else
            await db.Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (ConnectionString.Length > 0)
        {
            await using var pooled = new NpgsqlConnection(ConnectionString);
            NpgsqlConnection.ClearPool(pooled);
        }
        await ExecuteOnServerAsync($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)");
    }

    public ExchangePayDbContext CreateContext() => Factory.CreateDbContext();

    /// <summary>The same database through contexts that carry interceptors, so a test can step in where it is written.</summary>
    public IDbContextFactory<ExchangePayDbContext> FactoryWith(params IInterceptor[] interceptors)
    {
        var options = Options();
        options.AddInterceptors(interceptors);
        return new ContextFactory(options.Options);
    }

    /// <summary>
    /// The options of the tests' contexts. A query that takes a batch without an order is an error here:
    /// on a server Entity Framework only writes a warning into the log, and the database returns
    /// whichever rows it likes.
    /// </summary>
    private DbContextOptionsBuilder<ExchangePayDbContext> Options()
    {
        var options = new DbContextOptionsBuilder<ExchangePayDbContext>();
        options.UseBTCPayServerDatabase(ConnectionString, ExchangePayConstants.MigrationsHistoryTable);
        options.ConfigureWarnings(w => w.Throw(CoreEventId.RowLimitingOperationWithoutOrderByWarning));
        return options;
    }

    /// <summary>The tables that came after the first version: those of settlement, of payouts and of gift cards.</summary>
    public static readonly string[] SettlementTables =
    [
        "SettlementPools", "SettlementEntries", "SettlementRuns", "SettlementSteps", "SettlementDestinations",
        "ExchangePayDecisions", "SettlementPauses", "ExchangeAccountLimits", "PayoutWithdrawals", "PluginState",
        "GiftCardRedemptions"
    ];

    /// <summary>Empties every table. The tests of one class share the database and run one after the other.</summary>
    public async Task ResetAsync()
    {
        const string schema = ExchangePayConstants.DatabaseSchema;
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"TRUNCATE \"{schema}\".\"Accounts\", \"{schema}\".\"AccountCatalogues\", \"{schema}\".\"Reservations\", \"{schema}\".\"Deposits\", " +
            $"\"{schema}\".\"AddressCache\", \"{schema}\".\"StoreSettings\", " +
            string.Join(", ", SettlementTables.Select(table => $"\"{schema}\".\"{table}\"")), connection);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await command.ExecuteNonQueryAsync();
                return;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected && attempt < 5)
            {
                // Work the test before did not wait for, a booking after a payment for one, can hold two of
                // the tables in the other order for a moment. It ends by itself; emptying is what waits.
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt));
            }
        }
    }

    /// <summary>
    /// Makes the database refuse every change of the rows of a table that match a condition, until what is
    /// returned is disposed: a fault that hits one row and leaves all the others alone.
    /// </summary>
    /// <param name="table">The table's name, without its schema.</param>
    /// <param name="condition">SQL over the changed row, which is called NEW: <c>NEW."Id" = 'abc'</c>.</param>
    public async Task<IAsyncDisposable> RefuseUpdatesAsync(string table, string condition)
    {
        const string schema = ExchangePayConstants.DatabaseSchema;
        var name = "refuse_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(
            $"CREATE FUNCTION \"{schema}\".{name}() RETURNS trigger AS $$ " +
            $"BEGIN IF {condition} THEN RAISE EXCEPTION 'The test refuses this row.'; END IF; RETURN NEW; END $$ LANGUAGE plpgsql; " +
            $"CREATE TRIGGER {name} BEFORE UPDATE ON \"{schema}\".\"{table}\" FOR EACH ROW EXECUTE FUNCTION \"{schema}\".{name}()");
        return new Undo(() => ExecuteAsync(
            $"DROP TRIGGER IF EXISTS {name} ON \"{schema}\".\"{table}\"; DROP FUNCTION IF EXISTS \"{schema}\".{name}()"));
    }

    /// <summary>Runs SQL that returns nothing: rows by the thousand, or a fault a test needs.</summary>
    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class Undo(Func<Task> undo) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await undo();
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteOnServerAsync(string sql)
    {
        var server = new NpgsqlConnectionStringBuilder(ServerConnection) { Database = "postgres", Pooling = false };
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ContextFactory(DbContextOptions<ExchangePayDbContext> options) : IDbContextFactory<ExchangePayDbContext>
    {
        public ExchangePayDbContext CreateDbContext() => new(options);
    }
}
