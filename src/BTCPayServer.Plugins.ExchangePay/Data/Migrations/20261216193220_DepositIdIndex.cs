using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.ExchangePay.Data.Migrations
{
    /// <inheritdoc />
    public partial class DepositIdIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Deposits_DepositId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                column: "DepositId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Deposits_DepositId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits");
        }
    }
}
