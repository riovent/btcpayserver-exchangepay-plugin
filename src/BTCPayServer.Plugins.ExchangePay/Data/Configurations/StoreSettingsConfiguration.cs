using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the settings of a store, one row a store.</summary>
internal sealed class StoreSettingsConfiguration : IEntityTypeConfiguration<StoreSettingsData>
{
    public void Configure(EntityTypeBuilder<StoreSettingsData> builder)
    {
        builder.ToTable("StoreSettings");
        builder.HasKey(s => s.StoreId);
        builder.Property(s => s.Settings).HasColumnType("jsonb");
    }
}
