using ExchangePay.Core;
using ExchangePay.Core.Matching;
using ExchangePay.Core.Reservations;

namespace BTCPayServer.Plugins.ExchangePay.Data;

/// <summary>What an exchange account is used for.</summary>
public enum AccountRole
{
    /// <summary>Payers are shown its deposit addresses.</summary>
    Receive = 0,
    /// <summary>A destination for sweeps. Never offered to payers.</summary>
    Main = 1
}

/// <summary>An exchange account a store connected with an API key.</summary>
public class AccountData
{
    public string Id { get; set; } = null!;
    public string StoreId { get; set; } = null!;
    /// <summary>Descriptor id of the exchange (binance, okx...).</summary>
    public string Exchange { get; set; } = null!;
    public string? Region { get; set; }
    /// <summary>Country of the account holder, ISO 3166-1 alpha-2 in upper case. Only some exchanges ask for it.</summary>
    public string? Country { get; set; }
    public string Label { get; set; } = null!;
    public AccountRole Role { get; set; }
    public bool Enabled { get; set; }
    /// <summary>Lower comes first when an invoice needs an account.</summary>
    public int Priority { get; set; }
    /// <summary>API key, secret and passphrase, protected with data protection. Never leaves the services.</summary>
    public string Credentials { get; set; } = null!;
    /// <summary>The exchange's own id of the account, when it reports one.</summary>
    public string? AccountUid { get; set; }
    /// <summary>Exchange id and account id: the same for every store that connects the same exchange account.</summary>
    public string AccountKey { get; set; } = null!;
    /// <summary>Random token of the webhook address, protected.</summary>
    public string? WebhookToken { get; set; }
    /// <summary>The secret the merchant set for webhooks at the exchange, protected.</summary>
    public string? WebhookSecret { get; set; }
    /// <summary>
    /// When the account's assets and networks were last read whole from the exchange. The list itself is a
    /// row of its own (<see cref="AccountCatalogueData"/>), so that reading an account does not read it.
    /// </summary>
    public DateTimeOffset? CatalogueAt { get; set; }
    /// <summary>When the deposit history was last read successfully.</summary>
    public DateTimeOffset? LastReadAt { get; set; }
    /// <summary>When the account last took a reservation.</summary>
    public DateTimeOffset? LastUsedAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? LastErrorAt { get; set; }
    /// <summary>Set when the exchange rejected the key. The account is not polled until it is saved again.</summary>
    public DateTimeOffset? AuthFailedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>The merchant allowed this account to sell. Off for every account that existed before settlement.</summary>
    public bool MayTrade { get; set; }
    /// <summary>The merchant allowed this account to withdraw.</summary>
    public bool MayWithdraw { get; set; }
    /// <summary>The merchant allowed this account to pay BTCPay payouts.</summary>
    public bool PayPayouts { get; set; }
    /// <summary>The merchant lets payers pay with the exchange's gift cards, redeemed into this account. Off unless switched on.</summary>
    public bool TakeGiftCards { get; set; }
    /// <summary>The asset this account sells for, when it differs from the store's. Null means the store's.</summary>
    public string? SettlementTarget { get; set; }
    /// <summary>
    /// JSON list of canonical network ids, in the order of preference, that transfers from this account may
    /// use. Null or an empty list means any network both sides have.
    /// </summary>
    public string? ForwardNetworks { get; set; }
    /// <summary>
    /// JSON of what the exchange lets this account and key do, as last read. BTCPay asks whether a payout
    /// method is supported in places where no network call is allowed, so the answer has to be stored.
    /// </summary>
    public string? Capabilities { get; set; }
    /// <summary>When <see cref="Capabilities"/> was last read.</summary>
    public DateTimeOffset? CapabilitiesAt { get; set; }
    /// <summary>
    /// Set when the credentials or the region were saved and nothing showed that the new key belongs to
    /// the same exchange account. A request sent before that time cannot be looked up with the new key.
    /// </summary>
    public DateTimeOffset? KeyChangedAt { get; set; }
    /// <summary>
    /// Set when the exchange refused the key for a request that moves money. Unlike
    /// <see cref="AuthFailedAt"/> it never stops the account from receiving payments.
    /// </summary>
    public DateTimeOffset? MoneyKeyRefusedAt { get; set; }
}

/// <summary>
/// What an exchange account can be paid on and can send on, as last read from the exchange: one row per
/// account, in a table of its own. The list is long and is needed by few of those who read an account, so
/// it is not a column of the account. The row goes with its account.
/// </summary>
public class AccountCatalogueData
{
    public string AccountId { get; set; } = null!;
    /// <summary>JSON list of <see cref="AssetNetwork"/>.</summary>
    public string Networks { get; set; } = null!;
    /// <summary>
    /// One higher with every write. Who keeps the read list in memory asks for this number only, and reads
    /// the list again when it is no longer the one the kept list was read with.
    /// </summary>
    public long Stamp { get; set; }
}

/// <summary>A claim an invoice holds on an exchange account.</summary>
public class ReservationData
{
    public string Id { get; set; } = null!;
    public string StoreId { get; set; } = null!;
    public string InvoiceId { get; set; } = null!;
    public string PaymentMethodId { get; set; } = null!;
    public string AccountId { get; set; } = null!;
    public string AccountKey { get; set; } = null!;
    public string Asset { get; set; } = null!;
    /// <summary>The network the payer was shown.</summary>
    public string NetworkId { get; set; } = null!;
    /// <summary>The exchange's own code of that network.</summary>
    public string Chain { get; set; } = null!;
    /// <summary>Null until the address is known. A reservation without an address is not attributed to.</summary>
    public string? Address { get; set; }
    public string? Memo { get; set; }
    public MatchMode Mode { get; set; }
    public LockScope Scope { get; set; }
    /// <summary>Network of the claim, null when the claim covers every network.</summary>
    public string? ClaimNetworkId { get; set; }
    /// <summary>Amount of the claim, null when the claim covers every amount.</summary>
    public decimal? ClaimAmount { get; set; }
    public string BucketKey { get; set; } = null!;
    public string LockKey { get; set; } = null!;
    /// <summary>True while the claim is held. At most one active row per lock key.</summary>
    public bool Active { get; set; }
    public int AmountSlot { get; set; }
    /// <summary>The amount the payer was asked to send, when the mode fixes one.</summary>
    public decimal? ExpectedAmount { get; set; }
    public decimal TolerancePercent { get; set; }
    /// <summary>Only deposits first seen at or after this time can belong to the reservation.</summary>
    public DateTimeOffset From { get; set; }
    /// <summary>When the claim is planned to be given back.</summary>
    public DateTimeOffset ReleaseAt { get; set; }
    /// <summary>When the claim was given back.</summary>
    public DateTimeOffset? ReleasedAt { get; set; }
    /// <summary>End of BTCPay's monitoring time for the invoice: late payments count until then.</summary>
    public DateTimeOffset LateUntil { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public Claim ToClaim() => new()
    {
        AccountKey = AccountKey,
        Asset = Asset,
        NetworkId = ClaimNetworkId,
        Amount = ClaimAmount
    };

    public ReservationFacts ToFacts() => new()
    {
        Id = Id,
        Claim = ToClaim(),
        Mode = Mode,
        From = From,
        ReleasedAt = ReleasedAt,
        LateUntil = LateUntil,
        TolerancePercent = TolerancePercent
    };
}

/// <summary>A deposit read from an exchange account, with the invoice it was credited to, if any.</summary>
public class DepositData
{
    public string Id { get; set; } = null!;
    /// <summary>The account row the deposit was first read through.</summary>
    public string AccountId { get; set; } = null!;
    public string AccountKey { get; set; } = null!;
    /// <summary>The exchange's id of the deposit, unique within the account.</summary>
    public string DepositId { get; set; } = null!;
    public string Asset { get; set; } = null!;
    public string? NetworkId { get; set; }
    public string? Chain { get; set; }
    public decimal Amount { get; set; }
    public decimal? Fee { get; set; }
    public DepositState State { get; set; }
    public string RawStatus { get; set; } = null!;
    public bool IsInternal { get; set; }
    public string? TxId { get; set; }
    public string? Address { get; set; }
    public string? Memo { get; set; }
    public string? Sender { get; set; }
    /// <summary>The exchange's time of the deposit.</summary>
    public DateTimeOffset Timestamp { get; set; }
    /// <summary>When this server first read the deposit. Set once.</summary>
    public DateTimeOffset FirstSeen { get; set; }
    /// <summary>
    /// When the exchange last returned the deposit. Exact while the deposit is new, changes or is not
    /// finished; for a finished deposit nothing changes about, written once in a while only.
    /// </summary>
    public DateTimeOffset LastSeen { get; set; }
    /// <summary>
    /// Since when this server knows the deposit in the credited state it has now (credited, or final) with
    /// the amount it has now: the database's time, taken after the exchange's answer that first showed it
    /// so. A balance the exchange was asked for after that time held whatever the deposit puts into it; of
    /// a balance asked for before, nobody can say. Null while the exchange has not credited the deposit,
    /// and for a deposit that was stored as it is before this time was kept.
    /// </summary>
    public DateTimeOffset? CreditedSeenAt { get; set; }
    /// <summary>Null until the attributor has looked at the deposit.</summary>
    public AttributionKind? Attribution { get; set; }
    public string? Reason { get; set; }
    public string? ReservationId { get; set; }
    /// <summary>The store of the invoice the deposit belongs to. Null while nobody owns the deposit.</summary>
    public string? StoreId { get; set; }
    public string? InvoiceId { get; set; }
    public string? PaymentMethodId { get; set; }
    /// <summary>Id of the BTCPay payment, once one was recorded.</summary>
    public string? PaymentId { get; set; }
    /// <summary>The BTCPay payment status last written for <see cref="PaymentId"/>.</summary>
    public string? PaymentStatus { get; set; }
    public bool AssignedManually { get; set; }
    /// <summary>
    /// Set when a person said that this deposit is not a payment for an invoice. It stays stored and is
    /// left out of the list of deposits that wait for a decision. Null otherwise.
    /// </summary>
    public DateTimeOffset? SetAsideAt { get; set; }
    /// <summary>
    /// The amount of this deposit that the settlement ledger has in a pool right now, null while it is not
    /// counted. It is set only where it is null and cleared only where it is set, in the transaction of
    /// the ledger entry, so a deposit is never in a pool twice.
    /// </summary>
    public decimal? SettlementCounted { get; set; }
    /// <summary>
    /// True for money that is not known to be in the wallet deposits are credited to: a redeemed gift
    /// card at an exchange that does not document that wallet. The settlement ledger never counts it,
    /// because the ledger is held against the balance of that wallet; the merchant moves it on by hand.
    /// </summary>
    public bool OutsideLedger { get; set; }

    public bool HasOwner => InvoiceId is not null;

    /// <summary>What the rules that decide whose a deposit is go by.</summary>
    public DepositFacts ToFacts() => new()
    {
        AccountKey = AccountKey,
        Asset = Asset,
        NetworkId = NetworkId,
        Amount = Amount,
        Timestamp = Timestamp,
        FirstSeen = FirstSeen
    };
}

/// <summary>A deposit address read from an exchange, kept for a while to save API calls.</summary>
public class AddressCacheData
{
    public string AccountId { get; set; } = null!;
    public string Asset { get; set; } = null!;
    public string Chain { get; set; } = null!;
    public string NetworkId { get; set; } = null!;
    public string Address { get; set; } = null!;
    public string? Memo { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
}

/// <summary>The store-wide plugin settings as JSON.</summary>
public class StoreSettingsData
{
    public string StoreId { get; set; } = null!;
    public string Settings { get; set; } = null!;
}
