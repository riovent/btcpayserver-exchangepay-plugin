using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the deposits read from the exchanges: its key, how its states are stored, and its indexes.</summary>
internal sealed class DepositConfiguration : IEntityTypeConfiguration<DepositData>
{
    public void Configure(EntityTypeBuilder<DepositData> builder)
    {
        builder.ToTable("Deposits");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.State).HasConversion<string>();
        builder.Property(d => d.Attribution).HasConversion<string>();
        // A deposit is stored once per exchange account, whichever store read it.
        builder.HasIndex(d => new { d.AccountKey, d.DepositId }).IsUnique();
        builder.HasIndex(d => new { d.AccountKey, d.Timestamp });
        // One deposit pays one invoice, also where its exchange account is connected with two API keys
        // and so stored under two account keys (DepositService.OwnedTwins). Before a deposit gets an
        // owner, the rows of the same deposit under the other keys are asked for by the exchange's id
        // alone, which the unique index above cannot answer: it starts with the account key.
        builder.HasIndex(d => d.DepositId);
        builder.HasIndex(d => d.InvoiceId);
        builder.HasIndex(d => d.ReservationId);
        builder.HasIndex(d => d.Attribution);
        // Deposits are kept for good as well. What waits for something is a handful of them: the ones
        // whose payment can still change, the ones whose payment was never written, and the ones
        // nobody owns and no person decided about. The deposit watcher asks for the first two again
        // and again, the pages count and list all three, so each has an index that holds those rows
        // and no others. The conditions are SQL and repeat what DepositService.PaymentCanChange,
        // DepositService.ListOwedAsync and the filters of DepositQueries' lists say: PostgreSQL uses
        // such an index only for a query whose own condition includes the index's. QueryPlanTests
        // fails when the two no longer agree.
        builder.HasIndex(d => d.FirstSeen, ExchangePayDbContext.UnfinishedIndex)
            .HasFilter("\"InvoiceId\" IS NOT NULL AND (\"State\" IN ('Pending', 'Processing', 'Held') OR (\"PaymentId\" IS NOT NULL AND ((\"State\" = 'Settled' AND (\"PaymentStatus\" <> 'Settled' OR \"PaymentStatus\" IS NULL)) OR (\"State\" = 'Failed' AND (\"PaymentStatus\" <> 'Unaccounted' OR \"PaymentStatus\" IS NULL)))))");
        builder.HasIndex(d => d.FirstSeen, ExchangePayDbContext.PaymentOwedIndex)
            .HasFilter("\"InvoiceId\" IS NOT NULL AND \"PaymentId\" IS NULL");
        builder.HasIndex(d => d.FirstSeen, ExchangePayDbContext.UndecidedIndex)
            .HasFilter("\"InvoiceId\" IS NULL AND \"SetAsideAt\" IS NULL");
        // Every list of deposits is shown newest first, a page at a time.
        builder.HasIndex(d => d.FirstSeen);
        // The ledger's sweep (SettlementLedger.SweepAsync) asks every five minutes which deposits the
        // ledger counts wrongly. Nearly none do; these two indexes hold those and no others, the first
        // by store and time, so that the deposits from before a store's ledger started are not read.
        builder.HasIndex(d => new { d.StoreId, d.FirstSeen }, ExchangePayDbContext.UncountedIndex).HasFilter(ExchangePayDbContext.UncountedCondition);
        builder.HasIndex(d => d.Id, ExchangePayDbContext.MiscountedIndex).HasFilter(ExchangePayDbContext.MiscountedCondition);
        // What an account was credited with in an asset since a request left it is asked when nobody
        // knows what became of the request (CreditedSince): a handful of rows by the time they were
        // credited, whatever the exchange's own time of them is.
        builder.HasIndex(d => new { d.AccountKey, d.Asset, d.CreditedSeenAt }, ExchangePayDbContext.CreditedIndex);
    }
}
