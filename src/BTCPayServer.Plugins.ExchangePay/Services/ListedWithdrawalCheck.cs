using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// Holds the withdrawal an exchange lists under an id against the request a person gave that id for, and
/// says what it found in the words the person reads. An id that fits by its amount alone can be the id of
/// a similar withdrawal, and then a payment that was never made would be booked as made.
/// <para>
/// Two things come of it. An entry that carries the client id of another request of this server is that
/// request's withdrawal and nothing else: it is refused, and the request is named. Anything else the entry
/// says against the request (another asset, address or memo, a client id this server never gave out) is
/// shown to the person, who can still say that it is the same withdrawal: exchanges write one address in
/// more than one way and rename assets, and a difference in writing must not leave a request that no
/// decision can close.
/// </para>
/// </summary>
public static class ListedWithdrawalCheck
{
    public const string MadeByOtherText = "The exchange lists this withdrawal as made by {0}, not by this request.";
    public const string SamePayoutText = "another request of this payout";
    public const string OtherPayoutText = "the request of payout {0}";
    public const string SameRunText = "another request of this run";
    public const string OtherRunText = "a request of run {0}";
    public const string OtherClientIdText = "The exchange lists this withdrawal under the id {0} of the request that made it. This request's id is {1}.";
    public const string OtherAssetText = "The exchange lists this id for a withdrawal of {0}. This request is for {1}.";
    public const string OtherAddressText = "The exchange lists this withdrawal as sent to {0}. This request is for {1}.";
    public const string OtherMemoText = "The exchange lists this withdrawal with the memo {0}. This request's memo is {1}.";
    public const string UnaskedMemoText = "The exchange lists this withdrawal with the memo {0}. This request has no memo.";
    public const string OtherMemoBehindText = "The exchange lists this withdrawal as sent to {0}. This request is for {1} with the memo {2}.";
    public const string UnaskedMemoBehindText = "The exchange lists this withdrawal as sent to {0}. This request is for {1} without a memo.";

    /// <summary>How much of a value an exchange lists is shown in a sentence.</summary>
    public const int ShownLength = 128;

    /// <summary>What the entry says against the request, and the sentence for it.</summary>
    public sealed record Difference(WithdrawalMismatch Kind, string Text);

    /// <summary>What the entry says against the request, or null. An entry that says nothing says nothing against it.</summary>
    public static Difference? Describe(WithdrawalStatus? listed, string asset, string? address, string? memo, string clientId)
    {
        if (listed is null || ListedWithdrawal.Contradicts(listed, asset, address, memo, clientId) is not { } kind)
            return null;
        var asked = !string.IsNullOrWhiteSpace(memo);
        var text = kind switch
        {
            WithdrawalMismatch.ClientId => Sentence(OtherClientIdText, listed.ClientId, clientId),
            WithdrawalMismatch.Asset => Sentence(OtherAssetText, listed.Asset, asset),
            WithdrawalMismatch.Address => Sentence(OtherAddressText, listed.Address, address),
            _ when !string.IsNullOrWhiteSpace(listed.Memo) => asked
                ? Sentence(OtherMemoText, listed.Memo, memo)
                : Sentence(UnaskedMemoText, listed.Memo),
            // The entry has no memo of its own and writes one behind the address.
            _ => asked
                ? Sentence(OtherMemoBehindText, listed.Address, address, memo)
                : Sentence(UnaskedMemoBehindText, listed.Address, address)
        };
        return new Difference(kind, text);
    }

    /// <summary>
    /// Whose withdrawal the entry is by the client id it carries, when that is another request of this
    /// server: the sentence that refuses the id, or null. A client id is given out once for good, so the
    /// entry of a withdrawal that carries one is the withdrawal of the request that holds it. Another
    /// store's request is not named.
    /// </summary>
    /// <param name="ownPayoutId">The payout of the request the id was given for, when it pays one.</param>
    /// <param name="ownRunId">The run of the request the id was given for, when it is a step of one.</param>
    public static async Task<string?> MadeByOtherAsync(ExchangePayDbContext db, string storeId, string ownClientId, string? listedClientId,
        string? ownPayoutId, string? ownRunId, CancellationToken cancellationToken)
    {
        var listed = listedClientId?.Trim();
        if (string.IsNullOrEmpty(listed) || string.Equals(listed, ownClientId, StringComparison.Ordinal))
            return null;
        var payout = await db.PayoutWithdrawals.AsNoTracking().Where(w => w.ClientId == listed)
            .Select(w => new { w.PayoutId, w.StoreId }).FirstOrDefaultAsync(cancellationToken);
        if (payout is not null)
            return By(payout.StoreId != storeId ? SettlementDecisions.OtherStoresRequestText
                : payout.PayoutId == ownPayoutId ? SamePayoutText
                : string.Format(CultureInfo.InvariantCulture, OtherPayoutText, payout.PayoutId));
        var run = await (
            from s in db.SettlementSteps.AsNoTracking()
            join r in db.SettlementRuns.AsNoTracking() on s.RunId equals r.Id
            where s.ClientId == listed
            select new { r.Id, r.StoreId }).FirstOrDefaultAsync(cancellationToken);
        return run is null ? null : By(run.StoreId != storeId ? SettlementDecisions.OtherStoresRequestText
            : run.Id == ownRunId ? SameRunText
            : string.Format(CultureInfo.InvariantCulture, OtherRunText, run.Id));

        static string By(string who) => string.Format(CultureInfo.InvariantCulture, MadeByOtherText, who);
    }

    private static string Sentence(string text, params string?[] values) =>
        string.Format(CultureInfo.InvariantCulture, text, [.. values.Select(Shown)]);

    /// <summary>
    /// A value an exchange lists, made safe to show in a sentence: no control or invisible characters,
    /// one space where it has any, and no longer than <see cref="ShownLength"/>.
    /// </summary>
    private static string Shown(string? value)
    {
        var words = (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => NameBook.Printable(word, ShownLength)).Where(word => word is not null);
        var shown = string.Join(' ', words);
        return shown.Length <= ShownLength ? shown : shown[..ShownLength];
    }
}
