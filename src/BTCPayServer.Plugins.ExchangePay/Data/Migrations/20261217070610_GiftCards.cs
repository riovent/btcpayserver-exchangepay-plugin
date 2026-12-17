using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.ExchangePay.Data.Migrations
{
    /// <inheritdoc />
    public partial class GiftCards : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Deposits_Miscounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits");

            migrationBuilder.DropIndex(
                name: "IX_Deposits_Uncounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits");

            migrationBuilder.AddColumn<bool>(
                name: "OutsideLedger",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "TakeGiftCards",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "GiftCardRedemptions",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    StoreId = table.Column<string>(type: "text", nullable: false),
                    InvoiceId = table.Column<string>(type: "text", nullable: false),
                    AccountId = table.Column<string>(type: "text", nullable: false),
                    AccountKey = table.Column<string>(type: "text", nullable: false),
                    CodeHash = table.Column<string>(type: "text", nullable: false),
                    CodeHint = table.Column<string>(type: "text", nullable: false),
                    Number = table.Column<string>(type: "text", nullable: true),
                    ProtectedCode = table.Column<string>(type: "text", nullable: true),
                    State = table.Column<string>(type: "text", nullable: false),
                    Refusal = table.Column<string>(type: "text", nullable: true),
                    AtCheck = table.Column<bool>(type: "boolean", nullable: false),
                    Asset = table.Column<string>(type: "text", nullable: true),
                    Amount = table.Column<decimal>(type: "numeric", nullable: true),
                    Reference = table.Column<string>(type: "text", nullable: true),
                    DepositRowId = table.Column<string>(type: "text", nullable: true),
                    Detail = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SentAtByDatabase = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RedeemedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    NextLookupAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LookupUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Lookups = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GiftCardRedemptions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_Miscounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                column: "Id",
                filter: "\"SettlementCounted\" IS NOT NULL AND (\"InvoiceId\" IS NULL OR \"PaymentId\" IS NULL OR \"State\" <> 'Settled' OR \"PaymentStatus\" IS NULL OR \"PaymentStatus\" <> 'Settled' OR \"SettlementCounted\" <> \"Amount\" OR \"OutsideLedger\")");

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_Uncounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                columns: new[] { "StoreId", "FirstSeen" },
                filter: "\"SettlementCounted\" IS NULL AND \"InvoiceId\" IS NOT NULL AND \"PaymentId\" IS NOT NULL AND \"State\" = 'Settled' AND \"PaymentStatus\" = 'Settled' AND \"Amount\" > 0 AND NOT \"OutsideLedger\"");

            migrationBuilder.CreateIndex(
                name: "IX_GiftCardRedemptions_AccountKey_CreatedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "GiftCardRedemptions",
                columns: new[] { "AccountKey", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_GiftCardRedemptions_InvoiceId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "GiftCardRedemptions",
                column: "InvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_GiftCardRedemptions_LookedUp",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "GiftCardRedemptions",
                column: "NextLookupAt",
                filter: "\"State\" IN ('Sending', 'Unknown')");

            migrationBuilder.CreateIndex(
                name: "IX_GiftCardRedemptions_OpenCode",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "GiftCardRedemptions",
                columns: new[] { "AccountKey", "CodeHash" },
                unique: true,
                filter: "\"State\" IN ('Sending', 'Unknown', 'Undecided', 'Redeemed')");

            migrationBuilder.CreateIndex(
                name: "IX_GiftCardRedemptions_StoreId_CreatedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "GiftCardRedemptions",
                columns: new[] { "StoreId", "CreatedAt", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GiftCardRedemptions",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropIndex(
                name: "IX_Deposits_Miscounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits");

            migrationBuilder.DropIndex(
                name: "IX_Deposits_Uncounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits");

            migrationBuilder.DropColumn(
                name: "OutsideLedger",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits");

            migrationBuilder.DropColumn(
                name: "TakeGiftCards",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts");

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_Miscounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                column: "Id",
                filter: "\"SettlementCounted\" IS NOT NULL AND (\"InvoiceId\" IS NULL OR \"PaymentId\" IS NULL OR \"State\" <> 'Settled' OR \"PaymentStatus\" IS NULL OR \"PaymentStatus\" <> 'Settled' OR \"SettlementCounted\" <> \"Amount\")");

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_Uncounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                columns: new[] { "StoreId", "FirstSeen" },
                filter: "\"SettlementCounted\" IS NULL AND \"InvoiceId\" IS NOT NULL AND \"PaymentId\" IS NOT NULL AND \"State\" = 'Settled' AND \"PaymentStatus\" = 'Settled' AND \"Amount\" > 0");
        }
    }
}
