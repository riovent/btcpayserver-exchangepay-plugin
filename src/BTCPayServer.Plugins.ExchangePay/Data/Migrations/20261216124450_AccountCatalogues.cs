using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.ExchangePay.Data.Migrations
{
    /// <summary>
    /// The assets and networks of an exchange account get a table of their own. The list is long, and it
    /// was a column of the account's row, so every read of an account carried it. Now a row of
    /// "AccountCatalogues" holds it with a number that grows with every write, and goes with its account:
    /// the foreign key deletes it when the account is deleted. The lists that are stored move with it, in
    /// both directions.
    /// </summary>
    public partial class AccountCatalogues : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The tool wrote the column's removal first. The table comes first here, so that the lists can
            // be moved into it before their column goes.
            migrationBuilder.CreateTable(
                name: "AccountCatalogues",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    AccountId = table.Column<string>(type: "text", nullable: false),
                    Networks = table.Column<string>(type: "jsonb", nullable: false),
                    Stamp = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountCatalogues", x => x.AccountId);
                    table.ForeignKey(
                        name: "FK_AccountCatalogues_Accounts_AccountId",
                        column: x => x.AccountId,
                        principalSchema: "BTCPayServer.Plugins.ExchangePay",
                        principalTable: "Accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Moving rows is nothing the model can describe, so it is plain SQL. An account whose list was
            // never read has no row, as it had no list.
            migrationBuilder.Sql(
                """
                INSERT INTO "BTCPayServer.Plugins.ExchangePay"."AccountCatalogues" ("AccountId", "Networks", "Stamp")
                SELECT "Id", "Catalogue", 1
                FROM "BTCPayServer.Plugins.ExchangePay"."Accounts"
                WHERE "Catalogue" IS NOT NULL;
                """);

            migrationBuilder.DropColumn(
                name: "Catalogue",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The opposite order: the column comes back, the lists move into it, then the table goes.
            migrationBuilder.AddColumn<string>(
                name: "Catalogue",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                type: "jsonb",
                nullable: true);

            migrationBuilder.Sql(
                """
                UPDATE "BTCPayServer.Plugins.ExchangePay"."Accounts" a
                SET "Catalogue" = c."Networks"
                FROM "BTCPayServer.Plugins.ExchangePay"."AccountCatalogues" c
                WHERE c."AccountId" = a."Id";
                """);

            migrationBuilder.DropTable(
                name: "AccountCatalogues",
                schema: "BTCPayServer.Plugins.ExchangePay");
        }
    }
}
