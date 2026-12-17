using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The migrations are made with the Entity Framework Core tools: <c>dotnet ef migrations add</c> compares
/// the model with the snapshot and writes the steps there, the steps back, and the model the migration
/// leads to. These tests hold every migration to that. Each one carries its model, its steps are the
/// steps the tools' own comparison gives for that model, its way back undoes exactly what it did, and
/// the database the migrations build is the database the model describes. A migration written by hand
/// that says something else than the model fails here.
/// </summary>
public sealed class MigrationToolTests
{
    private const string Schema = ExchangePayConstants.DatabaseSchema;

    /// <summary>
    /// What a migration runs as plain SQL, because the model cannot describe it: the number of statements
    /// on the way there and on the way back. A migration that is not named here has none. The range type
    /// and the exclusion constraint of the reservations are the first two, the function and the two
    /// triggers that keep the rows of the ledger and of the decisions the other three.
    /// </summary>
    private static readonly Dictionary<string, (int Up, int Down)> PlainSql = new(StringComparer.Ordinal)
    {
        ["20261213000000_Init"] = (2, 2),
        ["20261214000000_SettlementAndPayouts"] = (3, 3),
        // The stored lists of the accounts move into their own table, and back.
        ["20261216124450_AccountCatalogues"] = (1, 1),
        // The table is measured once its new column is there. Measuring makes nothing that could be taken back.
        ["20261216161001_PayoutReportedAmount"] = (1, 0),
        // Two indexes over lower("TxId"), which the model cannot describe, made and dropped again; and the
        // three tables measured once, which makes nothing that could be taken back.
        ["20261216185552_MoneyTableIndexes"] = (3, 2)
    };

    /// <summary>The names of what that plain SQL makes. Nothing else may be in a database that the model does not describe.</summary>
    private static readonly string[] MadeByPlainSql =
    [
        "ClaimText", ExchangePayDbContext.ClaimExclusion, "RefuseRowChange",
        ExchangePayDbContext.EntriesKeptTrigger, ExchangePayDbContext.DecisionsKeptTrigger,
        ExchangePayDbContext.PayoutTxIdIndex, ExchangePayDbContext.StepTxIdIndex
    ];

    /// <summary>A database in which no migration has run: it holds the history table and nothing else.</summary>
    private sealed class DatabaseBeforeTheFirstMigration : TestDatabase
    {
        protected override string? LastMigration => Migration.InitialDatabase;
    }

    /// <summary>A migration with the models before and after it, as the comparison of the tools reads them.</summary>
    private sealed record Step(string Id, Migration Migration, IModel? Before, IModel After);

    /// <summary>
    /// The migrations in their order. The model a migration leads to is the one its designer file builds;
    /// the model before it is the one the migration before it leads to, and nothing before the first.
    /// </summary>
    private static List<Step> Steps(DbContext db)
    {
        var assembly = db.GetService<IMigrationsAssembly>();
        var initializer = db.GetService<IModelRuntimeInitializer>();
        var provider = db.Database.ProviderName!;
        var steps = new List<Step>();
        IModel? before = null;
        foreach (var (id, type) in assembly.Migrations)
        {
            var migration = assembly.CreateMigration(type, provider);
            var after = migration.TargetModel;
            if (after is IMutableModel mutable)
                after = mutable.FinalizeModel();
            if (after.FindRuntimeAnnotationValue(RelationalAnnotationNames.RelationalModel) is null)
                after = initializer.Initialize(after, designTime: true, validationLogger: null);
            steps.Add(new Step(id, migration, before, after));
            before = after;
        }
        return steps;
    }

    /// <summary>
    /// The statements of some steps, each with its lines in one order, so that two tables with the same
    /// columns in another order read the same. The first two migrations name their columns in the order
    /// the classes have them; the tools name them by the alphabet.
    /// </summary>
    private static string[] Statements(DbContext db, IEnumerable<MigrationOperation> operations, IModel? model) =>
        [.. db.GetService<IMigrationsSqlGenerator>().Generate([.. operations], model)
            .Select(command => string.Join('\n', command.CommandText
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.TrimEnd(','))
                .Order(StringComparer.Ordinal)))
            .Order(StringComparer.Ordinal)];

    [Fact]
    public async Task Every_migration_carries_the_model_it_leads_to()
    {
        await using var database = new DatabaseBeforeTheFirstMigration();
        await database.InitializeAsync();
        await using var db = database.CreateContext();
        var steps = Steps(db);
        Assert.NotEmpty(steps);

        // Without its designer file a migration leads to an empty model: "dotnet ef migrations remove"
        // would then write an empty snapshot, and the next "add" would create every table once more.
        var tables = 0;
        foreach (var step in steps)
        {
            var now = step.After.GetRelationalModel().Tables.Count();
            Assert.True(now >= tables && now > 0, $"{step.Id} leads to a model of {now} tables after one of {tables}.");
            tables = now;
        }

        // The last migration leads to the snapshot, and the snapshot is the model of today.
        var differ = db.GetService<IMigrationsModelDiffer>();
        var snapshot = db.GetService<IMigrationsAssembly>().ModelSnapshot!.Model;
        if (snapshot is IMutableModel mutable)
            snapshot = mutable.FinalizeModel();
        snapshot = db.GetService<IModelRuntimeInitializer>().Initialize(snapshot, designTime: true, validationLogger: null);
        Assert.False(differ.HasDifferences(steps[^1].After.GetRelationalModel(), snapshot.GetRelationalModel()));
        Assert.False(differ.HasDifferences(snapshot.GetRelationalModel(), db.GetService<IDesignTimeModel>().Model.GetRelationalModel()));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task The_steps_of_every_migration_are_the_steps_the_tools_write_for_its_model()
    {
        await using var database = new DatabaseBeforeTheFirstMigration();
        await database.InitializeAsync();
        await using var db = database.CreateContext();
        var differ = db.GetService<IMigrationsModelDiffer>();

        foreach (var step in Steps(db))
        {
            var before = step.Before?.GetRelationalModel();
            var after = step.After.GetRelationalModel();

            // There: what the comparison of the two models gives is what the migration does, apart from
            // its plain SQL. The order of the steps and of a table's columns is the migration's own.
            var written = step.Migration.UpOperations.Where(operation => operation is not SqlOperation);
            Assert.Equal(
                Statements(db, differ.GetDifferences(before, after), step.After),
                Statements(db, written, step.After));

            // Back: the same with the two models changed over. The comparison never removes a schema, so
            // the migration that makes the schema removes it itself, and no other does.
            var back = step.Migration.DownOperations.Where(operation => operation is not (SqlOperation or DropSchemaOperation));
            Assert.Equal(
                Statements(db, differ.GetDifferences(after, before), step.Before),
                Statements(db, back, step.Before));
            Assert.Equal(
                step.Migration.UpOperations.OfType<EnsureSchemaOperation>().Select(operation => operation.Name),
                step.Migration.DownOperations.OfType<DropSchemaOperation>().Select(operation => operation.Name));

            var plain = PlainSql.GetValueOrDefault(step.Id);
            Assert.Equal(
                (step.Id, plain.Up, plain.Down),
                (step.Id, step.Migration.UpOperations.OfType<SqlOperation>().Count(), step.Migration.DownOperations.OfType<SqlOperation>().Count()));
        }
    }

    [Fact]
    public async Task Every_migration_can_be_taken_back_and_leaves_the_database_as_it_was_before_it()
    {
        await using var database = new DatabaseBeforeTheFirstMigration();
        await database.InitializeAsync();
        await using var db = database.CreateContext();
        var migrator = db.GetService<IMigrator>();
        var ids = db.GetService<IMigrationsAssembly>().Migrations.Keys.ToArray();

        var empty = await DatabaseCatalog.ReadAsync(database.ConnectionString);
        Assert.DoesNotContain(empty, line => line.Contains(Schema, StringComparison.Ordinal));

        // One migration at a time: there, back, and there again. Back must give the database of before,
        // object for object, and there again the database of after.
        var before = empty;
        for (var i = 0; i < ids.Length; i++)
        {
            await migrator.MigrateAsync(ids[i]);
            var after = await DatabaseCatalog.ReadAsync(database.ConnectionString);
            Assert.NotEqual(before, after);

            await migrator.MigrateAsync(i == 0 ? Migration.InitialDatabase : ids[i - 1]);
            Assert.Equal(before, await DatabaseCatalog.ReadAsync(database.ConnectionString));

            await migrator.MigrateAsync(ids[i]);
            Assert.Equal(after, await DatabaseCatalog.ReadAsync(database.ConnectionString));
            before = after;
        }
        Assert.Equal(ids, await db.Database.GetAppliedMigrationsAsync());

        // All of them back at once: no table, index, type, function or trigger of the plugin is left, and
        // not its schema either. What stays is the empty history table, which Entity Framework keeps.
        await migrator.MigrateAsync(Migration.InitialDatabase);
        Assert.Equal(empty, await DatabaseCatalog.ReadAsync(database.ConnectionString));
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync());
        Assert.Equal(0L, await database.ScalarAsync<long>(
            $"SELECT count(*) FROM pg_namespace WHERE nspname = '{Schema}'"));

        // And the plugin installs again on what is left.
        await migrator.MigrateAsync();
        Assert.Equal(before, await DatabaseCatalog.ReadAsync(database.ConnectionString));
    }

    [Fact]
    public async Task The_migrations_build_the_database_the_model_describes()
    {
        // One database through the migrations, one made from the model alone, the way Entity Framework
        // creates tables without any migration. They must hold the same objects.
        await using var migrated = new TestDatabase();
        await migrated.InitializeAsync();
        await using var modelled = new DatabaseBeforeTheFirstMigration();
        await modelled.InitializeAsync();
        await using (var db = modelled.CreateContext())
            await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

        var byMigrations = await DatabaseCatalog.ReadAsync(migrated.ConnectionString);
        var byModel = await DatabaseCatalog.ReadAsync(modelled.ConnectionString);

        // The model cannot describe what the migrations make in plain SQL. Only that may be missing.
        static bool IsPlainSql(string line) => MadeByPlainSql.Any(name => line.Contains(name, StringComparison.Ordinal));
        Assert.DoesNotContain(byModel, IsPlainSql);
        var plain = byMigrations.Where(IsPlainSql).ToArray();
        Assert.Contains(plain, line => line.StartsWith("type ", StringComparison.Ordinal) && line.Contains("\"ClaimText\" r", StringComparison.Ordinal));
        Assert.Contains(plain, line => line.StartsWith("constraint ", StringComparison.Ordinal) && line.Contains(ExchangePayDbContext.ClaimExclusion, StringComparison.Ordinal) && line.Contains("EXCLUDE USING gist", StringComparison.Ordinal));
        Assert.Contains(plain, line => line.StartsWith("function ", StringComparison.Ordinal) && line.Contains("\"RefuseRowChange\"()", StringComparison.Ordinal));
        Assert.Equal(2, plain.Count(line => line.StartsWith("trigger ", StringComparison.Ordinal)));
        Assert.Equal(3, plain.Count(line => line.StartsWith("index ", StringComparison.Ordinal)));
        Assert.Contains(plain, line => line.StartsWith("index ", StringComparison.Ordinal) && line.Contains(ExchangePayDbContext.PayoutTxIdIndex, StringComparison.Ordinal) && line.Contains("lower(", StringComparison.Ordinal));
        Assert.Contains(plain, line => line.StartsWith("index ", StringComparison.Ordinal) && line.Contains(ExchangePayDbContext.StepTxIdIndex, StringComparison.Ordinal) && line.Contains("lower(", StringComparison.Ordinal));
        Assert.Equal(1, plain.Count(line => line.StartsWith("constraint ", StringComparison.Ordinal)));
        Assert.DoesNotContain(plain, line => line.StartsWith("column ", StringComparison.Ordinal) || line.StartsWith("schema ", StringComparison.Ordinal) || line.StartsWith("sequence ", StringComparison.Ordinal));

        // A column a later migration adds to a table with rows gets a value for those rows, and that
        // value stays as the column's default: "dotnet ef migrations add" writes it so. A table made from
        // the model has no such default. That is the one difference, and only a column that must have a
        // value can show it.
        static string WithoutDefault(string line) => line.StartsWith("column ", StringComparison.Ordinal) ? line[..line.IndexOf(" default=", StringComparison.Ordinal)] : line;
        Assert.Equal(byModel.Select(WithoutDefault), byMigrations.Where(line => !IsPlainSql(line)).Select(WithoutDefault));

        var defaults = byMigrations.Except(byModel, StringComparer.Ordinal).Where(line => !IsPlainSql(line)).ToArray();
        Assert.All(defaults, line =>
        {
            Assert.StartsWith("column ", line);
            Assert.Contains(" null=NO ", line);
            Assert.DoesNotContain(" default=-", line);
        });
        Assert.All(byModel.Except(byMigrations, StringComparer.Ordinal), line => Assert.EndsWith(" default=-", line));
    }
}
