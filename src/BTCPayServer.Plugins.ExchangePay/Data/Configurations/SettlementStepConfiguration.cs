using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the steps of the settlement runs: its key, how its states are stored, and its indexes.</summary>
internal sealed class SettlementStepConfiguration : IEntityTypeConfiguration<SettlementStepData>
{
    public void Configure(EntityTypeBuilder<SettlementStepData> builder)
    {
        builder.ToTable("SettlementSteps");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Kind).HasConversion<string>();
        builder.Property(s => s.State).HasConversion<string>();
        builder.Property(s => s.FromWallet).HasConversion<string>();
        builder.Property(s => s.ToWallet).HasConversion<string>();
        builder.HasIndex(s => new { s.RunId, s.Seq }).IsUnique();
        // A client id names one request for good. It is never given to a second row.
        builder.HasIndex(s => s.ClientId).IsUnique();
        builder.HasIndex(s => new { s.State, s.NextLookupAt });
        // The steps are kept for good. Whether a request left an account since its balance was read
        // is asked before every plan and by the hourly check: the newest requests are the end of this index.
        builder.HasIndex(s => s.RequestedAt).HasFilter("\"RequestedAt\" IS NOT NULL");
        // Whether the id a person gives is another request's.
        builder.HasIndex(s => s.ExternalId);
        // A step that was settled as not sent is looked for until a date of its own. Those whose date
        // has not passed are few; those that ever ended so are not.
        builder.HasIndex(s => s.LookupUntil, ExchangePayDbContext.LookedForStepIndex).HasFilter("\"State\" = 'NotSent'");
    }
}
