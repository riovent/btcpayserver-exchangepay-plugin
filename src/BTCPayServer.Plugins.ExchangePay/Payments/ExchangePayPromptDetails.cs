using ExchangePay.Core.Reservations;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace BTCPayServer.Plugins.ExchangePay.Payments;

/// <summary>A network the payer can choose for an asset.</summary>
public sealed class PromptNetwork
{
    /// <summary>Canonical network id.</summary>
    public string Id { get; set; } = "";
    /// <summary>The name shown to the payer, for example "Tron (TRC20)".</summary>
    public string Name { get; set; } = "";
    /// <summary>The exchange does not credit smaller deposits.</summary>
    public decimal? MinDeposit { get; set; }
    /// <summary>True when a deposit on this network needs a memo or tag besides the address.</summary>
    public bool MemoRequired { get; set; }
}

/// <summary>
/// What an active ExchangePay prompt knows. Before the payer picked a network only <see cref="Networks"/>
/// is filled; after it the reservation's address and amount are.
/// </summary>
public sealed class ExchangePayPromptDetails
{
    public string? Asset { get; set; }
    /// <summary>
    /// The name of the asset as the store showed it when the prompt was made. Null on a prompt made before
    /// names were kept; the name that comes with the plugin is shown then.
    /// </summary>
    public string? AssetName { get; set; }
    public List<PromptNetwork> Networks { get; set; } = [];

    /// <summary>The reservation behind the address shown. Null until a network was picked.</summary>
    public string? ReservationId { get; set; }
    public string? NetworkId { get; set; }
    public string? NetworkName { get; set; }
    public string? Address { get; set; }
    public string? Memo { get; set; }
    [JsonConverter(typeof(StringEnumConverter))]
    public MatchMode? Mode { get; set; }
    public int AmountSlot { get; set; }
    /// <summary>Exact-amount mode: the amount the payer has to send, to the last digit.</summary>
    public decimal? ExpectedAmount { get; set; }
    /// <summary>The exchange does not credit smaller deposits on the picked network.</summary>
    public decimal? MinDeposit { get; set; }

    // Account data: only for the store owner, see ExchangePayPaymentMethodHandler.StripDetailsForNonOwner.
    public string? Exchange { get; set; }
    public string? AccountId { get; set; }
    public string? AccountLabel { get; set; }

    /// <summary>
    /// The exchanges whose gift cards the store took when the prompt was made, by their ids: what the
    /// checkout offers beside a deposit. Left out where there is none, so a prompt of a store that takes no
    /// gift card is stored as it always was.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? GiftCards { get; set; }

    [JsonIgnore]
    public bool HasSelection => !string.IsNullOrEmpty(Address) && !string.IsNullOrEmpty(NetworkId);

    /// <summary>Forgets the picked network, so the payer sees the picker again.</summary>
    public void ClearSelection()
    {
        ReservationId = null;
        NetworkId = null;
        NetworkName = null;
        Address = null;
        Memo = null;
        Mode = null;
        AmountSlot = 0;
        ExpectedAmount = null;
        MinDeposit = null;
        Exchange = null;
        AccountId = null;
        AccountLabel = null;
    }
}
