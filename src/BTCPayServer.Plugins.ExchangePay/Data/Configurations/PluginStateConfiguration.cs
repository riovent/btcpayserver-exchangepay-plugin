using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the few values the plugin keeps for itself, one row a key.</summary>
internal sealed class PluginStateConfiguration : IEntityTypeConfiguration<PluginStateData>
{
    public void Configure(EntityTypeBuilder<PluginStateData> builder)
    {
        builder.ToTable("PluginState");
        builder.HasKey(s => s.Key);
    }
}
