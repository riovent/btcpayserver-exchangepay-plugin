using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the ledger of the settlement pools: its key, how the kind is stored, and its indexes.</summary>
internal sealed class SettlementEntryConfiguration : IEntityTypeConfiguration<SettlementEntryData>
{
    public void Configure(EntityTypeBuilder<SettlementEntryData> builder)
    {
        builder.ToTable("SettlementEntries");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Kind).HasConversion<string>();
        // The ledger of one pool, in the order it was written, and its sum for the hourly check.
        builder.HasIndex(x => new { x.PoolId, x.Id });
        // A finished step or payout is booked once: a second booking of the same kind is refused,
        // also when two processes book the same result at the same moment.
        builder.HasIndex(x => new { x.StepId, x.Kind }).IsUnique().HasFilter("\"StepId\" IS NOT NULL");
        builder.HasIndex(x => new { x.PayoutWithdrawalId, x.Kind }).IsUnique().HasFilter("\"PayoutWithdrawalId\" IS NOT NULL");
    }
}
