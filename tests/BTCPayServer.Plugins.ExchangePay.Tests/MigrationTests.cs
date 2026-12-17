using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Reservations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

public sealed class MigrationTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Schema = ExchangePayConstants.DatabaseSchema;

    [Fact]
    public async Task Migrations_create_every_table_in_the_plugins_schema()
    {
        await using var db = database.CreateContext();
        var tables = await db.Database
            .SqlQuery<string>($"SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_schema = {Schema}")
            .ToListAsync();

        foreach (var table in new[] { "Accounts", "AccountCatalogues", "Reservations", "Deposits", "AddressCache", "StoreSettings" }.Concat(TestDatabase.SettlementTables))
            Assert.Contains(table, tables);
    }

    [Fact]
    public async Task The_migrations_apply_to_an_empty_database_in_their_order()
    {
        await using var db = database.CreateContext();
        Assert.Equal(["20261213000000_Init", "20261214000000_SettlementAndPayouts", "20261214120000_SettlementLedgerSweep",
                "20261215000000_StepPriceBeforeSend", "20261216100000_ListPages", "20261216124450_AccountCatalogues",
                "20261216135354_CreditedSince", "20261216161001_PayoutReportedAmount", "20261216185552_MoneyTableIndexes",
                "20261216193220_DepositIdIndex", "20261217070610_GiftCards", "20261217111110_GiftCardDecisions"],
            await db.Database.GetAppliedMigrationsAsync());
    }

    [Fact]
    public async Task The_migrations_create_every_column_the_model_describes_and_no_other()
    {
        // The tools write a migration, and a person may amend it afterwards. The_model_matches_the_migrations
        // holds the snapshot against the model. This holds against the model what the migrations really
        // create: every column, its type, and whether it may be empty.
        await using var db = database.CreateContext();
        var described = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entity in db.Model.GetEntityTypes())
        foreach (var property in entity.GetProperties())
            described.Add($"{entity.GetTableName()}.{property.GetColumnName()} {property.GetColumnType()} {(property.IsColumnNullable() ? "null" : "not null")}");

        var created = new SortedSet<string>(StringComparer.Ordinal);
        await using (var connection = new NpgsqlConnection(database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT table_name, column_name, data_type, is_nullable FROM information_schema.columns " +
                $"WHERE table_schema = '{Schema}' AND table_name <> '{ExchangePayConstants.MigrationsHistoryTable}'",
                connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                created.Add($"{reader.GetString(0)}.{reader.GetString(1)} {reader.GetString(2)} {(reader.GetString(3) == "YES" ? "null" : "not null")}");
        }

        Assert.Equal(described, created);
    }

    [Fact]
    public async Task The_migrations_create_every_check_of_the_model_and_the_triggers_it_cannot_describe()
    {
        await using var db = database.CreateContext();
        // The model a running server reads from keeps no checks; the one migrations are compared with does.
        var described = db.GetService<IDesignTimeModel>().Model.GetEntityTypes()
            .SelectMany(t => t.GetCheckConstraints()).Select(c => c.Name!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal([ExchangePayDbContext.PoolAvailableOrShortfallCheck, ExchangePayDbContext.PoolNotNegativeCheck], described);

        var checks = await db.Database
            .SqlQuery<string>($"SELECT c.conname::text AS \"Value\" FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace WHERE n.nspname = {Schema} AND c.contype = 'c'")
            .ToListAsync();
        Assert.Equal(described, checks.Order(StringComparer.Ordinal));

        // A trigger is SQL of the migration only, like the exclusion constraint of the reservations.
        var triggers = await db.Database
            .SqlQuery<string>($"SELECT t.tgname::text AS \"Value\" FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = {Schema} AND NOT t.tgisinternal")
            .ToListAsync();
        Assert.Equal([ExchangePayDbContext.DecisionsKeptTrigger, ExchangePayDbContext.EntriesKeptTrigger], triggers.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_indexes_that_guard_money_name_the_states_as_they_are_stored()
    {
        // The conditions are SQL and name states by the text they are stored under. A state that is added
        // or renamed later has to be put into one of the two lists of its table, here and in the index:
        // an open run the index does not know could get a second run beside it.
        SettlementRunState[] openRuns = [SettlementRunState.AwaitingApproval, SettlementRunState.Ready, SettlementRunState.Running, SettlementRunState.NeedsPerson];
        SettlementRunState[] endedRuns = [SettlementRunState.Done, SettlementRunState.Failed, SettlementRunState.Cancelled];
        Assert.Equal(Enum.GetValues<SettlementRunState>().Order(), openRuns.Concat(endedRuns).Order());
        Assert.Equal($"(\"State\" = ANY (ARRAY[{Quoted(openRuns)}]))", await ConditionOfAsync(ExchangePayDbContext.OpenRunIndex));

        // A payout may get a new withdrawal only after rows that say nothing left the account.
        PayoutWithdrawalState[] nothingLeft =
        [
            PayoutWithdrawalState.Refused, PayoutWithdrawalState.Failed, PayoutWithdrawalState.NotSent,
            PayoutWithdrawalState.TakenBack, PayoutWithdrawalState.Duplicate
        ];
        PayoutWithdrawalState[] mayHaveLeft =
        [
            PayoutWithdrawalState.Created, PayoutWithdrawalState.Queued, PayoutWithdrawalState.Sending,
            PayoutWithdrawalState.Accepted, PayoutWithdrawalState.Unknown, PayoutWithdrawalState.Completed
        ];
        Assert.Equal(Enum.GetValues<PayoutWithdrawalState>().Order(), nothingLeft.Concat(mayHaveLeft).Order());
        Assert.Equal($"(\"State\" <> ALL (ARRAY[{Quoted(nothingLeft)}]))", await ConditionOfAsync(ExchangePayDbContext.OpenPayoutIndex));

        ArrivalState[] lookedFor = [ArrivalState.Waiting, ArrivalState.Overdue];
        Assert.Equal($"(\"ArrivalState\" = ANY (ARRAY[{Quoted(lookedFor)}]))", await ConditionOfAsync("IX_SettlementRuns_ArrivalState"));

        Assert.Equal("(\"StepId\" IS NOT NULL)", await ConditionOfAsync(ExchangePayDbContext.StepEntryIndex));
        Assert.Equal("(\"PayoutWithdrawalId\" IS NOT NULL)", await ConditionOfAsync(ExchangePayDbContext.PayoutEntryIndex));
        Assert.Equal("(\"ArrivalDepositId\" IS NOT NULL)", await ConditionOfAsync(ExchangePayDbContext.ArrivalIndex));
        Assert.Equal("(\"ReplacedAt\" IS NULL)", await ConditionOfAsync(ExchangePayDbContext.CurrentDestinationIndex));
        Assert.Equal("(\"LiftedAt\" IS NULL)", await ConditionOfAsync(ExchangePayDbContext.OpenPauseIndex));

        // A gift card's code may be sent again only after rows that say it was not redeemed.
        GiftCardRedemptionState[] mayBeRedeemed =
        [
            GiftCardRedemptionState.Sending, GiftCardRedemptionState.Unknown, GiftCardRedemptionState.Undecided, GiftCardRedemptionState.Redeemed
        ];
        GiftCardRedemptionState[] notRedeemed = [GiftCardRedemptionState.Refused, GiftCardRedemptionState.NotRedeemed];
        Assert.Equal(Enum.GetValues<GiftCardRedemptionState>().Order(), mayBeRedeemed.Concat(notRedeemed).Order());
        Assert.Equal($"(\"State\" = ANY (ARRAY[{Quoted(mayBeRedeemed)}]))", await ConditionOfAsync(ExchangePayDbContext.OpenGiftCardIndex));
        // The service asks the same of a row before it sends a code as the index asks of it.
        var mayHaveCredited = GiftCardPayments.MayHaveCredited.Compile();
        Assert.All(Enum.GetValues<GiftCardRedemptionState>(), state => Assert.Equal(mayBeRedeemed.Contains(state), mayHaveCredited(new GiftCardRedemptionData
        {
            Id = "entry", StoreId = "store", InvoiceId = "invoice", AccountId = "account", AccountKey = "exchange:uid", CodeHash = "digest", CodeHint = "",
            State = state
        })));
        // The lookups take the entries whose code was sent and whose outcome nobody knows.
        GiftCardRedemptionState[] lookedUp = [GiftCardRedemptionState.Sending, GiftCardRedemptionState.Unknown];
        Assert.Equal($"(\"State\" = ANY (ARRAY[{Quoted(lookedUp)}]))", await ConditionOfAsync(ExchangePayDbContext.LookedUpGiftCardIndex));
    }

    private static string Quoted<T>(IEnumerable<T> states) where T : struct, Enum =>
        string.Join(", ", states.Select(state => $"'{state}'"));

    [Fact]
    public async Task Migrations_are_recorded_in_the_plugins_own_history_table()
    {
        await using var db = database.CreateContext();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        Assert.NotEmpty(applied);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());

        var historyTables = await database.ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.tables WHERE table_name = '{ExchangePayConstants.MigrationsHistoryTable}'");
        Assert.Equal(1L, historyTables);
        // BTCPay Server's own history table is not touched: a plugin keeps its migrations apart.
        var defaultHistory = await database.ScalarAsync<long>(
            "SELECT count(*) FROM information_schema.tables WHERE table_name = '__EFMigrationsHistory'");
        Assert.Equal(0L, defaultHistory);
    }

    [Fact]
    public async Task The_model_matches_the_migrations()
    {
        await using var db = database.CreateContext();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task The_migrations_create_every_index_the_model_describes_and_no_other()
    {
        // The model and its snapshot can agree while a migration that was amended by hand creates
        // something else. What counts is what the database has after the migrations ran.
        await using var db = database.CreateContext();
        var described = db.Model.GetEntityTypes().SelectMany(t => t.GetIndexes())
            .ToDictionary(i => i.GetDatabaseName()!, i => (i.IsUnique, Partial: i.GetFilter() is not null), StringComparer.Ordinal);

        var created = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var connection = new NpgsqlConnection(database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"SELECT indexname, indexdef FROM pg_indexes WHERE schemaname = '{Schema}' AND tablename <> '{ExchangePayConstants.MigrationsHistoryTable}'",
                connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                created[reader.GetString(0)] = reader.GetString(1);
        }
        // Primary keys are not indexes of the model, and the exclusion constraint is SQL the model cannot describe.
        foreach (var name in created.Keys.Where(n => n.StartsWith("PK_", StringComparison.Ordinal) || n == ExchangePayDbContext.ClaimExclusion).ToArray())
            created.Remove(name);
        // Neither can it describe an index over a text in small letters: the two over transaction ids are
        // SQL of their migration, and are what they are named for.
        foreach (var name in new[] { ExchangePayDbContext.PayoutTxIdIndex, ExchangePayDbContext.StepTxIdIndex })
        {
            Assert.True(created.Remove(name, out var definition), name);
            Assert.Contains("(lower(\"TxId\"))", definition);
            Assert.StartsWith("CREATE INDEX", definition);
        }

        Assert.Equal(described.Keys.Order(StringComparer.Ordinal), created.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, index) in described)
        {
            Assert.Equal(index.IsUnique, created[name].StartsWith("CREATE UNIQUE INDEX", StringComparison.Ordinal));
            Assert.Equal(index.Partial, created[name].Contains(" WHERE ", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task The_indexes_over_a_few_deposits_say_which_deposits_they_hold()
    {
        var unfinished = await ConditionOfAsync(ExchangePayDbContext.UnfinishedIndex);

        // Every state the exchange has not finished, by the name it is stored under: a state that is added
        // later has to be added to the index as well, or the watcher's list goes through the table again.
        var open = Enum.GetValues<DepositState>().Where(s => !DepositService.IsFinal(s)).ToArray();
        Assert.Equal([DepositState.Pending, DepositState.Processing, DepositState.Held], open);
        var states = "\"State\" = ANY (ARRAY[" + string.Join(", ", open.Select(s => $"'{s}'")) + "])";
        // And the deposits the exchange did finish whose payment on record does not say so yet. A payment
        // that was never written has no status, which is why each comparison also names the empty one:
        // that is how the question is sent, and PostgreSQL uses the index only for the same words.
        Assert.Equal(
            "((\"InvoiceId\" IS NOT NULL) AND ((" + states + ") OR ((\"PaymentId\" IS NOT NULL) AND " +
            "(((\"State\" = 'Settled') AND ((\"PaymentStatus\" <> 'Settled') OR (\"PaymentStatus\" IS NULL))) OR " +
            "((\"State\" = 'Failed') AND ((\"PaymentStatus\" <> 'Unaccounted') OR (\"PaymentStatus\" IS NULL)))))))",
            unfinished);
        Assert.Equal(nameof(RecordedPaymentStatus.Settled), DepositPaymentMapping.ToPaymentStatus(DepositState.Settled).ToString());
        Assert.Equal(nameof(RecordedPaymentStatus.Unaccounted), DepositPaymentMapping.ToPaymentStatus(DepositState.Failed).ToString());

        Assert.Equal("((\"InvoiceId\" IS NOT NULL) AND (\"PaymentId\" IS NULL))", await ConditionOfAsync(ExchangePayDbContext.PaymentOwedIndex));
        Assert.Equal("((\"InvoiceId\" IS NULL) AND (\"SetAsideAt\" IS NULL))", await ConditionOfAsync(ExchangePayDbContext.UndecidedIndex));

        // The ledger's sweep: what a counted deposit is, apart from the store's ledger start, by the
        // names its state and its payment's status are stored under. Money that was credited to a wallet
        // the sales do not sell from is never counted.
        Assert.Equal(
            "((\"SettlementCounted\" IS NULL) AND (\"InvoiceId\" IS NOT NULL) AND (\"PaymentId\" IS NOT NULL) AND " +
            "(\"State\" = 'Settled') AND (\"PaymentStatus\" = 'Settled') AND (\"Amount\" > (0)::numeric) AND (NOT \"OutsideLedger\"))",
            await ConditionOfAsync(ExchangePayDbContext.UncountedIndex));
        Assert.Equal(
            "((\"SettlementCounted\" IS NOT NULL) AND ((\"InvoiceId\" IS NULL) OR (\"PaymentId\" IS NULL) OR " +
            "(\"State\" <> 'Settled') OR (\"PaymentStatus\" IS NULL) OR (\"PaymentStatus\" <> 'Settled') OR " +
            "(\"SettlementCounted\" <> \"Amount\") OR \"OutsideLedger\"))",
            await ConditionOfAsync(ExchangePayDbContext.MiscountedIndex));
    }

    /// <summary>The condition of an index over a part of a table, as PostgreSQL holds it, without the types it adds to each text.</summary>
    private async Task<string> ConditionOfAsync(string index)
    {
        var definition = await database.ScalarAsync<string>(
            $"SELECT indexdef FROM pg_indexes WHERE schemaname = '{Schema}' AND indexname = '{index}'");
        const string where = " WHERE ";
        return definition[(definition.IndexOf(where, StringComparison.Ordinal) + where.Length)..].Replace("::text", "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Migrating_again_changes_nothing()
    {
        await using var db = database.CreateContext();
        var before = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        await db.Database.MigrateAsync();
        Assert.Equal(before, (await db.Database.GetAppliedMigrationsAsync()).ToArray());
    }

    [Fact]
    public async Task The_claim_index_is_unique_among_active_reservations_only()
    {
        var definition = await database.ScalarAsync<string>(
            $"SELECT indexdef FROM pg_indexes WHERE schemaname = '{Schema}' AND tablename = 'Reservations' AND indexdef LIKE '%\"LockKey\"%'");

        Assert.Contains("UNIQUE", definition);
        Assert.Contains("WHERE \"Active\"", definition);
    }

    [Fact]
    public async Task A_deposit_is_stored_once_per_exchange_account()
    {
        await database.ResetAsync();
        await using var db = database.CreateContext();
        db.Deposits.Add(NewDeposit("binance:1", "d1"));
        db.Deposits.Add(NewDeposit("binance:2", "d1"));
        await db.SaveChangesAsync();

        db.Deposits.Add(NewDeposit("binance:1", "d1"));
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [Fact]
    public async Task Text_enums_amounts_and_times_survive_a_round_trip()
    {
        await database.ResetAsync();
        var from = new DateTimeOffset(2026, 3, 1, 12, 0, 0, 123, TimeSpan.Zero);
        await using (var db = database.CreateContext())
        {
            db.Reservations.Add(new ReservationData
            {
                Id = "r1",
                StoreId = "store",
                InvoiceId = "invoice",
                PaymentMethodId = "USDT-EXCHANGEPAY",
                AccountId = "account",
                AccountKey = "binance:1",
                Asset = "USDT",
                NetworkId = "tron",
                Chain = "TRX",
                Mode = MatchMode.ExactAmount,
                Scope = LockScope.Network,
                ClaimNetworkId = "tron",
                ClaimAmount = 12.340000000000000001m,
                BucketKey = "binance:1|USDT",
                LockKey = "binance:1|USDT|tron|12.34",
                Active = true,
                AmountSlot = 3,
                ExpectedAmount = 12.340000000000000001m,
                TolerancePercent = 0.5m,
                From = from,
                ReleaseAt = from.AddMinutes(25),
                LateUntil = from.AddHours(24),
                CreatedAt = from
            });
            await db.SaveChangesAsync();
        }

        await using (var db = database.CreateContext())
        {
            var row = await db.Reservations.AsNoTracking().SingleAsync();
            Assert.Equal(MatchMode.ExactAmount, row.Mode);
            Assert.Equal(LockScope.Network, row.Scope);
            Assert.Equal(12.340000000000000001m, row.ClaimAmount);
            Assert.Equal(from, row.From);
            Assert.Null(row.ReleasedAt);
        }
        var mode = await database.ScalarAsync<string>($"SELECT \"Mode\" FROM \"{Schema}\".\"Reservations\"");
        Assert.Equal("ExactAmount", mode);
    }

    private static DepositData NewDeposit(string accountKey, string depositId) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        AccountId = "account",
        AccountKey = accountKey,
        DepositId = depositId,
        Asset = "USDT",
        Amount = 1m,
        RawStatus = "ok",
        Timestamp = TestHost.Start,
        FirstSeen = TestHost.Start,
        LastSeen = TestHost.Start
    };
}
