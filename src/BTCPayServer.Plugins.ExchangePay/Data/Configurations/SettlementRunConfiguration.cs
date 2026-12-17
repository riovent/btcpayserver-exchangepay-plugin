using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the settlement runs: its key, how its states are stored, and its indexes.</summary>
internal sealed class SettlementRunConfiguration : IEntityTypeConfiguration<SettlementRunData>
{
    public void Configure(EntityTypeBuilder<SettlementRunData> builder)
    {
        builder.ToTable("SettlementRuns");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Kind).HasConversion<string>();
        builder.Property(r => r.State).HasConversion<string>();
        builder.Property(r => r.ArrivalState).HasConversion<string>();
        // One run at a time per pool: two runs would both count on the same amount.
        builder.HasIndex(r => r.PoolId).IsUnique().HasFilter("\"State\" IN ('AwaitingApproval', 'Ready', 'Running', 'NeedsPerson')");
        // A deposit at the main account proves the arrival of one transfer, not of two.
        builder.HasIndex(r => new { r.DestinationId, r.ArrivalDepositId }).IsUnique().HasFilter("\"ArrivalDepositId\" IS NOT NULL");
        builder.HasIndex(r => new { r.StoreId, r.State });
        // The worker's two questions: which runs can be taken up, and which transfers are still
        // looked for at the main account. Runs are kept for good, so neither may read them all.
        builder.HasIndex(r => new { r.State, r.LeaseUntil });
        builder.HasIndex(r => r.ArrivalState).HasFilter("\"ArrivalState\" IN ('Waiting', 'Overdue')");
        // The Settlement page lists the ended runs newest first, a page at a time: the first index is
        // that order. The two after it are the same order within one account and within one kind, so
        // that a filter for an account or a kind that seldom has a run finds its page without reading
        // every run the store ever ended.
        builder.HasIndex(r => new { r.StoreId, r.FinishedAt, r.Id });
        builder.HasIndex(r => new { r.StoreId, r.AccountId, r.FinishedAt, r.Id });
        builder.HasIndex(r => new { r.StoreId, r.Kind, r.FinishedAt, r.Id });
        // When a transfer last arrived at an address is the end of this index: the page asks it for
        // every address in use, and must not read every transfer that was ever sent there.
        builder.HasIndex(r => new { r.DestinationId, r.ArrivedAt }).HasFilter("\"ArrivedAt\" IS NOT NULL");
        // What the ledger claims on an account, whether a pool, an account, a store or a destination
        // has a run that has not ended: asked on every pass of the worker, before every plan and by the
        // hourly check. Nearly every run has ended, and this index holds the others.
        builder.HasIndex(r => r.AccountKey, ExchangePayDbContext.OpenRunsOfAccountIndex).HasFilter("\"FinishedAt\" IS NULL");
        // When a pool's last run ended, and whether it has one that has not: asked before every plan.
        builder.HasIndex(r => new { r.PoolId, r.FinishedAt });
        // What a store sold in the last 24 hours, for its daily limit: asked before every sale is planned.
        builder.HasIndex(r => new { r.StoreId, r.Kind, r.CreatedAt });
        // The worker asks on every pass which transfers have left and are not awaited yet. The database
        // keeps "a transfer nobody awaits yet" as a column of the row, and this index holds those rows.
        builder.Property(r => r.NotAwaited).HasComputedColumnSql(ExchangePayDbContext.NotAwaitedRunCondition, stored: true);
        builder.HasIndex(r => r.Id, ExchangePayDbContext.NotAwaitedRunIndex).HasFilter("\"NotAwaited\"");
    }
}
