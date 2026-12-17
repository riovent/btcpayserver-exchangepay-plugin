using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.ExchangePay.Data.Migrations
{
    public partial class Init : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.CreateTable(
                name: "Accounts",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    StoreId = table.Column<string>(type: "text", nullable: false),
                    Exchange = table.Column<string>(type: "text", nullable: false),
                    Region = table.Column<string>(type: "text", nullable: true),
                    Country = table.Column<string>(type: "text", nullable: true),
                    Label = table.Column<string>(type: "text", nullable: false),
                    Role = table.Column<string>(type: "text", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Priority = table.Column<int>(type: "integer", nullable: false),
                    Credentials = table.Column<string>(type: "text", nullable: false),
                    AccountUid = table.Column<string>(type: "text", nullable: true),
                    AccountKey = table.Column<string>(type: "text", nullable: false),
                    WebhookToken = table.Column<string>(type: "text", nullable: true),
                    WebhookSecret = table.Column<string>(type: "text", nullable: true),
                    Catalogue = table.Column<string>(type: "jsonb", nullable: true),
                    CatalogueAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastReadAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastUsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "text", nullable: true),
                    LastErrorAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AuthFailedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Accounts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AddressCache",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    AccountId = table.Column<string>(type: "text", nullable: false),
                    Asset = table.Column<string>(type: "text", nullable: false),
                    Chain = table.Column<string>(type: "text", nullable: false),
                    NetworkId = table.Column<string>(type: "text", nullable: false),
                    Address = table.Column<string>(type: "text", nullable: false),
                    Memo = table.Column<string>(type: "text", nullable: true),
                    FetchedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AddressCache", x => new { x.AccountId, x.Asset, x.Chain });
                });

            migrationBuilder.CreateTable(
                name: "Deposits",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    AccountId = table.Column<string>(type: "text", nullable: false),
                    AccountKey = table.Column<string>(type: "text", nullable: false),
                    DepositId = table.Column<string>(type: "text", nullable: false),
                    Asset = table.Column<string>(type: "text", nullable: false),
                    NetworkId = table.Column<string>(type: "text", nullable: true),
                    Chain = table.Column<string>(type: "text", nullable: true),
                    Amount = table.Column<decimal>(type: "numeric", nullable: false),
                    Fee = table.Column<decimal>(type: "numeric", nullable: true),
                    State = table.Column<string>(type: "text", nullable: false),
                    RawStatus = table.Column<string>(type: "text", nullable: false),
                    IsInternal = table.Column<bool>(type: "boolean", nullable: false),
                    TxId = table.Column<string>(type: "text", nullable: true),
                    Address = table.Column<string>(type: "text", nullable: true),
                    Memo = table.Column<string>(type: "text", nullable: true),
                    Sender = table.Column<string>(type: "text", nullable: true),
                    Timestamp = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FirstSeen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSeen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Attribution = table.Column<string>(type: "text", nullable: true),
                    Reason = table.Column<string>(type: "text", nullable: true),
                    ReservationId = table.Column<string>(type: "text", nullable: true),
                    StoreId = table.Column<string>(type: "text", nullable: true),
                    InvoiceId = table.Column<string>(type: "text", nullable: true),
                    PaymentMethodId = table.Column<string>(type: "text", nullable: true),
                    PaymentId = table.Column<string>(type: "text", nullable: true),
                    PaymentStatus = table.Column<string>(type: "text", nullable: true),
                    AssignedManually = table.Column<bool>(type: "boolean", nullable: false),
                    SetAsideAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Deposits", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Reservations",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    StoreId = table.Column<string>(type: "text", nullable: false),
                    InvoiceId = table.Column<string>(type: "text", nullable: false),
                    PaymentMethodId = table.Column<string>(type: "text", nullable: false),
                    AccountId = table.Column<string>(type: "text", nullable: false),
                    AccountKey = table.Column<string>(type: "text", nullable: false),
                    Asset = table.Column<string>(type: "text", nullable: false),
                    NetworkId = table.Column<string>(type: "text", nullable: false),
                    Chain = table.Column<string>(type: "text", nullable: false),
                    Address = table.Column<string>(type: "text", nullable: true),
                    Memo = table.Column<string>(type: "text", nullable: true),
                    Mode = table.Column<string>(type: "text", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    ClaimNetworkId = table.Column<string>(type: "text", nullable: true),
                    ClaimAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    BucketKey = table.Column<string>(type: "text", nullable: false),
                    LockKey = table.Column<string>(type: "text", nullable: false),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    AmountSlot = table.Column<int>(type: "integer", nullable: false),
                    ExpectedAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    TolerancePercent = table.Column<decimal>(type: "numeric", nullable: false),
                    From = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ReleaseAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ReleasedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LateUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Reservations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "StoreSettings",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    StoreId = table.Column<string>(type: "text", nullable: false),
                    Settings = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StoreSettings", x => x.StoreId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Accounts_AccountKey",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                column: "AccountKey");

            migrationBuilder.CreateIndex(
                name: "IX_Accounts_StoreId_Priority",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                columns: new[] { "StoreId", "Priority" });

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_AccountKey_DepositId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                columns: new[] { "AccountKey", "DepositId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_AccountKey_Timestamp",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                columns: new[] { "AccountKey", "Timestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_Attribution",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                column: "Attribution");

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_FirstSeen",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                column: "FirstSeen");

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_InvoiceId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                column: "InvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_ReservationId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                column: "ReservationId");

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_PaymentOwed",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                column: "FirstSeen",
                filter: "\"InvoiceId\" IS NOT NULL AND \"PaymentId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_Undecided",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                column: "FirstSeen",
                filter: "\"InvoiceId\" IS NULL AND \"SetAsideAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_Unfinished",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                column: "FirstSeen",
                filter: "\"InvoiceId\" IS NOT NULL AND (\"State\" IN ('Pending', 'Processing', 'Held') OR (\"PaymentId\" IS NOT NULL AND ((\"State\" = 'Settled' AND (\"PaymentStatus\" <> 'Settled' OR \"PaymentStatus\" IS NULL)) OR (\"State\" = 'Failed' AND (\"PaymentStatus\" <> 'Unaccounted' OR \"PaymentStatus\" IS NULL)))))");

            migrationBuilder.CreateIndex(
                name: "IX_Reservations_AccountKey_Asset_CreatedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Reservations",
                columns: new[] { "AccountKey", "Asset", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Reservations_AccountKey_LateUntil",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Reservations",
                columns: new[] { "AccountKey", "LateUntil" });

            migrationBuilder.CreateIndex(
                name: "IX_Reservations_AccountKey_ReleasedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Reservations",
                columns: new[] { "AccountKey", "ReleasedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Reservations_BucketKey",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Reservations",
                column: "BucketKey",
                filter: "\"Active\"");

            migrationBuilder.CreateIndex(
                name: "IX_Reservations_InvoiceId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Reservations",
                column: "InvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_Reservations_LateUntil",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Reservations",
                column: "LateUntil");

            migrationBuilder.CreateIndex(
                name: "IX_Reservations_LockKey",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Reservations",
                column: "LockKey",
                unique: true,
                filter: "\"Active\"");

            migrationBuilder.CreateIndex(
                name: "IX_Reservations_ReleaseAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Reservations",
                column: "ReleaseAt",
                filter: "\"Active\"");

            migrationBuilder.CreateIndex(
                name: "IX_Reservations_StoreId_Active",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Reservations",
                columns: new[] { "StoreId", "Active" });

            migrationBuilder.CreateIndex(
                name: "IX_Reservations_StoreId_Asset_From",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Reservations",
                columns: new[] { "StoreId", "Asset", "From" });

            // Two active reservations must never hold claims that one deposit could belong to. The unique
            // index on "LockKey" refuses the same claim twice. This refuses every pair that overlaps without
            // being the same: the same account and asset, the same network or one of the two on every
            // network, the same amount or one of the two for every amount. Entity Framework cannot describe
            // an exclusion constraint, so it is plain SQL. The range type over text exists only to let the
            // constraint compare texts for equality without an extension; collation "C" compares bytes, so
            // the index does not depend on the operating system's language rules.
            migrationBuilder.Sql(
                """
                CREATE TYPE "BTCPayServer.Plugins.ExchangePay"."ClaimText" AS RANGE (subtype = text, collation = "C");
                """);
            migrationBuilder.Sql(
                """
                ALTER TABLE "BTCPayServer.Plugins.ExchangePay"."Reservations"
                ADD CONSTRAINT "EX_Reservations_ActiveClaims" EXCLUDE USING gist (
                    ("BTCPayServer.Plugins.ExchangePay"."ClaimText"("BucketKey", "BucketKey", '[]')) WITH &&,
                    (CASE WHEN "ClaimNetworkId" IS NULL THEN "BTCPayServer.Plugins.ExchangePay"."ClaimText"(NULL, NULL)
                          ELSE "BTCPayServer.Plugins.ExchangePay"."ClaimText"("ClaimNetworkId", "ClaimNetworkId", '[]') END) WITH &&,
                    (CASE WHEN "ClaimAmount" IS NULL THEN numrange(NULL, NULL)
                          ELSE numrange("ClaimAmount", "ClaimAmount", '[]') END) WITH &&
                ) WHERE ("Active");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // What Up adds in plain SQL goes first, in the opposite order: the constraint that uses the range
            // type, then the type. The tables go after them, as the tool wrote it.
            migrationBuilder.Sql(
                """
                ALTER TABLE "BTCPayServer.Plugins.ExchangePay"."Reservations"
                DROP CONSTRAINT "EX_Reservations_ActiveClaims";
                """);
            migrationBuilder.Sql(
                """
                DROP TYPE "BTCPayServer.Plugins.ExchangePay"."ClaimText";
                """);

            migrationBuilder.DropTable(
                name: "Accounts",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "AddressCache",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "Deposits",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "Reservations",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "StoreSettings",
                schema: "BTCPayServer.Plugins.ExchangePay");

            // Up makes the schema. The tool writes no removal of a schema, so it is added here: with the
            // tables and the type gone the schema is empty, and the database refuses to drop it if it is not.
            migrationBuilder.DropSchema(
                name: "BTCPayServer.Plugins.ExchangePay");
        }
    }
}
