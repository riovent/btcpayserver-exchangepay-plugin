using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the addresses settlement sends to: its key and its index.</summary>
internal sealed class SettlementDestinationConfiguration : IEntityTypeConfiguration<SettlementDestinationData>
{
    public void Configure(EntityTypeBuilder<SettlementDestinationData> builder)
    {
        builder.ToTable("SettlementDestinations");
        builder.HasKey(d => d.Id);
        builder.HasIndex(d => new { d.StoreId, d.MainAccountId, d.Asset, d.NetworkId }, ExchangePayDbContext.CurrentDestinationIndex)
            .IsUnique().HasFilter("\"ReplacedAt\" IS NULL");
    }
}
