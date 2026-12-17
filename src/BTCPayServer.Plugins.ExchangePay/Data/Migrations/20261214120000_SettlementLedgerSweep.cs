using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.ExchangePay.Data.Migrations
{
    /// <summary>
    /// The two indexes of the ledger's sweep: the settled, paid deposits the ledger has not counted, by
    /// store and time, and the counted deposits that no longer count as they are counted. Each holds only
    /// those deposits, so the sweep reads what is wrong and not every deposit. It only adds indexes.
    /// </summary>
    public partial class SettlementLedgerSweep : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Deposits_Uncounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                columns: new[] { "StoreId", "FirstSeen" },
                filter: "\"SettlementCounted\" IS NULL AND \"InvoiceId\" IS NOT NULL AND \"PaymentId\" IS NOT NULL AND \"State\" = 'Settled' AND \"PaymentStatus\" = 'Settled' AND \"Amount\" > 0");

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_Miscounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                column: "Id",
                filter: "\"SettlementCounted\" IS NOT NULL AND (\"InvoiceId\" IS NULL OR \"PaymentId\" IS NULL OR \"State\" <> 'Settled' OR \"PaymentStatus\" IS NULL OR \"PaymentStatus\" <> 'Settled' OR \"SettlementCounted\" <> \"Amount\")");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Deposits_Miscounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits");

            migrationBuilder.DropIndex(
                name: "IX_Deposits_Uncounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits");
        }
    }
}
