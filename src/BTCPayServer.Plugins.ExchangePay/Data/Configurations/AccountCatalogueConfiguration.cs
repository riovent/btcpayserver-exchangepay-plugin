using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>
/// The table of the assets and networks read from the exchanges, one row per account. The row belongs to
/// its account and is removed with it by the database itself, whoever removes the account.
/// </summary>
internal sealed class AccountCatalogueConfiguration : IEntityTypeConfiguration<AccountCatalogueData>
{
    public void Configure(EntityTypeBuilder<AccountCatalogueData> builder)
    {
        builder.ToTable("AccountCatalogues");
        builder.HasKey(c => c.AccountId);
        builder.Property(c => c.Networks).HasColumnType("jsonb");
        builder.HasOne<AccountData>().WithOne().HasForeignKey<AccountCatalogueData>(c => c.AccountId).OnDelete(DeleteBehavior.Cascade);
    }
}
