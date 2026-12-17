using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the deposit addresses read from the exchanges, one per account, asset and chain.</summary>
internal sealed class AddressCacheConfiguration : IEntityTypeConfiguration<AddressCacheData>
{
    public void Configure(EntityTypeBuilder<AddressCacheData> builder)
    {
        builder.ToTable("AddressCache");
        builder.HasKey(a => new { a.AccountId, a.Asset, a.Chain });
    }
}
