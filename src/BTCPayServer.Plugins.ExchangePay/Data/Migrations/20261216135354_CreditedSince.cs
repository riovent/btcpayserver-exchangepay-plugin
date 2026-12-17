using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.ExchangePay.Data.Migrations
{
    /// <summary>
    /// Two times for the question whether money left an account: since when a deposit is known in the
    /// credited state it has now ("Deposits"."CreditedSeenAt", with an index by account and asset), and
    /// when the balance before a request was asked for ("BalanceBeforeAt" of a settlement step and of a
    /// payout's withdrawal). No stored row is given a time: a deposit stored before counts as credited
    /// before every balance read after it, and a request sent before has no time to count from.
    /// </summary>
    public partial class CreditedSince : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "BalanceBeforeAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "BalanceBeforeAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CreditedSeenAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Deposits_Credited",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                columns: new[] { "AccountKey", "Asset", "CreditedSeenAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Deposits_Credited",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits");

            migrationBuilder.DropColumn(
                name: "BalanceBeforeAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps");

            migrationBuilder.DropColumn(
                name: "BalanceBeforeAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals");

            migrationBuilder.DropColumn(
                name: "CreditedSeenAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits");
        }
    }
}
