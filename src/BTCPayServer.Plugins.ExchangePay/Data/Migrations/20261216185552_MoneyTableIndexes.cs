using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.ExchangePay.Data.Migrations
{
    /// <inheritdoc />
    public partial class MoneyTableIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_StoreId_PayoutId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.AddColumn<bool>(
                name: "NotAwaited",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                type: "boolean",
                nullable: false,
                computedColumnSql: "COALESCE(\"Kind\" = 'Forward' AND \"ArrivalState\" = 'None', FALSE)",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "IX_SettlementSteps_ExternalId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps",
                column: "ExternalId");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementSteps_LookedFor",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps",
                column: "LookupUntil",
                filter: "\"State\" = 'NotSent'");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementSteps_RequestedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps",
                column: "RequestedAt",
                filter: "\"RequestedAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_NotAwaited",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                column: "Id",
                filter: "\"NotAwaited\"");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_Open",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                column: "AccountKey",
                filter: "\"FinishedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_PoolId_FinishedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                columns: new[] { "PoolId", "FinishedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_StoreId_Kind_CreatedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                columns: new[] { "StoreId", "Kind", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_AccountKey_RequestedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                columns: new[] { "AccountKey", "RequestedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_EveryPayoutId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                column: "PayoutId");

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_HoldKey_ExternalId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                columns: new[] { "HoldKey", "ExternalId" });

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_LookedFor",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                column: "LookupUntil",
                filter: "\"State\" IN ('NotSent', 'Failed')");

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_Open",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                column: "AccountKey",
                filter: "\"FinishedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_Unsynced",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                column: "UpdatedAt",
                filter: "\"SyncedState\" IS NULL OR \"SyncedState\" = 'InProgress'");

            // A deposit is held against the transaction ids of the store's own withdrawals without regard
            // to the case of the letters, and the model cannot describe an index over lower(...). The two
            // below are spelled the way the query is, so that PostgreSQL takes them for it.
            migrationBuilder.Sql("CREATE INDEX \"IX_PayoutWithdrawals_TxIdLower\" ON \"BTCPayServer.Plugins.ExchangePay\".\"PayoutWithdrawals\" (lower(\"TxId\")) WHERE \"TxId\" IS NOT NULL;");
            migrationBuilder.Sql("CREATE INDEX \"IX_SettlementSteps_TxIdLower\" ON \"BTCPayServer.Plugins.ExchangePay\".\"SettlementSteps\" (lower(\"TxId\")) WHERE \"TxId\" IS NOT NULL AND \"Kind\" = 'Withdraw';");

            // The new column and the two indexes over lower(...) have no statistics until the tables are
            // measured, and without them PostgreSQL goes on reading the whole table. Nothing is taken back for it.
            migrationBuilder.Sql("ANALYZE \"BTCPayServer.Plugins.ExchangePay\".\"PayoutWithdrawals\", \"BTCPayServer.Plugins.ExchangePay\".\"SettlementRuns\", \"BTCPayServer.Plugins.ExchangePay\".\"SettlementSteps\";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX \"BTCPayServer.Plugins.ExchangePay\".\"IX_SettlementSteps_TxIdLower\";");
            migrationBuilder.Sql("DROP INDEX \"BTCPayServer.Plugins.ExchangePay\".\"IX_PayoutWithdrawals_TxIdLower\";");

            migrationBuilder.DropIndex(
                name: "IX_SettlementSteps_ExternalId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps");

            migrationBuilder.DropIndex(
                name: "IX_SettlementSteps_LookedFor",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps");

            migrationBuilder.DropIndex(
                name: "IX_SettlementSteps_RequestedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps");

            migrationBuilder.DropIndex(
                name: "IX_SettlementRuns_NotAwaited",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns");

            migrationBuilder.DropIndex(
                name: "IX_SettlementRuns_Open",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns");

            migrationBuilder.DropIndex(
                name: "IX_SettlementRuns_PoolId_FinishedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns");

            migrationBuilder.DropIndex(
                name: "IX_SettlementRuns_StoreId_Kind_CreatedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns");

            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_AccountKey_RequestedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_EveryPayoutId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_HoldKey_ExternalId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_LookedFor",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_Open",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_Unsynced",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropColumn(
                name: "NotAwaited",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns");

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_StoreId_PayoutId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                columns: new[] { "StoreId", "PayoutId" });
        }
    }
}
