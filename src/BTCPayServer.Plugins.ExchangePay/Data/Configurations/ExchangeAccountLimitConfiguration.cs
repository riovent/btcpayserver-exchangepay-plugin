using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of what is known about the limits of an exchange account, one row an account.</summary>
internal sealed class ExchangeAccountLimitConfiguration : IEntityTypeConfiguration<ExchangeAccountLimitData>
{
    public void Configure(EntityTypeBuilder<ExchangeAccountLimitData> builder)
    {
        builder.ToTable("ExchangeAccountLimits");
        builder.HasKey(l => l.HoldKey);
    }
}
