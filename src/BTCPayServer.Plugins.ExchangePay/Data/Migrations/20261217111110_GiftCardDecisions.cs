using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.ExchangePay.Data.Migrations
{
    /// <inheritdoc />
    public partial class GiftCardDecisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GiftCardId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "ExchangePayDecisions",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_GiftCardRedemptions_StoreId_State_CreatedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "GiftCardRedemptions",
                columns: new[] { "StoreId", "State", "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_ExchangePayDecisions_GiftCardId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "ExchangePayDecisions",
                column: "GiftCardId",
                filter: "\"GiftCardId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_GiftCardRedemptions_StoreId_State_CreatedAt_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "GiftCardRedemptions");

            migrationBuilder.DropIndex(
                name: "IX_ExchangePayDecisions_GiftCardId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "ExchangePayDecisions");

            migrationBuilder.DropColumn(
                name: "GiftCardId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "ExchangePayDecisions");
        }
    }
}
