using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.ExchangePay.Data.Migrations
{
    /// <summary>
    /// The amount an exchange lists for a completed withdrawal of a payout ("PayoutWithdrawals"."ReportedAmount"),
    /// and a stored column the database computes ("Unnoted"): whether the row shows a difference nobody noted.
    /// A listed amount the request does not explain, and a fee on top above the confirmed one, count as
    /// differences too. The index of those rows is the same index on the new column, because PostgreSQL
    /// counts the rows that hold a value and cannot tell how many meet a condition that holds one column
    /// against another. No stored row is given an amount: the exchange is not asked again for a
    /// withdrawal that ended. The table is measured at the end, so that the first page after the upgrade
    /// already finds its rows by the index.
    /// </summary>
    public partial class PayoutReportedAmount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_Unnoted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.AddColumn<decimal>(
                name: "ReportedAmount",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Unnoted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                type: "boolean",
                nullable: false,
                computedColumnSql: "COALESCE(\"NotedAt\" IS NULL AND (\"State\" = 'Duplicate' OR (\"State\" = 'Failed' AND \"SyncedState\" = 'Completed') OR (\"SyncedState\" = 'Cancelled' AND \"State\" IN ('Sending', 'Accepted', 'Unknown', 'Completed')) OR (\"State\" = 'Completed' AND ((\"RawStatus\" = 'amount that left given by a person' AND \"Error\" IS NOT NULL) OR (\"Fee\" IS NOT NULL AND ((\"FeeMode\" = 'FromAmount' AND \"Fee\" <> \"ConfirmedFee\") OR (\"FeeMode\" = 'OnTop' AND \"Fee\" > \"ConfirmedFee\"))) OR (\"ReportedAmount\" IS NOT NULL AND \"ReportedAmount\" <> \"RequestAmount\" AND \"ReportedAmount\" <> CASE \"FeeMode\" WHEN 'OnTop' THEN \"RequestAmount\" + COALESCE(\"Fee\", \"ConfirmedFee\") ELSE \"RequestAmount\" - COALESCE(\"Fee\", \"ConfirmedFee\") END)))), FALSE)",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_Unnoted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                columns: new[] { "StoreId", "CreatedAt" },
                filter: "\"Unnoted\"");

            // The new column has no statistics until the table is measured, and without them PostgreSQL
            // takes half of the rows for unnoted and reads the whole table. Nothing is taken back for it.
            migrationBuilder.Sql("ANALYZE \"BTCPayServer.Plugins.ExchangePay\".\"PayoutWithdrawals\";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PayoutWithdrawals_Unnoted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropColumn(
                name: "Unnoted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropColumn(
                name: "ReportedAmount",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_Unnoted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                columns: new[] { "StoreId", "CreatedAt" },
                filter: "\"NotedAt\" IS NULL AND (\"State\" = 'Duplicate' OR (\"State\" = 'Failed' AND \"SyncedState\" = 'Completed') OR (\"SyncedState\" = 'Cancelled' AND \"State\" IN ('Sending', 'Accepted', 'Unknown', 'Completed')) OR (\"State\" = 'Completed' AND ((\"RawStatus\" = 'amount that left given by a person' AND \"Error\" IS NOT NULL) OR (\"FeeMode\" = 'FromAmount' AND \"Fee\" IS NOT NULL AND \"Fee\" <> \"ConfirmedFee\"))))");
        }
    }
}
