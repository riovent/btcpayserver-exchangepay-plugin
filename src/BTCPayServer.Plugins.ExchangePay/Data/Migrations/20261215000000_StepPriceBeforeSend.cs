using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.ExchangePay.Data.Migrations
{
    /// <summary>
    /// The price a sale was checked against just before it was sent, kept on its step so that the price
    /// the sale got can be compared with it afterwards. It only adds a column that
    /// may be empty.
    /// </summary>
    public partial class StepPriceBeforeSend : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "PriceBeforeSend",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps",
                type: "numeric",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PriceBeforeSend",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps");
        }
    }
}
