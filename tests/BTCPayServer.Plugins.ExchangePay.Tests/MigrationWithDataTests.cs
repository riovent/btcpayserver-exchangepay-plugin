using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using ExchangePay.Core.Reservations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// A server that ran the first version has rows in every table. The migration that adds settlement and
/// payouts must go through on such a database and leave every one of those rows as it was.
/// </summary>
public sealed class MigrationWithDataTests(MigrationWithDataTests.DatabaseOfTheFirstVersion database)
    : IClassFixture<MigrationWithDataTests.DatabaseOfTheFirstVersion>
{
    private const string Schema = ExchangePayConstants.DatabaseSchema;
    private const string First = "20261213000000_Init";
    private const string Second = "20261214000000_SettlementAndPayouts";
    private const string Third = "20261214120000_SettlementLedgerSweep";
    private const string Fourth = "20261215000000_StepPriceBeforeSend";
    private const string Fifth = "20261216100000_ListPages";
    private const string Sixth = "20261216124450_AccountCatalogues";
    private const string Seventh = "20261216135354_CreditedSince";
    private const string Eighth = "20261216161001_PayoutReportedAmount";
    private const string Ninth = "20261216185552_MoneyTableIndexes";
    private const string Tenth = "20261216193220_DepositIdIndex";
    private const string Eleventh = "20261217070610_GiftCards";
    private const string Twelfth = "20261217111110_GiftCardDecisions";

    /// <summary>A database as the first version left it: only its one migration was applied.</summary>
    public sealed class DatabaseOfTheFirstVersion : TestDatabase
    {
        protected override string? LastMigration => First;
    }

    [Fact]
    public async Task The_migration_applies_to_a_database_that_holds_rows_of_every_older_table()
    {
        await using (var db = database.CreateContext())
        {
            Assert.Equal([First], await db.Database.GetAppliedMigrationsAsync());
            Assert.Equal([Second, Third, Fourth, Fifth, Sixth, Seventh, Eighth, Ninth, Tenth, Eleventh, Twelfth], await db.Database.GetPendingMigrationsAsync());
        }
        Assert.Equal(0L, await database.ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = '{Schema}' AND table_name = 'SettlementPools'"));

        // The rows are written as SQL: the model of today already has the new columns, the tables of the
        // first version do not.
        var s = $"\"{Schema}\"";
        const string stored = """[{"asset":"USDT","chain":"TRX","networkId":"tron","minDeposit":1}]""";
        await database.ExecuteAsync($"""
            INSERT INTO {s}."Accounts" ("Id", "StoreId", "Exchange", "Region", "Country", "Label", "Role", "Enabled", "Priority",
                "Credentials", "AccountUid", "AccountKey", "WebhookToken", "WebhookSecret", "Catalogue", "CatalogueAt", "LastReadAt",
                "LastUsedAt", "LastError", "LastErrorAt", "AuthFailedAt", "CreatedAt")
            VALUES
                ('a1', 'store', 'binance', NULL, 'DE', 'Shop', 'Receive', true, 1, 'protected-1', 'uid-1', 'binance:uid-1', 'token',
                 'secret', '{stored}', '2026-03-01T12:00:00Z', '2026-03-01T12:00:00Z', '2026-03-01T12:00:00Z', NULL, NULL, NULL, '2026-02-01T08:00:00Z'),
                ('a2', 'store', 'kraken', 'eu', NULL, 'Savings', 'Main', false, 2, 'protected-2', NULL, 'kraken:fingerprint', NULL,
                 NULL, NULL, NULL, NULL, NULL, 'the key was rejected', '2026-03-01T12:00:00Z', '2026-03-01T12:00:00Z', '2026-02-02T08:00:00Z');

            INSERT INTO {s}."Reservations" ("Id", "StoreId", "InvoiceId", "PaymentMethodId", "AccountId", "AccountKey", "Asset",
                "NetworkId", "Chain", "Address", "Memo", "Mode", "Scope", "ClaimNetworkId", "ClaimAmount", "BucketKey", "LockKey",
                "Active", "AmountSlot", "ExpectedAmount", "TolerancePercent", "From", "ReleaseAt", "ReleasedAt", "LateUntil", "CreatedAt")
            VALUES
                ('r1', 'store', 'invoice-1', 'USDT-EXCHANGEPAY', 'a1', 'binance:uid-1', 'USDT', 'tron', 'TRX', 'address-1', NULL,
                 '{MatchMode.ExactAmount}', '{LockScope.Network}', 'tron', 12.340000000000000001, 'binance:uid-1|USDT', 'binance:uid-1|USDT|tron|12.34',
                 true, 3, 12.340000000000000001, 0.5, '2026-03-01T12:00:00Z', '2026-03-01T12:25:00Z', NULL, '2026-03-02T12:00:00Z', '2026-03-01T12:00:00Z'),
                ('r2', 'store', 'invoice-2', 'USDT-EXCHANGEPAY', 'a1', 'binance:uid-1', 'USDT', 'tron', 'TRX', 'address-1', NULL,
                 '{MatchMode.ExactAmount}', '{LockScope.Network}', 'tron', 7.5, 'binance:uid-1|USDT', 'binance:uid-1|USDT|tron|7.5',
                 false, 1, 7.5, 0.5, '2026-02-01T12:00:00Z', '2026-02-01T12:25:00Z', '2026-02-01T12:25:00Z', '2026-02-02T12:00:00Z', '2026-02-01T12:00:00Z');

            INSERT INTO {s}."Deposits" ("Id", "AccountId", "AccountKey", "DepositId", "Asset", "NetworkId", "Chain", "Amount", "Fee",
                "State", "RawStatus", "IsInternal", "TxId", "Address", "Memo", "Sender", "Timestamp", "FirstSeen", "LastSeen",
                "Attribution", "Reason", "ReservationId", "StoreId", "InvoiceId", "PaymentMethodId", "PaymentId", "PaymentStatus",
                "AssignedManually", "SetAsideAt")
            VALUES
                ('d1', 'a1', 'binance:uid-1', 'x1', 'USDT', 'tron', 'TRX', 7.5, 0, '{DepositState.Settled}', 'SUCCESS', false, 'tx-1',
                 'address-1', NULL, NULL, '2026-02-01T12:05:00Z', '2026-02-01T12:05:10Z', '2026-02-01T12:10:00Z', '{AttributionKind.Matched}',
                 'the amount fits', 'r2', 'store', 'invoice-2', 'USDT-EXCHANGEPAY', 'payment-1', 'Settled', false, NULL),
                ('d2', 'a1', 'binance:uid-1', 'x2', 'USDT', 'tron', 'TRX', 12.340000000000000001, NULL, '{DepositState.Pending}', 'PENDING',
                 false, 'tx-2', 'address-1', NULL, NULL, '2026-03-01T12:05:00Z', '2026-03-01T12:05:10Z', '2026-03-01T12:05:10Z',
                 '{AttributionKind.Matched}', 'the amount fits', 'r1', 'store', 'invoice-1', 'USDT-EXCHANGEPAY', NULL, NULL, false, NULL),
                ('d3', 'a1', 'binance:uid-1', 'x3', 'BTC', NULL, NULL, 0.01, NULL, '{DepositState.Settled}', 'SUCCESS', false, NULL, NULL,
                 NULL, NULL, '2026-03-01T13:00:00Z', '2026-03-01T13:00:10Z', '2026-03-01T13:00:10Z', '{AttributionKind.Unmatched}',
                 'no invoice asked for it', NULL, NULL, NULL, NULL, NULL, NULL, false, '2026-03-01T14:00:00Z');

            INSERT INTO {s}."AddressCache" ("AccountId", "Asset", "Chain", "NetworkId", "Address", "Memo", "FetchedAt")
            VALUES ('a1', 'USDT', 'TRX', 'tron', 'address-1', NULL, '2026-03-01T12:00:00Z');
            """);
        await database.ExecuteAsync(
            "INSERT INTO " + s + ".\"StoreSettings\" (\"StoreId\", \"Settings\") VALUES ('store', '{\"Mode\": \"ExactAmount\"}')");

        await using (var db = database.CreateContext())
            await db.Database.MigrateAsync();

        await using (var db = database.CreateContext())
        {
            Assert.Equal([First, Second, Third, Fourth, Fifth, Sixth, Seventh, Eighth, Ninth, Tenth, Eleventh, Twelfth], await db.Database.GetAppliedMigrationsAsync());
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.False(db.Database.HasPendingModelChanges());

            // Every row is still there and says what it said.
            var accounts = await db.Accounts.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
            Assert.Equal(["a1", "a2"], accounts.Select(a => a.Id));
            Assert.Equal(["protected-1", "protected-2"], accounts.Select(a => a.Credentials));
            Assert.Equal([AccountRole.Receive, AccountRole.Main], accounts.Select(a => a.Role));
            // The list the first account had is in the table of the lists now and says what it said. The
            // second account had none, and has no row.
            var list = Assert.Single(await db.AccountCatalogues.AsNoTracking().ToListAsync());
            Assert.Equal(("a1", 1L), (list.AccountId, list.Stamp));
            var network = Assert.Single(AccountCatalogues.Parse(list.Networks));
            Assert.Equal(("USDT", "TRX", "tron", 1m), (network.Asset, network.Chain, network.NetworkId, network.MinDeposit));
            Assert.Equal(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), accounts[0].CatalogueAt);
            Assert.Equal("the key was rejected", accounts[1].LastError);
            // No account that was there before may sell, withdraw or pay payouts: a person has to say so.
            Assert.All(accounts, account =>
            {
                Assert.False(account.MayTrade);
                Assert.False(account.MayWithdraw);
                Assert.False(account.PayPayouts);
                Assert.Null(account.SettlementTarget);
                Assert.Null(account.ForwardNetworks);
                Assert.Null(account.Capabilities);
                Assert.Null(account.CapabilitiesAt);
                Assert.Null(account.KeyChangedAt);
                Assert.Null(account.MoneyKeyRefusedAt);
                // Nor does one take gift cards: that too waits for a person.
                Assert.False(account.TakeGiftCards);
            });

            var reservations = await db.Reservations.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
            Assert.Equal(["r1", "r2"], reservations.Select(r => r.Id));
            Assert.Equal([true, false], reservations.Select(r => r.Active));
            Assert.Equal(12.340000000000000001m, reservations[0].ClaimAmount);

            var deposits = await db.Deposits.AsNoTracking().OrderBy(d => d.Id).ToListAsync();
            Assert.Equal(["d1", "d2", "d3"], deposits.Select(d => d.Id));
            Assert.Equal([7.5m, 12.340000000000000001m, 0.01m], deposits.Select(d => d.Amount));
            Assert.Equal(["payment-1", null, null], deposits.Select(d => d.PaymentId));
            // No deposit from before is in a pool: the ledger starts when settlement is switched on.
            Assert.All(deposits, deposit => Assert.Null(deposit.SettlementCounted));
            // Nor has one a time at which it was seen credited: only a read gives a deposit that time.
            Assert.All(deposits, deposit => Assert.Null(deposit.CreditedSeenAt));
            // Each of them is a deposit the exchange listed, so none is kept out of a ledger for good.
            Assert.All(deposits, deposit => Assert.False(deposit.OutsideLedger));

            Assert.Equal("address-1", (await db.AddressCache.AsNoTracking().SingleAsync()).Address);
            Assert.Contains("ExactAmount", (await db.StoreSettings.AsNoTracking().SingleAsync()).Settings);

            // The new tables are there and empty, and nothing made an installation id yet.
            foreach (var table in TestDatabase.SettlementTables)
                Assert.Equal(0L, await database.ScalarAsync<long>($"SELECT count(*) FROM {s}.\"{table}\""));
        }

        // What the first version guarded is still guarded: a second active claim on the same amount.
        var refused = await Assert.ThrowsAsync<PostgresException>(() => database.ExecuteAsync($"""
            INSERT INTO {s}."Reservations" ("Id", "StoreId", "InvoiceId", "PaymentMethodId", "AccountId", "AccountKey", "Asset",
                "NetworkId", "Chain", "Mode", "Scope", "ClaimNetworkId", "ClaimAmount", "BucketKey", "LockKey", "Active", "AmountSlot",
                "TolerancePercent", "From", "ReleaseAt", "LateUntil", "CreatedAt")
            VALUES ('r3', 'store', 'invoice-3', 'USDT-EXCHANGEPAY', 'a1', 'binance:uid-1', 'USDT', 'tron', 'TRX',
                '{MatchMode.ExactAmount}', '{LockScope.Network}', 'tron', 12.340000000000000001, 'binance:uid-1|USDT', 'another key',
                true, 4, 0.5, '2026-03-01T12:00:00Z', '2026-03-01T12:25:00Z', '2026-03-02T12:00:00Z', '2026-03-01T12:00:00Z')
            """));
        Assert.Equal(PostgresErrorCodes.ExclusionViolation, refused.SqlState);
        Assert.Equal(ExchangePayDbContext.ClaimExclusion, refused.ConstraintName);

        // And the migrated database takes the new rows.
        await using (var db = database.CreateContext())
        {
            db.SettlementPools.Add(new SettlementPoolData { Id = "p1", StoreId = "store", AccountKey = "binance:uid-1", Asset = "USDT", Available = 7.5m, UpdatedAt = TestHost.Start });
            var counted = await db.Deposits.SingleAsync(d => d.Id == "d1");
            counted.SettlementCounted = counted.Amount;
            await db.SaveChangesAsync();
        }
        Assert.Equal(7.5m, await database.ScalarAsync<decimal>($"SELECT \"SettlementCounted\" FROM {s}.\"Deposits\" WHERE \"Id\" = 'd1'"));
    }
}
