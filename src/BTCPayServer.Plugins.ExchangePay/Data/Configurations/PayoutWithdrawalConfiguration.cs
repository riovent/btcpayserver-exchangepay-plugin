using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BTCPayServer.Plugins.ExchangePay.Data.Configurations;

/// <summary>The table of the withdrawals that pay payouts: its key, how its states are stored, and its indexes.</summary>
internal sealed class PayoutWithdrawalConfiguration : IEntityTypeConfiguration<PayoutWithdrawalData>
{
    public void Configure(EntityTypeBuilder<PayoutWithdrawalData> builder)
    {
        builder.ToTable("PayoutWithdrawals");
        builder.HasKey(w => w.Id);
        builder.Property(w => w.FeeMode).HasConversion<string>();
        builder.Property(w => w.State).HasConversion<string>();
        builder.HasIndex(w => w.ClientId).IsUnique();
        // The rule against paying twice: a payout gets a new row only when every earlier row ended in
        // a state that says nothing left the account.
        builder.HasIndex(w => w.PayoutId).IsUnique().HasFilter("\"State\" NOT IN ('Refused', 'Failed', 'NotSent', 'TakenBack', 'Duplicate')");
        builder.HasIndex(w => new { w.StoreId, w.State });
        builder.HasIndex(w => new { w.State, w.NextLookupAt });
        // The list of the ended withdrawals, newest first and a page at a time, and the same order
        // within one asset for the list's filter and for the question which assets were ever paid out.
        builder.HasIndex(w => new { w.StoreId, w.FinishedAt, w.Id });
        builder.HasIndex(w => new { w.StoreId, w.Asset, w.FinishedAt, w.Id });
        // Every withdrawal of one payout, whatever its state: the search of the list, the page of a
        // withdrawal and the Send page ask for them within a store, and a press on Send, the look for
        // an earlier withdrawal that left after all and its settling ask by the payout's id alone.
        builder.HasIndex(w => w.PayoutId, ExchangePayDbContext.PayoutRowsIndex);
        // Nearly every withdrawal ends without a difference. The pages ask on every look which ones
        // show one that nobody noted; the database keeps that as a column of the row, and this index
        // holds those rows and no others.
        builder.Property(w => w.Unnoted).HasComputedColumnSql(ExchangePayDbContext.UnnotedPayoutCondition, stored: true);
        builder.HasIndex(w => new { w.StoreId, w.CreatedAt }, ExchangePayDbContext.UnnotedPayoutIndex).HasFilter("\"Unnoted\"");
        // The withdrawals are kept for good, and nearly all of them have ended and are known to BTCPay
        // Server. What is asked without anybody asking, and before money is sent, is about the few that
        // are not: each index below holds those, or leads straight to the rows of one account.
        // The worker asks on every pass which ended withdrawals BTCPay Server has not heard the end of.
        builder.HasIndex(w => w.UpdatedAt, ExchangePayDbContext.UnsyncedPayoutIndex).HasFilter(ExchangePayDbContext.UnsyncedPayoutCondition);
        // What the ledger claims on an account, and whether anything is on its way from it or from a
        // store: asked before every plan, by the hourly check, before an account is removed and before
        // a ledger starts again.
        builder.HasIndex(w => w.AccountKey, ExchangePayDbContext.OpenPayoutsOfAccountIndex).HasFilter("\"FinishedAt\" IS NULL");
        // Whether a request left an account since its balance was read: asked before every plan and
        // by the hourly check.
        builder.HasIndex(w => new { w.AccountKey, w.RequestedAt });
        // A withdrawal that ended without having left is looked for until a date of its own. Those
        // whose date has not passed are few; those that ever ended so are not.
        builder.HasIndex(w => w.LookupUntil, ExchangePayDbContext.LookedForPayoutIndex).HasFilter("\"State\" IN ('NotSent', 'Failed')");
        // Whether the id a person gives is another request's on the same exchange account.
        builder.HasIndex(w => new { w.HoldKey, w.ExternalId });
    }
}
