using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Matching;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>Which deposits the list shows.</summary>
public static class DepositLists
{
    /// <summary>No invoice owns them and nobody set them aside: they wait for a decision.</summary>
    public const string Open = "open";
    /// <summary>A person said they are not payments.</summary>
    public const string Aside = "aside";
    /// <summary>They belong to an invoice of the store, whatever their payment is for that invoice.</summary>
    public const string Credited = "credited";
    /// <summary>
    /// Among the ones with an invoice: final at the exchange, and no payment of theirs is on record. They
    /// wait for the payment to be written from what is stored (<see cref="DepositNeed.Payment"/>).
    /// </summary>
    public const string Unwritten = "unwritten";
    /// <summary>
    /// Among the ones with an invoice: what the invoice gets for them can still change, because the
    /// exchange has not finished them or the payment on record is not the one their state calls for. They
    /// wait for a read of their account that returns them (<see cref="DepositNeed.Read"/>).
    /// </summary>
    public const string Unfinished = "unfinished";

    public static string Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Aside => Aside,
        Credited => Credited,
        Unwritten => Unwritten,
        Unfinished => Unfinished,
        _ => Open
    };

    /// <summary>True for the lists of deposits that still wait for something the server does by itself for a while.</summary>
    public static bool Waiting(string list) => list is Unwritten or Unfinished;
}

/// <summary>A deposit as the pages show it.</summary>
public sealed class DepositRowViewModel
{
    public required string Id { get; init; }
    /// <summary>The exchange's own id of the deposit.</summary>
    public required string ExchangeDepositId { get; init; }
    public required string ExchangeName { get; init; }
    /// <summary>The label of the store's account the deposit is on. Null when the store no longer has that account.</summary>
    public string? AccountLabel { get; init; }
    public string? AccountId { get; init; }
    public required string Asset { get; init; }
    public required decimal Amount { get; init; }
    public string? NetworkName { get; init; }
    public DepositState State { get; init; }
    public string? RawStatus { get; init; }
    public bool IsInternal { get; init; }
    public string? TxId { get; init; }
    public string? Address { get; init; }
    public string? Memo { get; init; }
    public string? Sender { get; init; }
    /// <summary>The exchange's time of the deposit.</summary>
    public DateTimeOffset Timestamp { get; init; }
    public DateTimeOffset FirstSeen { get; init; }
    public DateTimeOffset LastSeen { get; init; }
    public AttributionKind? Attribution { get; init; }
    public string? Reason { get; init; }
    public string? InvoiceId { get; init; }
    /// <summary>True when the payment of the deposit is on record. Only a deposit with an owner has one.</summary>
    public bool HasPayment { get; init; }
    /// <summary>What the payment on record is for its invoice. Null when none is on record.</summary>
    public RecordedPaymentStatus? PaymentStatus { get; init; }
    public bool AssignedManually { get; init; }
    public DateTimeOffset? SetAsideAt { get; init; }
    /// <summary>What the settlement ledger counted of the deposit; null when it counts nothing of it.</summary>
    public decimal? SettlementCounted { get; init; }
    /// <summary>What the deposit still waits for, and what the server does about it by itself.</summary>
    public DepositOutlook Outlook { get; init; } = DepositOutlook.Nothing;

    public bool HasOwner => InvoiceId is not null;
    /// <summary>
    /// True when the deposit belongs to an invoice and has no payment on record: the payment was not
    /// written, or it was written and could not be noted on the deposit.
    /// </summary>
    public bool PaymentMissing => HasOwner && !HasPayment;
    /// <summary>
    /// True when the payment on record counts for its invoice and is the one the exchange's last word
    /// calls for: only then do the pages call the deposit credited.
    /// </summary>
    public bool Credited => PaymentStatus == RecordedPaymentStatus.Settled && !PaymentOutOfLine;
    /// <summary>
    /// True when the payment on record is not the one the exchange's last word on the deposit calls for:
    /// the payment could not be brought up to date when the exchange changed what it says, or that could
    /// not be noted on the deposit.
    /// </summary>
    public bool PaymentOutOfLine { get; init; }

    /// <param name="outlook">Null for a page that says nothing about what the deposit waits for.</param>
    public static DepositRowViewModel From(DepositData deposit, IReadOnlyDictionary<string, AccountView> accountsByKey,
        DepositOutlook? outlook = null)
    {
        accountsByKey.TryGetValue(deposit.AccountKey, out var account);
        var exchangeId = deposit.AccountKey.Split(':')[0];
        return new DepositRowViewModel
        {
            Id = deposit.Id,
            ExchangeDepositId = deposit.DepositId,
            ExchangeName = account?.ExchangeName ?? ExchangeRegistry.Find(exchangeId)?.DisplayName ?? exchangeId,
            AccountLabel = account?.Label,
            AccountId = account?.Id,
            Asset = deposit.Asset,
            Amount = deposit.Amount,
            NetworkName = deposit.NetworkId is { } networkId ? NetworkCatalog.DisplayName(networkId, deposit.Chain) : deposit.Chain,
            State = deposit.State,
            RawStatus = string.IsNullOrWhiteSpace(deposit.RawStatus) ? null : deposit.RawStatus,
            IsInternal = deposit.IsInternal,
            TxId = deposit.TxId,
            Address = deposit.Address,
            Memo = deposit.Memo,
            Sender = deposit.Sender,
            Timestamp = deposit.Timestamp,
            FirstSeen = deposit.FirstSeen,
            LastSeen = deposit.LastSeen,
            Attribution = deposit.Attribution,
            Reason = deposit.Reason,
            InvoiceId = deposit.InvoiceId,
            HasPayment = deposit.PaymentId is not null,
            PaymentStatus = deposit.PaymentId is not null && Enum.TryParse<RecordedPaymentStatus>(deposit.PaymentStatus, out var status) ? status : null,
            PaymentOutOfLine = deposit.PaymentId is not null && !DepositService.PaymentInLine(deposit.State, deposit.PaymentStatus),
            AssignedManually = deposit.AssignedManually,
            SetAsideAt = deposit.SetAsideAt,
            SettlementCounted = deposit.SettlementCounted,
            Outlook = outlook ?? DepositOutlook.Nothing
        };
    }
}

/// <summary>An account whose history a person can have read.</summary>
public sealed record LookAccountViewModel(string Id, string Label, string ExchangeName);

public sealed class DepositsViewModel
{
    public const int PageSize = 50;
    /// <summary>The periods a person can have read, in days.</summary>
    public static readonly IReadOnlyList<int> Periods = [1, 3, 7, 30];

    public required string StoreId { get; init; }
    /// <summary>One of <see cref="DepositLists"/>.</summary>
    public required string Show { get; init; }
    public List<DepositRowViewModel> Deposits { get; init; } = [];
    public int OpenCount { get; init; }
    public int AsideCount { get; init; }
    public int CreditedCount { get; init; }
    /// <summary>How many of the deposits with an invoice wait for their payment to be written.</summary>
    public int UnwrittenCount { get; init; }
    /// <summary>How many of the deposits with an invoice wait for a read of their account.</summary>
    public int UnfinishedCount { get; init; }
    public int Skip { get; init; }

    /// <summary>The number of deposits in the list that is shown, over all its pages.</summary>
    public int Total => Show switch
    {
        DepositLists.Aside => AsideCount,
        DepositLists.Credited => CreditedCount,
        DepositLists.Unwritten => UnwrittenCount,
        DepositLists.Unfinished => UnfinishedCount,
        _ => OpenCount
    };

    /// <summary>
    /// True for the two lists whose rows say what the server still does by itself about the deposit
    /// (<see cref="DepositRowViewModel.Outlook"/>).
    /// </summary>
    public bool SaysWhatTheServerDoes => DepositLists.Waiting(Show);

    public bool HasNewer => Skip > 0;
    public bool HasOlder => Skip + Deposits.Count < Total;
    public int NewerSkip => Math.Max(0, Skip - PageSize);
    public int OlderSkip => Skip + PageSize;

    /// <summary>The store's accounts whose key works. Empty: nothing can be read.</summary>
    public List<LookAccountViewModel> LookAccounts { get; init; } = [];
    /// <summary>The assets invoices of the store can be paid with through this plugin.</summary>
    public List<string> LookAssets { get; init; } = [];
    public bool CanLook => LookAccounts.Count > 0 && LookAssets.Count > 0;
}

/// <summary>An invoice a deposit may be meant for.</summary>
public sealed class DepositCandidateViewModel
{
    public required string InvoiceId { get; init; }
    public InvoiceStage Stage { get; init; }
    public decimal? Price { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    /// <summary>When the invoice asked for the asset.</summary>
    public DateTimeOffset AskedAt { get; init; }
    /// <summary>The amount the payer was asked to send, when the store's mode fixes one.</summary>
    public decimal? ExpectedAmount { get; init; }
    public string? NetworkName { get; init; }
    /// <summary>True when the invoice waited on the account the deposit arrived in.</summary>
    public bool SameAccount { get; init; }
}

/// <summary>One deposit, with what a person can do about it.</summary>
public sealed class DepositViewModel
{
    public required string StoreId { get; init; }
    public required DepositRowViewModel Deposit { get; init; }
    /// <summary>Why the deposit can't be credited by hand right now. Null when it can, or when an invoice owns it.</summary>
    public string? Obstacle { get; init; }
    public bool CanAssign => !Deposit.HasOwner && Obstacle is null;
    /// <summary>True when the exchange can be asked for the deposit again: the store has the account, and its key works.</summary>
    public bool CanRead { get; init; }
    /// <summary>
    /// True when the page offers to ask the exchange again: for a deposit no invoice owns, and for one
    /// that waits for a read (<see cref="DepositNeed.Read"/>), where only a read that returns the deposit
    /// writes its payment or brings it in line.
    /// </summary>
    public bool OffersRead => CanRead && (!Deposit.HasOwner || Deposit.Outlook.Need == DepositNeed.Read);
    /// <summary>
    /// True when the deposit belongs to an invoice, has no payment on record and is final at the exchange:
    /// the payment can be written from what is stored. While the exchange has not finished the deposit,
    /// only a read that returns it writes the payment.
    /// </summary>
    public bool CanWritePayment => Deposit.PaymentMissing && DepositService.IsFinal(Deposit.State);
    public List<DepositCandidateViewModel> Candidates { get; init; } = [];
    /// <summary>The invoice id the person typed or chose, to show it again after an error.</summary>
    public string? InvoiceId { get; set; }
}

/// <summary>The last look before a deposit is credited to an invoice by hand.</summary>
public sealed class AssignDepositViewModel
{
    public required string StoreId { get; init; }
    public required DepositRowViewModel Deposit { get; init; }
    public required string InvoiceId { get; init; }
    public InvoiceStage Stage { get; init; }
    public decimal? Price { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}
