using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the reservations, the claims invoices hold on deposits: its key, how its modes are stored, and its indexes.</summary>
internal sealed class ReservationConfiguration : IEntityTypeConfiguration<ReservationData>
{
    public void Configure(EntityTypeBuilder<ReservationData> builder)
    {
        builder.ToTable("Reservations");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Mode).HasConversion<string>();
        builder.Property(r => r.Scope).HasConversion<string>();
        // The backstop: whatever the code does, two active reservations never share a claim. The
        // migration adds a second one that this model cannot describe, an exclusion constraint
        // (ClaimExclusion) that also refuses two active claims that overlap without being the same.
        builder.HasIndex(r => r.LockKey).IsUnique().HasFilter("\"Active\"");
        builder.HasIndex(r => r.BucketKey).HasFilter("\"Active\"");
        builder.HasIndex(r => r.InvoiceId);
        builder.HasIndex(r => new { r.AccountKey, r.LateUntil });
        builder.HasIndex(r => r.ReleaseAt).HasFilter("\"Active\"");
        builder.HasIndex(r => new { r.StoreId, r.Active });
        // Reservations are kept for good, so what runs all the time must not read all of them. The
        // deposit watcher asks every two seconds for the claims that are held or whose late window is
        // open, on every account: the held ones come from an index over active rows, the late ones from
        // this one.
        builder.HasIndex(r => r.LateUntil);
        // Crediting a deposit asks for the reservations of one account that are held or were given back
        // after a point in time. Without this it reads every reservation the account ever had.
        builder.HasIndex(r => new { r.AccountKey, r.ReleasedAt });
        // Every new invoice asks when each account that could take it last took a reservation for the
        // asset: the end of this index.
        builder.HasIndex(r => new { r.AccountKey, r.Asset, r.CreatedAt });
        // The page of a deposit nobody owns suggests the store's invoices that asked for its asset in
        // the days before it arrived, and the deposits page asks which assets the store's invoices
        // ever asked for.
        builder.HasIndex(r => new { r.StoreId, r.Asset, r.From });
    }
}
