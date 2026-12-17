using BTCPayServer.Abstractions.Contracts;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Data;

[PluginDatabase(ExchangePayConstants.MigrationsHistoryTable)]
public class ExchangePayDbContext : BasePluginDbContext<ExchangePayDbContext>
{
    public ExchangePayDbContext()
    {
    }

    public ExchangePayDbContext(DbContextOptions<ExchangePayDbContext> options) : base(options)
    {
    }

    /// <summary>The unique index that refuses the same claim twice among active reservations.</summary>
    public const string ClaimIndex = "IX_Reservations_LockKey";
    /// <summary>The exclusion constraint that refuses two active claims a single deposit could belong to.</summary>
    public const string ClaimExclusion = "EX_Reservations_ActiveClaims";
    /// <summary>The index that holds only the deposits of invoices whose payment can still change.</summary>
    public const string UnfinishedIndex = "IX_Deposits_Unfinished";
    /// <summary>The index that holds only the deposits of invoices that have no payment on record.</summary>
    public const string PaymentOwedIndex = "IX_Deposits_PaymentOwed";
    /// <summary>The index that holds only the deposits nobody owns and no person set aside.</summary>
    public const string UndecidedIndex = "IX_Deposits_Undecided";
    /// <summary>The index of the ledger's sweep that holds the settled, paid deposits the ledger has not counted.</summary>
    public const string UncountedIndex = "IX_Deposits_Uncounted";
    /// <summary>The index of the ledger's sweep that holds the counted deposits that no longer count as they are counted.</summary>
    public const string MiscountedIndex = "IX_Deposits_Miscounted";
    /// <summary>The deposits of an account in an asset, by the time this server first read them as credited.</summary>
    public const string CreditedIndex = "IX_Deposits_Credited";
    /// <summary>
    /// The condition of <see cref="UncountedIndex"/>: what <c>SettlementLedger.Counts</c> asks of a deposit
    /// apart from its store's ledger start, for a deposit that is not counted. The sweep's query repeats it
    /// word for word, because PostgreSQL uses the index only for a query whose own condition includes it.
    /// </summary>
    public const string UncountedCondition =
        "\"SettlementCounted\" IS NULL AND \"InvoiceId\" IS NOT NULL AND \"PaymentId\" IS NOT NULL AND \"State\" = 'Settled' " +
        "AND \"PaymentStatus\" = 'Settled' AND \"Amount\" > 0 AND NOT \"OutsideLedger\"";
    /// <summary>
    /// The condition of <see cref="MiscountedIndex"/>: a counted deposit that no longer counts, or not with
    /// the amount it was counted with. The ledger start is not in it, because starting a ledger clears the
    /// marks of the store's deposits.
    /// </summary>
    public const string MiscountedCondition =
        "\"SettlementCounted\" IS NOT NULL AND (\"InvoiceId\" IS NULL OR \"PaymentId\" IS NULL OR \"State\" <> 'Settled' " +
        "OR \"PaymentStatus\" IS NULL OR \"PaymentStatus\" <> 'Settled' OR \"SettlementCounted\" <> \"Amount\" OR \"OutsideLedger\")";
    /// <summary>The unique index against sending a gift card's code twice: one row per account and code that was redeemed or may have been.</summary>
    public const string OpenGiftCardIndex = "IX_GiftCardRedemptions_OpenCode";
    /// <summary>
    /// The condition of <see cref="OpenGiftCardIndex"/>, by the names the states are stored under: every
    /// state in which the code was redeemed, or nobody knows yet that it was not.
    /// </summary>
    public const string OpenGiftCardCondition = "\"State\" IN ('Sending', 'Unknown', 'Undecided', 'Redeemed')";
    /// <summary>The index that holds only the gift cards whose outcome is still looked up.</summary>
    public const string LookedUpGiftCardIndex = "IX_GiftCardRedemptions_LookedUp";
    /// <summary>The condition of <see cref="LookedUpGiftCardIndex"/>: the two states in which the code was sent and no outcome is known.</summary>
    public const string LookedUpGiftCardCondition = "\"State\" IN ('Sending', 'Unknown')";

    // What the database itself refuses for settlement and payouts, whatever the code does. Each name is
    // the one PostgreSQL reports when it refuses a row.
    /// <summary>The unique index that gives a store one pool per exchange account and asset.</summary>
    public const string PoolIndex = "IX_SettlementPools_StoreId_AccountKey_Asset";
    /// <summary>The check that no figure of a pool goes below zero: a run cannot take what is not there.</summary>
    public const string PoolNotNegativeCheck = "CK_SettlementPools_NotNegative";
    /// <summary>The check that a pool is never in credit and short at once: a shortfall is paid down first.</summary>
    public const string PoolAvailableOrShortfallCheck = "CK_SettlementPools_AvailableOrShortfall";
    /// <summary>The unique index that refuses a second ledger entry of one kind for the same step.</summary>
    public const string StepEntryIndex = "IX_SettlementEntries_StepId_Kind";
    /// <summary>The unique index that refuses a second ledger entry of one kind for the same payout withdrawal.</summary>
    public const string PayoutEntryIndex = "IX_SettlementEntries_PayoutWithdrawalId_Kind";
    /// <summary>The trigger that refuses to change or delete a ledger entry.</summary>
    public const string EntriesKeptTrigger = "TR_SettlementEntries_KeepRows";
    /// <summary>The trigger that refuses to change or delete a decision.</summary>
    public const string DecisionsKeptTrigger = "TR_ExchangePayDecisions_KeepRows";
    /// <summary>The unique index that lets a pool have one run that has not ended.</summary>
    public const string OpenRunIndex = "IX_SettlementRuns_PoolId";
    /// <summary>The unique index that lets one deposit at a destination be the arrival of one run only.</summary>
    public const string ArrivalIndex = "IX_SettlementRuns_DestinationId_ArrivalDepositId";
    /// <summary>The unique index that gives each place in a run to one step.</summary>
    public const string StepSeqIndex = "IX_SettlementSteps_RunId_Seq";
    /// <summary>The unique index that refuses a client id a step already has.</summary>
    public const string StepClientIdIndex = "IX_SettlementSteps_ClientId";
    /// <summary>The unique index that keeps one current destination per store, main account, asset and network.</summary>
    public const string CurrentDestinationIndex = "IX_SettlementDestinations_Current";
    /// <summary>The unique index that keeps one open pause per scope and reason.</summary>
    public const string OpenPauseIndex = "IX_SettlementPauses_Scope_Reason";
    /// <summary>The unique index that refuses a client id a payout withdrawal already has.</summary>
    public const string PayoutClientIdIndex = "IX_PayoutWithdrawals_ClientId";
    /// <summary>The unique index against paying twice: one row per payout that could still move money, or has.</summary>
    public const string OpenPayoutIndex = "IX_PayoutWithdrawals_PayoutId";
    /// <summary>The index that holds only the payout withdrawals that show a difference nobody noted.</summary>
    public const string UnnotedPayoutIndex = "IX_PayoutWithdrawals_Unnoted";
    /// <summary>
    /// What the stored column "Unnoted" of a payout withdrawal is computed from: what
    /// <c>PayoutWithdrawals.Difference</c> finds on a row nobody noted, by the names the states, BTCPay's
    /// marks, the fee mode, a person's figure and the exchange's figures are stored under.
    /// PayoutWithdrawalTests fails when the two no longer agree. It is a column, and not only the condition
    /// of <see cref="UnnotedPayoutIndex"/>, because PostgreSQL knows how many rows hold a value and cannot
    /// tell how many meet a condition that holds one column against another: asked by the condition it
    /// read every withdrawal of every store to count a handful. A row without a mark of BTCPay or
    /// without a figure makes a part of the condition neither true nor false, and the column holds no
    /// such answer: whatever is not true is stored as false. The amount with the fee is written for both
    /// fee modes as <c>PayoutWithdrawals.WithFee</c> computes it, the reported fee before the confirmed
    /// one. With the fee out of the amount that choice decides nothing here, because a reported fee other
    /// than the confirmed one is a difference already; it is kept so that the two rules read alike.
    /// </summary>
    public const string UnnotedPayoutCondition =
        "COALESCE(\"NotedAt\" IS NULL AND (\"State\" = 'Duplicate' OR (\"State\" = 'Failed' AND \"SyncedState\" = 'Completed') " +
        "OR (\"SyncedState\" = 'Cancelled' AND \"State\" IN ('Sending', 'Accepted', 'Unknown', 'Completed')) " +
        "OR (\"State\" = 'Completed' AND ((\"RawStatus\" = 'amount that left given by a person' AND \"Error\" IS NOT NULL) " +
        "OR (\"Fee\" IS NOT NULL AND ((\"FeeMode\" = 'FromAmount' AND \"Fee\" <> \"ConfirmedFee\") " +
        "OR (\"FeeMode\" = 'OnTop' AND \"Fee\" > \"ConfirmedFee\"))) " +
        "OR (\"ReportedAmount\" IS NOT NULL AND \"ReportedAmount\" <> \"RequestAmount\" AND \"ReportedAmount\" <> " +
        "CASE \"FeeMode\" WHEN 'OnTop' THEN \"RequestAmount\" + COALESCE(\"Fee\", \"ConfirmedFee\") " +
        "ELSE \"RequestAmount\" - COALESCE(\"Fee\", \"ConfirmedFee\") END)))), FALSE)";

    // Runs, their steps and the withdrawals that pay payouts are kept for good. The indexes below hold
    // the few rows a question is about, so that what the worker, the checks and a press on Send ask
    // costs the same however long a server has run. MoneyQueryPlanTests asks PostgreSQL about each.
    /// <summary>The index that holds only the ended payout withdrawals BTCPay Server has not heard the end of, in the order the worker takes them.</summary>
    public const string UnsyncedPayoutIndex = "IX_PayoutWithdrawals_Unsynced";
    /// <summary>
    /// The condition of <see cref="UnsyncedPayoutIndex"/>, written as the worker's question reaches
    /// PostgreSQL: the index is used only while the two say the same, which MoneyQueryPlanTests holds.
    /// </summary>
    public const string UnsyncedPayoutCondition = "\"SyncedState\" IS NULL OR \"SyncedState\" = 'InProgress'";
    /// <summary>The index that holds only the payout withdrawals that have not ended, by their exchange account.</summary>
    public const string OpenPayoutsOfAccountIndex = "IX_PayoutWithdrawals_Open";
    /// <summary>The index over the last day of the lookups for payout withdrawals that ended without having left.</summary>
    public const string LookedForPayoutIndex = "IX_PayoutWithdrawals_LookedFor";
    /// <summary>The index that finds every withdrawal of a payout, whatever its state, by the payout's id alone.</summary>
    public const string PayoutRowsIndex = "IX_PayoutWithdrawals_EveryPayoutId";
    /// <summary>The index over the transaction ids of the payout withdrawals in lower case, as a deposit is held against them.</summary>
    public const string PayoutTxIdIndex = "IX_PayoutWithdrawals_TxIdLower";
    /// <summary>The index that holds only the runs that have not ended, by their exchange account.</summary>
    public const string OpenRunsOfAccountIndex = "IX_SettlementRuns_Open";
    /// <summary>The index that holds only the transfers whose arrival is not awaited yet.</summary>
    public const string NotAwaitedRunIndex = "IX_SettlementRuns_NotAwaited";
    /// <summary>
    /// What the stored column "NotAwaited" of a run is computed from: a transfer to a main account whose
    /// arrival nobody awaits yet, by the names the kind and the arrival state are stored under.
    /// MoneyTableIndexesMigrationTests fails when the column and the two properties no longer agree.
    /// It is a column, and not only the condition of <see cref="NotAwaitedRunIndex"/>, because
    /// PostgreSQL multiplies the shares of two values to guess how many rows have both: with a third
    /// of the runs transfers and two thirds of all runs not awaited, it expected thousands of rows
    /// where there is none, and read every run and every step on each pass of the worker to find them.
    /// </summary>
    public const string NotAwaitedRunCondition = "COALESCE(\"Kind\" = 'Forward' AND \"ArrivalState\" = 'None', FALSE)";
    /// <summary>The index over the last day of the lookups for steps that were settled as not sent.</summary>
    public const string LookedForStepIndex = "IX_SettlementSteps_LookedFor";
    /// <summary>The index over the transaction ids of the withdrawals to a main account in lower case, as a deposit is held against them.</summary>
    public const string StepTxIdIndex = "IX_SettlementSteps_TxIdLower";

    public DbSet<AccountData> Accounts => Set<AccountData>();
    public DbSet<AccountCatalogueData> AccountCatalogues => Set<AccountCatalogueData>();
    public DbSet<ReservationData> Reservations => Set<ReservationData>();
    public DbSet<DepositData> Deposits => Set<DepositData>();
    public DbSet<AddressCacheData> AddressCache => Set<AddressCacheData>();
    public DbSet<StoreSettingsData> StoreSettings => Set<StoreSettingsData>();
    public DbSet<SettlementPoolData> SettlementPools => Set<SettlementPoolData>();
    public DbSet<SettlementEntryData> SettlementEntries => Set<SettlementEntryData>();
    public DbSet<SettlementRunData> SettlementRuns => Set<SettlementRunData>();
    public DbSet<SettlementStepData> SettlementSteps => Set<SettlementStepData>();
    public DbSet<SettlementDestinationData> SettlementDestinations => Set<SettlementDestinationData>();
    public DbSet<DecisionData> Decisions => Set<DecisionData>();
    public DbSet<SettlementPauseData> SettlementPauses => Set<SettlementPauseData>();
    public DbSet<ExchangeAccountLimitData> ExchangeAccountLimits => Set<ExchangeAccountLimitData>();
    public DbSet<PayoutWithdrawalData> PayoutWithdrawals => Set<PayoutWithdrawalData>();
    public DbSet<PluginStateData> PluginState => Set<PluginStateData>();
    public DbSet<GiftCardRedemptionData> GiftCardRedemptions => Set<GiftCardRedemptionData>();

    /// <summary>
    /// The database's clock, as of the start of the transaction when there is one. A time that is compared
    /// with times other server processes wrote comes from here: the clocks of two servers can differ.
    /// </summary>
    public async Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken = default) =>
        await Database.SqlQuery<DateTimeOffset>($"SELECT now() AS \"Value\"").SingleAsync(cancellationToken);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.HasDefaultSchema(ExchangePayConstants.DatabaseSchema);

        // Each table is described in a class of its own in Data/Configurations: its key, how its values are
        // stored, its checks and its indexes. The rules that keep an amount from being sold, sent or paid
        // twice are put into the database there, as constraints and unique indexes, so they hold in every
        // server process and after every crash. The conditions of the indexes are SQL and name states as
        // they are stored; MigrationTests fails when a name no longer matches its enum.
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ExchangePayDbContext).Assembly);
    }
}
