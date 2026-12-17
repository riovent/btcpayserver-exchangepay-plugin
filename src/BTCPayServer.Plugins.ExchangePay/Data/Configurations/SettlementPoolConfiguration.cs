using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the settlement pools: its key, its checks and its indexes.</summary>
internal sealed class SettlementPoolConfiguration : IEntityTypeConfiguration<SettlementPoolData>
{
    public void Configure(EntityTypeBuilder<SettlementPoolData> builder)
    {
        builder.ToTable("SettlementPools", t =>
        {
            t.HasCheckConstraint(ExchangePayDbContext.PoolNotNegativeCheck, "\"Available\" >= 0 AND \"Reserved\" >= 0 AND \"Shortfall\" >= 0");
            t.HasCheckConstraint(ExchangePayDbContext.PoolAvailableOrShortfallCheck, "\"Available\" = 0 OR \"Shortfall\" = 0");
        });
        builder.HasKey(p => p.Id);
        builder.HasIndex(p => new { p.StoreId, p.AccountKey, p.Asset }).IsUnique();
        // The worker asks every few seconds which pools are due. Most pools have nothing due.
        builder.HasIndex(p => p.PlanAfter).HasFilter("\"PlanAfter\" IS NOT NULL");
    }
}
