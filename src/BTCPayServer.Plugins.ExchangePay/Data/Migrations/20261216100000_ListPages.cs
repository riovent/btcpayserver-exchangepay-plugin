using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.ExchangePay.Data.Migrations
{
    /// <summary>
    /// The indexes of the lists that show a page at a time: the ended settlement runs and the ended payout
    /// withdrawals in the order they are listed, alone and within one account, kind or asset, the
    /// withdrawals of one payout, the withdrawals that show a difference nobody noted, when a transfer
    /// last arrived at an address, and the decisions about one run or one withdrawal. With them a page
    /// reads the rows it shows and not every row the store ever had. It only adds indexes.
    /// </summary>
    public partial class ListPages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_StoreId_FinishedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                columns: new[] { "StoreId", "FinishedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_StoreId_AccountId_FinishedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                columns: new[] { "StoreId", "AccountId", "FinishedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_StoreId_Kind_FinishedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                columns: new[] { "StoreId", "Kind", "FinishedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_DestinationId_ArrivedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                columns: new[] { "DestinationId", "ArrivedAt" },
                filter: "\"ArrivedAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_StoreId_FinishedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                columns: new[] { "StoreId", "FinishedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_StoreId_Asset_FinishedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                columns: new[] { "StoreId", "Asset", "FinishedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_StoreId_PayoutId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                columns: new[] { "StoreId", "PayoutId" });

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_Unnoted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                columns: new[] { "StoreId", "CreatedAt" },
                filter: "\"NotedAt\" IS NULL AND (\"State\" = 'Duplicate' OR (\"State\" = 'Failed' AND \"SyncedState\" = 'Completed') OR (\"SyncedState\" = 'Cancelled' AND \"State\" IN ('Sending', 'Accepted', 'Unknown', 'Completed')) OR (\"State\" = 'Completed' AND ((\"RawStatus\" = 'amount that left given by a person' AND \"Error\" IS NOT NULL) OR (\"FeeMode\" = 'FromAmount' AND \"Fee\" IS NOT NULL AND \"Fee\" <> \"ConfirmedFee\"))))");

            migrationBuilder.CreateIndex(
                name: "IX_ExchangePayDecisions_RunId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "ExchangePayDecisions",
                column: "RunId",
                filter: "\"RunId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ExchangePayDecisions_PayoutWithdrawalId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "ExchangePayDecisions",
                column: "PayoutWithdrawalId",
                filter: "\"PayoutWithdrawalId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SettlementRuns_DestinationId_ArrivedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns");

            migrationBuilder.DropIndex(
                name: "IX_SettlementRuns_StoreId_AccountId_FinishedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns");

            migrationBuilder.DropIndex(
                name: "IX_SettlementRuns_StoreId_FinishedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns");

            migrationBuilder.DropIndex(
                name: "IX_SettlementRuns_StoreId_Kind_FinishedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns");

            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_StoreId_Asset_FinishedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_StoreId_FinishedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_StoreId_PayoutId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_Unnoted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropIndex(
                name: "IX_ExchangePayDecisions_PayoutWithdrawalId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "ExchangePayDecisions");

            migrationBuilder.DropIndex(
                name: "IX_ExchangePayDecisions_RunId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "ExchangePayDecisions");
        }
    }
}
