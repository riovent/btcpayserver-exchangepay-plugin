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
    /// <summary>
    /// The condition of <see cref="UncountedIndex"/>: what <c>SettlementLedger.Counts</c> asks of a deposit
    /// apart from its store's ledger start, for a deposit that is not counted. The sweep's query repeats it
    /// word for word, because PostgreSQL uses the index only for a query whose own condition includes it.
    /// </summary>
    public const string UncountedCondition =
        "\"SettlementCounted\" IS NULL AND \"InvoiceId\" IS NOT NULL AND \"PaymentId\" IS NOT NULL AND \"State\" = 'Settled' " +
        "AND \"PaymentStatus\" = 'Settled' AND \"Amount\" > 0";
    /// <summary>
    /// The condition of <see cref="MiscountedIndex"/>: a counted deposit that no longer counts, or not with
    /// the amount it was counted with. The ledger start is not in it, because starting a ledger clears the
    /// marks of the store's deposits.
    /// </summary>
    public const string MiscountedCondition =
        "\"SettlementCounted\" IS NOT NULL AND (\"InvoiceId\" IS NULL OR \"PaymentId\" IS NULL OR \"State\" <> 'Settled' " +
        "OR \"PaymentStatus\" IS NULL OR \"PaymentStatus\" <> 'Settled' OR \"SettlementCounted\" <> \"Amount\")";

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
    /// The condition of <see cref="UnnotedPayoutIndex"/>: what <c>PayoutWithdrawals.Difference</c> finds on
    /// a row nobody noted, by the names the states, BTCPay's marks, the fee mode and a person's figure are
    /// stored under. The pages' query repeats it word for word, because PostgreSQL uses the index only for
    /// a query whose own condition includes it. PayoutWithdrawalTests fails when the two no longer agree.
    /// </summary>
    public const string UnnotedPayoutCondition =
        "\"NotedAt\" IS NULL AND (\"State\" = 'Duplicate' OR (\"State\" = 'Failed' AND \"SyncedState\" = 'Completed') " +
        "OR (\"SyncedState\" = 'Cancelled' AND \"State\" IN ('Sending', 'Accepted', 'Unknown', 'Completed')) " +
        "OR (\"State\" = 'Completed' AND ((\"RawStatus\" = 'amount that left given by a person' AND \"Error\" IS NOT NULL) " +
        "OR (\"FeeMode\" = 'FromAmount' AND \"Fee\" IS NOT NULL AND \"Fee\" <> \"ConfirmedFee\"))))";

    public DbSet<AccountData> Accounts => Set<AccountData>();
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

        modelBuilder.Entity<AccountData>(e =>
        {
            e.ToTable("Accounts");
            e.HasKey(a => a.Id);
            e.Property(a => a.Role).HasConversion<string>();
            e.Property(a => a.Catalogue).HasColumnType("jsonb");
            e.Property(a => a.ForwardNetworks).HasColumnType("jsonb");
            e.Property(a => a.Capabilities).HasColumnType("jsonb");
            e.HasIndex(a => new { a.StoreId, a.Priority });
            e.HasIndex(a => a.AccountKey);
        });

        modelBuilder.Entity<ReservationData>(e =>
        {
            e.ToTable("Reservations");
            e.HasKey(r => r.Id);
            e.Property(r => r.Mode).HasConversion<string>();
            e.Property(r => r.Scope).HasConversion<string>();
            // The backstop: whatever the code does, two active reservations never share a claim. The
            // migration adds a second one that this model cannot describe, an exclusion constraint
            // (ClaimExclusion) that also refuses two active claims that overlap without being the same.
            e.HasIndex(r => r.LockKey).IsUnique().HasFilter("\"Active\"");
            e.HasIndex(r => r.BucketKey).HasFilter("\"Active\"");
            e.HasIndex(r => r.InvoiceId);
            e.HasIndex(r => new { r.AccountKey, r.LateUntil });
            e.HasIndex(r => r.ReleaseAt).HasFilter("\"Active\"");
            e.HasIndex(r => new { r.StoreId, r.Active });
            // Reservations are kept for good, so what runs all the time must not read all of them. The
            // deposit watcher asks every two seconds for the claims that are held or whose late window is
            // open, on every account: the held ones come from an index over active rows, the late ones from
            // this one.
            e.HasIndex(r => r.LateUntil);
            // Crediting a deposit asks for the reservations of one account that are held or were given back
            // after a point in time. Without this it reads every reservation the account ever had.
            e.HasIndex(r => new { r.AccountKey, r.ReleasedAt });
            // Every new invoice asks when each account that could take it last took a reservation for the
            // asset: the end of this index.
            e.HasIndex(r => new { r.AccountKey, r.Asset, r.CreatedAt });
            // The page of a deposit nobody owns suggests the store's invoices that asked for its asset in
            // the days before it arrived, and the deposits page asks which assets the store's invoices
            // ever asked for.
            e.HasIndex(r => new { r.StoreId, r.Asset, r.From });
        });

        modelBuilder.Entity<DepositData>(e =>
        {
            e.ToTable("Deposits");
            e.HasKey(d => d.Id);
            e.Property(d => d.State).HasConversion<string>();
            e.Property(d => d.Attribution).HasConversion<string>();
            // A deposit is stored once per exchange account, whichever store read it.
            e.HasIndex(d => new { d.AccountKey, d.DepositId }).IsUnique();
            e.HasIndex(d => new { d.AccountKey, d.Timestamp });
            e.HasIndex(d => d.InvoiceId);
            e.HasIndex(d => d.ReservationId);
            e.HasIndex(d => d.Attribution);
            // Deposits are kept for good as well. What waits for something is a handful of them: the ones
            // whose payment can still change, the ones whose payment was never written, and the ones
            // nobody owns and no person decided about. The deposit watcher asks for the first two again
            // and again, the pages count and list all three, so each has an index that holds those rows
            // and no others. The conditions are SQL and repeat what DepositService.PaymentCanChange,
            // DepositService.ListOwedAsync and the filters of DepositService's lists say: PostgreSQL uses
            // such an index only for a query whose own condition includes the index's. QueryPlanTests
            // fails when the two no longer agree.
            e.HasIndex(d => d.FirstSeen, UnfinishedIndex)
                .HasFilter("\"InvoiceId\" IS NOT NULL AND (\"State\" IN ('Pending', 'Processing', 'Held') OR (\"PaymentId\" IS NOT NULL AND ((\"State\" = 'Settled' AND (\"PaymentStatus\" <> 'Settled' OR \"PaymentStatus\" IS NULL)) OR (\"State\" = 'Failed' AND (\"PaymentStatus\" <> 'Unaccounted' OR \"PaymentStatus\" IS NULL)))))");
            e.HasIndex(d => d.FirstSeen, PaymentOwedIndex)
                .HasFilter("\"InvoiceId\" IS NOT NULL AND \"PaymentId\" IS NULL");
            e.HasIndex(d => d.FirstSeen, UndecidedIndex)
                .HasFilter("\"InvoiceId\" IS NULL AND \"SetAsideAt\" IS NULL");
            // Every list of deposits is shown newest first, a page at a time.
            e.HasIndex(d => d.FirstSeen);
            // The ledger's sweep (SettlementLedger.SweepAsync) asks every five minutes which deposits the
            // ledger counts wrongly. Nearly none do; these two indexes hold those and no others, the first
            // by store and time, so that the deposits from before a store's ledger started are not read.
            e.HasIndex(d => new { d.StoreId, d.FirstSeen }, UncountedIndex).HasFilter(UncountedCondition);
            e.HasIndex(d => d.Id, MiscountedIndex).HasFilter(MiscountedCondition);
        });

        modelBuilder.Entity<AddressCacheData>(e =>
        {
            e.ToTable("AddressCache");
            e.HasKey(a => new { a.AccountId, a.Asset, a.Chain });
        });

        modelBuilder.Entity<StoreSettingsData>(e =>
        {
            e.ToTable("StoreSettings");
            e.HasKey(s => s.StoreId);
            e.Property(s => s.Settings).HasColumnType("jsonb");
        });

        // Settlement and payouts. The rules that keep an amount from being sold, sent or paid twice are
        // put into the database here, as constraints and unique indexes, so they hold in every server
        // process and after every crash. The conditions of the indexes are SQL and name states as they
        // are stored; MigrationTests fails when a name no longer matches its enum.
        modelBuilder.Entity<SettlementPoolData>(e =>
        {
            e.ToTable("SettlementPools", t =>
            {
                t.HasCheckConstraint(PoolNotNegativeCheck, "\"Available\" >= 0 AND \"Reserved\" >= 0 AND \"Shortfall\" >= 0");
                t.HasCheckConstraint(PoolAvailableOrShortfallCheck, "\"Available\" = 0 OR \"Shortfall\" = 0");
            });
            e.HasKey(p => p.Id);
            e.HasIndex(p => new { p.StoreId, p.AccountKey, p.Asset }).IsUnique();
            // The worker asks every few seconds which pools are due. Most pools have nothing due.
            e.HasIndex(p => p.PlanAfter).HasFilter("\"PlanAfter\" IS NOT NULL");
        });

        modelBuilder.Entity<SettlementEntryData>(e =>
        {
            e.ToTable("SettlementEntries");
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasConversion<string>();
            // The ledger of one pool, in the order it was written, and its sum for the hourly check.
            e.HasIndex(x => new { x.PoolId, x.Id });
            // A finished step or payout is booked once: a second booking of the same kind is refused,
            // also when two processes book the same result at the same moment.
            e.HasIndex(x => new { x.StepId, x.Kind }).IsUnique().HasFilter("\"StepId\" IS NOT NULL");
            e.HasIndex(x => new { x.PayoutWithdrawalId, x.Kind }).IsUnique().HasFilter("\"PayoutWithdrawalId\" IS NOT NULL");
        });

        modelBuilder.Entity<SettlementRunData>(e =>
        {
            e.ToTable("SettlementRuns");
            e.HasKey(r => r.Id);
            e.Property(r => r.Kind).HasConversion<string>();
            e.Property(r => r.State).HasConversion<string>();
            e.Property(r => r.ArrivalState).HasConversion<string>();
            // One run at a time per pool: two runs would both count on the same amount.
            e.HasIndex(r => r.PoolId).IsUnique().HasFilter("\"State\" IN ('AwaitingApproval', 'Ready', 'Running', 'NeedsPerson')");
            // A deposit at the main account proves the arrival of one transfer, not of two.
            e.HasIndex(r => new { r.DestinationId, r.ArrivalDepositId }).IsUnique().HasFilter("\"ArrivalDepositId\" IS NOT NULL");
            e.HasIndex(r => new { r.StoreId, r.State });
            // The worker's two questions: which runs can be taken up, and which transfers are still
            // looked for at the main account. Runs are kept for good, so neither may read them all.
            e.HasIndex(r => new { r.State, r.LeaseUntil });
            e.HasIndex(r => r.ArrivalState).HasFilter("\"ArrivalState\" IN ('Waiting', 'Overdue')");
            // The Settlement page lists the ended runs newest first, a page at a time: the first index is
            // that order. The two after it are the same order within one account and within one kind, so
            // that a filter for an account or a kind that seldom has a run finds its page without reading
            // every run the store ever ended.
            e.HasIndex(r => new { r.StoreId, r.FinishedAt, r.Id });
            e.HasIndex(r => new { r.StoreId, r.AccountId, r.FinishedAt, r.Id });
            e.HasIndex(r => new { r.StoreId, r.Kind, r.FinishedAt, r.Id });
            // When a transfer last arrived at an address is the end of this index: the page asks it for
            // every address in use, and must not read every transfer that was ever sent there.
            e.HasIndex(r => new { r.DestinationId, r.ArrivedAt }).HasFilter("\"ArrivedAt\" IS NOT NULL");
        });

        modelBuilder.Entity<SettlementStepData>(e =>
        {
            e.ToTable("SettlementSteps");
            e.HasKey(s => s.Id);
            e.Property(s => s.Kind).HasConversion<string>();
            e.Property(s => s.State).HasConversion<string>();
            e.Property(s => s.FromWallet).HasConversion<string>();
            e.Property(s => s.ToWallet).HasConversion<string>();
            e.HasIndex(s => new { s.RunId, s.Seq }).IsUnique();
            // A client id names one request for good. It is never given to a second row.
            e.HasIndex(s => s.ClientId).IsUnique();
            e.HasIndex(s => new { s.State, s.NextLookupAt });
        });

        modelBuilder.Entity<SettlementDestinationData>(e =>
        {
            e.ToTable("SettlementDestinations");
            e.HasKey(d => d.Id);
            e.HasIndex(d => new { d.StoreId, d.MainAccountId, d.Asset, d.NetworkId }, CurrentDestinationIndex)
                .IsUnique().HasFilter("\"ReplacedAt\" IS NULL");
        });

        modelBuilder.Entity<DecisionData>(e =>
        {
            e.ToTable("ExchangePayDecisions");
            e.HasKey(d => d.Id);
            e.Property(d => d.Details).HasColumnType("jsonb");
            // Decisions are kept for good, and most are about something else: who decided about a run or a
            // payout withdrawal is looked up by it, for every row a list shows.
            e.HasIndex(d => d.RunId).HasFilter("\"RunId\" IS NOT NULL");
            e.HasIndex(d => d.PayoutWithdrawalId).HasFilter("\"PayoutWithdrawalId\" IS NOT NULL");
        });

        modelBuilder.Entity<SettlementPauseData>(e =>
        {
            e.ToTable("SettlementPauses");
            e.HasKey(p => p.Id);
            e.Property(p => p.Reason).HasConversion<string>();
            e.HasIndex(p => new { p.Scope, p.Reason }).IsUnique().HasFilter("\"LiftedAt\" IS NULL");
        });

        modelBuilder.Entity<ExchangeAccountLimitData>(e =>
        {
            e.ToTable("ExchangeAccountLimits");
            e.HasKey(l => l.HoldKey);
        });

        modelBuilder.Entity<PayoutWithdrawalData>(e =>
        {
            e.ToTable("PayoutWithdrawals");
            e.HasKey(w => w.Id);
            e.Property(w => w.FeeMode).HasConversion<string>();
            e.Property(w => w.State).HasConversion<string>();
            e.HasIndex(w => w.ClientId).IsUnique();
            // The rule against paying twice: a payout gets a new row only when every earlier row ended in
            // a state that says nothing left the account.
            e.HasIndex(w => w.PayoutId).IsUnique().HasFilter("\"State\" NOT IN ('Refused', 'Failed', 'NotSent', 'TakenBack', 'Duplicate')");
            e.HasIndex(w => new { w.StoreId, w.State });
            e.HasIndex(w => new { w.State, w.NextLookupAt });
            // The list of the ended withdrawals, newest first and a page at a time, and the same order
            // within one asset for the list's filter and for the question which assets were ever paid out.
            e.HasIndex(w => new { w.StoreId, w.FinishedAt, w.Id });
            e.HasIndex(w => new { w.StoreId, w.Asset, w.FinishedAt, w.Id });
            // Every withdrawal of one payout, whatever its state: the search of the list, the page of a
            // withdrawal and the Send page ask for them.
            e.HasIndex(w => new { w.StoreId, w.PayoutId });
            // Nearly every withdrawal ends without a difference. The pages ask on every look which ones
            // show one that nobody noted; this index holds those and no others.
            e.HasIndex(w => new { w.StoreId, w.CreatedAt }, UnnotedPayoutIndex).HasFilter(UnnotedPayoutCondition);
        });

        modelBuilder.Entity<PluginStateData>(e =>
        {
            e.ToTable("PluginState");
            e.HasKey(s => s.Key);
        });
    }
}
