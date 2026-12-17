using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the gift cards entered at a checkout: its key, how its states are stored, and its indexes.</summary>
internal sealed class GiftCardRedemptionConfiguration : IEntityTypeConfiguration<GiftCardRedemptionData>
{
    public void Configure(EntityTypeBuilder<GiftCardRedemptionData> builder)
    {
        builder.ToTable("GiftCardRedemptions");
        builder.HasKey(g => g.Id);
        builder.Property(g => g.State).HasConversion<string>();
        builder.Property(g => g.Refusal).HasConversion<string>();
        // The rule against sending a code twice: an account has one row per code that was redeemed or
        // may have been. A code the exchange turned down, or that was found not redeemed, can be entered
        // again.
        builder.HasIndex(g => new { g.AccountKey, g.CodeHash }, ExchangePayDbContext.OpenGiftCardIndex).IsUnique()
            .HasFilter(ExchangePayDbContext.OpenGiftCardCondition);
        // How many entries the exchange turned down on an account lately, asked before every entry, and
        // which cards may have been credited to it since a balance was read.
        builder.HasIndex(g => new { g.AccountKey, g.CreatedAt });
        // The few whose outcome is still looked up, in the order the worker takes them.
        builder.HasIndex(g => g.NextLookupAt, ExchangePayDbContext.LookedUpGiftCardIndex).HasFilter(ExchangePayDbContext.LookedUpGiftCardCondition);
        // The list of a store's entries, newest first and a page at a time, and those of one invoice.
        builder.HasIndex(g => new { g.StoreId, g.CreatedAt, g.Id });
        builder.HasIndex(g => g.InvoiceId);
        // A store's entries of one state, in the order of their time: the few that wait for a person,
        // which the list names first and the dashboard counts, and the list narrowed to a state.
        builder.HasIndex(g => new { g.StoreId, g.State, g.CreatedAt, g.Id });
    }
}
