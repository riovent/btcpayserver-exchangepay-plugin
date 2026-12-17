using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the exchange accounts a store connected: its key, how the role and the lists it keeps are stored, and its indexes.</summary>
internal sealed class AccountConfiguration : IEntityTypeConfiguration<AccountData>
{
    public void Configure(EntityTypeBuilder<AccountData> builder)
    {
        builder.ToTable("Accounts");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Role).HasConversion<string>();
        builder.Property(a => a.ForwardNetworks).HasColumnType("jsonb");
        builder.Property(a => a.Capabilities).HasColumnType("jsonb");
        builder.HasIndex(a => new { a.StoreId, a.Priority });
        builder.HasIndex(a => a.AccountKey);
    }
}
