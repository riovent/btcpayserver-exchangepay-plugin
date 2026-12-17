using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace BTCPayServer.Plugins.ExchangePay.Data.Migrations
{
    /// <summary>
    /// The tables and columns of settlement and of payouts paid from an exchange account. Nothing uses
    /// them yet. It only adds: every row that was there before stays as it was, and an account that
    /// existed before may neither sell nor withdraw nor pay payouts until a person says so.
    /// </summary>
    public partial class SettlementAndPayouts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "MayTrade",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "MayWithdraw",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "PayPayouts",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SettlementTarget",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ForwardNetworks",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Capabilities",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CapabilitiesAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "KeyChangedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "MoneyKeyRefusedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SettlementCounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits",
                type: "numeric",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SettlementPools",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    StoreId = table.Column<string>(type: "text", nullable: false),
                    AccountKey = table.Column<string>(type: "text", nullable: false),
                    Asset = table.Column<string>(type: "text", nullable: false),
                    Available = table.Column<decimal>(type: "numeric", nullable: false),
                    Reserved = table.Column<decimal>(type: "numeric", nullable: false),
                    Shortfall = table.Column<decimal>(type: "numeric", nullable: false),
                    PlanAfter = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PlanNote = table.Column<string>(type: "text", nullable: true),
                    FailedRuns = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SettlementPools", x => x.Id);
                    table.CheckConstraint("CK_SettlementPools_AvailableOrShortfall", "\"Available\" = 0 OR \"Shortfall\" = 0");
                    table.CheckConstraint("CK_SettlementPools_NotNegative", "\"Available\" >= 0 AND \"Reserved\" >= 0 AND \"Shortfall\" >= 0");
                });

            migrationBuilder.CreateTable(
                name: "SettlementEntries",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    PoolId = table.Column<string>(type: "text", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric", nullable: false),
                    DepositRowId = table.Column<string>(type: "text", nullable: true),
                    StepId = table.Column<string>(type: "text", nullable: true),
                    PayoutWithdrawalId = table.Column<string>(type: "text", nullable: true),
                    DecisionId = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Note = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SettlementEntries", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SettlementRuns",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    StoreId = table.Column<string>(type: "text", nullable: false),
                    AccountId = table.Column<string>(type: "text", nullable: false),
                    AccountKey = table.Column<string>(type: "text", nullable: false),
                    HoldKey = table.Column<string>(type: "text", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Asset = table.Column<string>(type: "text", nullable: false),
                    TargetAsset = table.Column<string>(type: "text", nullable: true),
                    PoolId = table.Column<string>(type: "text", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric", nullable: false),
                    ReservedAmount = table.Column<decimal>(type: "numeric", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false),
                    IsProof = table.Column<bool>(type: "boolean", nullable: false),
                    PlannedPrice = table.Column<decimal>(type: "numeric", nullable: true),
                    PlannedValue = table.Column<decimal>(type: "numeric", nullable: true),
                    LeaseOwner = table.Column<string>(type: "text", nullable: true),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DestinationId = table.Column<string>(type: "text", nullable: true),
                    ExpectedArrival = table.Column<decimal>(type: "numeric", nullable: true),
                    ArrivalState = table.Column<string>(type: "text", nullable: false),
                    ArrivalDepositId = table.Column<string>(type: "text", nullable: true),
                    ArrivedAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    ArrivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ApprovedBy = table.Column<string>(type: "text", nullable: true),
                    ApprovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SettlementRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SettlementSteps",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    RunId = table.Column<string>(type: "text", nullable: false),
                    Seq = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    ClientId = table.Column<string>(type: "text", nullable: false),
                    Asset = table.Column<string>(type: "text", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric", nullable: false),
                    Market = table.Column<string>(type: "text", nullable: true),
                    FromWallet = table.Column<string>(type: "text", nullable: true),
                    ToWallet = table.Column<string>(type: "text", nullable: true),
                    Chain = table.Column<string>(type: "text", nullable: true),
                    NetworkId = table.Column<string>(type: "text", nullable: true),
                    Address = table.Column<string>(type: "text", nullable: true),
                    Memo = table.Column<string>(type: "text", nullable: true),
                    PlannedFee = table.Column<decimal>(type: "numeric", nullable: true),
                    State = table.Column<string>(type: "text", nullable: false),
                    ExternalId = table.Column<string>(type: "text", nullable: true),
                    RawStatus = table.Column<string>(type: "text", nullable: true),
                    Sold = table.Column<decimal>(type: "numeric", nullable: true),
                    Received = table.Column<decimal>(type: "numeric", nullable: true),
                    Fee = table.Column<decimal>(type: "numeric", nullable: true),
                    FeeAsset = table.Column<string>(type: "text", nullable: true),
                    TxId = table.Column<string>(type: "text", nullable: true),
                    BalanceBefore = table.Column<decimal>(type: "numeric", nullable: true),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AnsweredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LookupUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    NextLookupAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastLookupAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LookupCount = table.Column<int>(type: "integer", nullable: false),
                    AbsentSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Error = table.Column<string>(type: "text", nullable: true),
                    DecisionId = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SettlementSteps", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SettlementDestinations",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    StoreId = table.Column<string>(type: "text", nullable: false),
                    MainAccountId = table.Column<string>(type: "text", nullable: false),
                    MainAccountKey = table.Column<string>(type: "text", nullable: false),
                    Asset = table.Column<string>(type: "text", nullable: false),
                    NetworkId = table.Column<string>(type: "text", nullable: false),
                    Chain = table.Column<string>(type: "text", nullable: false),
                    Address = table.Column<string>(type: "text", nullable: false),
                    Memo = table.Column<string>(type: "text", nullable: true),
                    ReadAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConfirmedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ConfirmedBy = table.Column<string>(type: "text", nullable: true),
                    ProofAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    ProofRunId = table.Column<string>(type: "text", nullable: true),
                    ProvenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SuspendedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SuspendedReason = table.Column<string>(type: "text", nullable: true),
                    ReplacedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SettlementDestinations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ExchangePayDecisions",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    StoreId = table.Column<string>(type: "text", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Action = table.Column<string>(type: "text", nullable: false),
                    RunId = table.Column<string>(type: "text", nullable: true),
                    StepId = table.Column<string>(type: "text", nullable: true),
                    PayoutWithdrawalId = table.Column<string>(type: "text", nullable: true),
                    AccountId = table.Column<string>(type: "text", nullable: true),
                    PoolId = table.Column<string>(type: "text", nullable: true),
                    DestinationId = table.Column<string>(type: "text", nullable: true),
                    Details = table.Column<string>(type: "jsonb", nullable: false),
                    Note = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExchangePayDecisions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SettlementPauses",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false),
                    Detail = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<string>(type: "text", nullable: true),
                    LiftedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LiftedBy = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SettlementPauses", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ExchangeAccountLimits",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    HoldKey = table.Column<string>(type: "text", nullable: false),
                    HeldBy = table.Column<string>(type: "text", nullable: true),
                    HeldSince = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RateLimitedUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Backoff = table.Column<TimeSpan>(type: "interval", nullable: false),
                    WithdrawalLookupNotBefore = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExchangeAccountLimits", x => x.HoldKey);
                });

            migrationBuilder.CreateTable(
                name: "PayoutWithdrawals",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    PayoutId = table.Column<string>(type: "text", nullable: false),
                    StoreId = table.Column<string>(type: "text", nullable: false),
                    AccountId = table.Column<string>(type: "text", nullable: false),
                    AccountKey = table.Column<string>(type: "text", nullable: false),
                    HoldKey = table.Column<string>(type: "text", nullable: false),
                    Asset = table.Column<string>(type: "text", nullable: false),
                    NetworkId = table.Column<string>(type: "text", nullable: false),
                    Chain = table.Column<string>(type: "text", nullable: false),
                    Address = table.Column<string>(type: "text", nullable: false),
                    Memo = table.Column<string>(type: "text", nullable: true),
                    PayoutAmount = table.Column<decimal>(type: "numeric", nullable: false),
                    RequestAmount = table.Column<decimal>(type: "numeric", nullable: false),
                    ConfirmedFee = table.Column<decimal>(type: "numeric", nullable: false),
                    FeeMode = table.Column<string>(type: "text", nullable: false),
                    ClientId = table.Column<string>(type: "text", nullable: false),
                    PoolId = table.Column<string>(type: "text", nullable: true),
                    PoolAmount = table.Column<decimal>(type: "numeric", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    SyncedState = table.Column<string>(type: "text", nullable: true),
                    ExternalId = table.Column<string>(type: "text", nullable: true),
                    RawStatus = table.Column<string>(type: "text", nullable: true),
                    TxId = table.Column<string>(type: "text", nullable: true),
                    Fee = table.Column<decimal>(type: "numeric", nullable: true),
                    BalanceBefore = table.Column<decimal>(type: "numeric", nullable: true),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AnsweredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LookupUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    NextLookupAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastLookupAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LookupCount = table.Column<int>(type: "integer", nullable: false),
                    AbsentSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Error = table.Column<string>(type: "text", nullable: true),
                    DecisionId = table.Column<string>(type: "text", nullable: true),
                    NotedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StartedBy = table.Column<string>(type: "text", nullable: false),
                    LeaseOwner = table.Column<string>(type: "text", nullable: true),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PayoutWithdrawals", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PluginState",
                schema: "BTCPayServer.Plugins.ExchangePay",
                columns: table => new
                {
                    Key = table.Column<string>(type: "text", nullable: false),
                    Value = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PluginState", x => x.Key);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SettlementPools_PlanAfter",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementPools",
                column: "PlanAfter",
                filter: "\"PlanAfter\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementPools_StoreId_AccountKey_Asset",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementPools",
                columns: new[] { "StoreId", "AccountKey", "Asset" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SettlementEntries_PoolId_Id",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementEntries",
                columns: new[] { "PoolId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SettlementEntries_StepId_Kind",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementEntries",
                columns: new[] { "StepId", "Kind" },
                unique: true,
                filter: "\"StepId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementEntries_PayoutWithdrawalId_Kind",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementEntries",
                columns: new[] { "PayoutWithdrawalId", "Kind" },
                unique: true,
                filter: "\"PayoutWithdrawalId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_ArrivalState",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                column: "ArrivalState",
                filter: "\"ArrivalState\" IN ('Waiting', 'Overdue')");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_PoolId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                column: "PoolId",
                unique: true,
                filter: "\"State\" IN ('AwaitingApproval', 'Ready', 'Running', 'NeedsPerson')");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_DestinationId_ArrivalDepositId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                columns: new[] { "DestinationId", "ArrivalDepositId" },
                unique: true,
                filter: "\"ArrivalDepositId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_State_LeaseUntil",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                columns: new[] { "State", "LeaseUntil" });

            migrationBuilder.CreateIndex(
                name: "IX_SettlementRuns_StoreId_State",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementRuns",
                columns: new[] { "StoreId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_SettlementSteps_ClientId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps",
                column: "ClientId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SettlementSteps_RunId_Seq",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps",
                columns: new[] { "RunId", "Seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SettlementSteps_State_NextLookupAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementSteps",
                columns: new[] { "State", "NextLookupAt" });

            migrationBuilder.CreateIndex(
                name: "IX_SettlementDestinations_Current",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementDestinations",
                columns: new[] { "StoreId", "MainAccountId", "Asset", "NetworkId" },
                unique: true,
                filter: "\"ReplacedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementPauses_Scope_Reason",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "SettlementPauses",
                columns: new[] { "Scope", "Reason" },
                unique: true,
                filter: "\"LiftedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_ClientId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                column: "ClientId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_PayoutId",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                column: "PayoutId",
                unique: true,
                filter: "\"State\" NOT IN ('Refused', 'Failed', 'NotSent', 'TakenBack', 'Duplicate')");

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_State_NextLookupAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                columns: new[] { "State", "NextLookupAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PayoutWithdrawals_StoreId_State",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "PayoutWithdrawals",
                columns: new[] { "StoreId", "State" });

            // The ledger and the record of decisions only grow: the sum of a pool's entries is what the pool
            // must hold, and a decision says who allowed what. A changed or deleted row would make both
            // tell something that did not happen, so the database refuses it whatever the code does. Entity
            // Framework cannot describe a trigger, so it is plain SQL, like the exclusion constraint of the
            // reservations. TRUNCATE is not a change of a row and stays possible; only tests use it.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION "BTCPayServer.Plugins.ExchangePay"."RefuseRowChange"() RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'Rows of "%" are never updated or deleted.', TG_TABLE_NAME
                        USING ERRCODE = 'restrict_violation';
                END $$ LANGUAGE plpgsql;
                """);
            migrationBuilder.Sql(
                """
                CREATE TRIGGER "TR_SettlementEntries_KeepRows"
                BEFORE UPDATE OR DELETE ON "BTCPayServer.Plugins.ExchangePay"."SettlementEntries"
                FOR EACH ROW EXECUTE FUNCTION "BTCPayServer.Plugins.ExchangePay"."RefuseRowChange"();
                """);
            migrationBuilder.Sql(
                """
                CREATE TRIGGER "TR_ExchangePayDecisions_KeepRows"
                BEFORE UPDATE OR DELETE ON "BTCPayServer.Plugins.ExchangePay"."ExchangePayDecisions"
                FOR EACH ROW EXECUTE FUNCTION "BTCPayServer.Plugins.ExchangePay"."RefuseRowChange"();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // What Up adds in plain SQL goes first, in the opposite order: the two triggers, then the function
            // they call. The tables and columns go after them, as the tool wrote it.
            migrationBuilder.Sql(
                """
                DROP TRIGGER "TR_ExchangePayDecisions_KeepRows"
                ON "BTCPayServer.Plugins.ExchangePay"."ExchangePayDecisions";
                """);
            migrationBuilder.Sql(
                """
                DROP TRIGGER "TR_SettlementEntries_KeepRows"
                ON "BTCPayServer.Plugins.ExchangePay"."SettlementEntries";
                """);
            migrationBuilder.Sql(
                """
                DROP FUNCTION "BTCPayServer.Plugins.ExchangePay"."RefuseRowChange"();
                """);

            migrationBuilder.DropTable(
                name: "ExchangeAccountLimits",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "ExchangePayDecisions",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "PayoutWithdrawals",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "PluginState",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "SettlementDestinations",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "SettlementEntries",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "SettlementPauses",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "SettlementPools",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "SettlementRuns",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropTable(
                name: "SettlementSteps",
                schema: "BTCPayServer.Plugins.ExchangePay");

            migrationBuilder.DropColumn(
                name: "SettlementCounted",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Deposits");

            migrationBuilder.DropColumn(
                name: "Capabilities",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "CapabilitiesAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "ForwardNetworks",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "KeyChangedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "MayTrade",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "MayWithdraw",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "MoneyKeyRefusedAt",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "PayPayouts",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts");

            migrationBuilder.DropColumn(
                name: "SettlementTarget",
                schema: "BTCPayServer.Plugins.ExchangePay",
                table: "Accounts");
        }
    }
}
