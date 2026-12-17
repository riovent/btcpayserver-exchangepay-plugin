using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the decisions people took: its key, how the details are stored, and its indexes.</summary>
internal sealed class DecisionConfiguration : IEntityTypeConfiguration<DecisionData>
{
    public void Configure(EntityTypeBuilder<DecisionData> builder)
    {
        builder.ToTable("ExchangePayDecisions");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Details).HasColumnType("jsonb");
        // Decisions are kept for good, and most are about something else: who decided about a run, a
        // payout withdrawal or a gift card is looked up by it, for every row a list shows.
        builder.HasIndex(d => d.RunId).HasFilter("\"RunId\" IS NOT NULL");
        builder.HasIndex(d => d.PayoutWithdrawalId).HasFilter("\"PayoutWithdrawalId\" IS NOT NULL");
        builder.HasIndex(d => d.GiftCardId).HasFilter("\"GiftCardId\" IS NOT NULL");
    }
}
