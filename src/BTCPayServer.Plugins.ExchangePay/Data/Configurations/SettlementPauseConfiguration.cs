using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the pauses of settlement: its key, how the reason is stored, and its index.</summary>
internal sealed class SettlementPauseConfiguration : IEntityTypeConfiguration<SettlementPauseData>
{
    public void Configure(EntityTypeBuilder<SettlementPauseData> builder)
    {
        builder.ToTable("SettlementPauses");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Reason).HasConversion<string>();
        builder.HasIndex(p => new { p.Scope, p.Reason }).IsUnique().HasFilter("\"LiftedAt\" IS NULL");
    }
}
