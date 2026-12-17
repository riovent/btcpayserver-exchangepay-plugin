using BTCPayServer.Data;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Payouts;

/// <summary>
/// What a BTCPay payout carries while the plugin pays it:
/// <c>{ "proofType": "ExchangePayWithdrawal", "id": "{row id}", "txId": "{tx id}" }</c>. To BTCPay, the
/// proof's id is the transaction once the exchange names it. Its link depends on who looks; the payout
/// method's handler says where it leads.
/// </summary>
public sealed class PayoutProof : IPayoutProof
{
    public const string Type = "ExchangePayWithdrawal";

    public PayoutProof(string rowId, string? txId, string? link)
    {
        RowId = rowId;
        TxId = string.IsNullOrWhiteSpace(txId) ? null : txId;
        Link = link;
    }

    public string ProofType => Type;

    /// <summary>The id of the plugin's withdrawal row.</summary>
    public string RowId { get; }

    public string? TxId { get; }

    /// <summary>Null when there is no page this visitor could open.</summary>
    public string? Link { get; }

    string IPayoutProof.Link => Link!;

    /// <summary>The transaction once it is known; until then the row's id, so BTCPay always has one to show.</summary>
    string IPayoutProof.Id => TxId ?? RowId;

    /// <summary>The JSON written to BTCPay's payout.</summary>
    public static JObject ToJson(string rowId, string? txId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rowId);
        var json = new JObject { ["proofType"] = Type, ["id"] = rowId };
        if (!string.IsNullOrWhiteSpace(txId))
            json["txId"] = txId;
        return json;
    }

    /// <summary>The row a payout's proof names, or null when the proof is not one of the plugin's.</summary>
    public static string? RowIdOf(JObject? proof) =>
        proof is not null && proof.Value<string>("proofType") == Type && proof.Value<string>("id") is { Length: > 0 } id ? id : null;

    /// <summary>Reads a proof, or null when the payout carries none of the plugin's.</summary>
    /// <param name="linkOf">The link for a row and its transaction, which is null until the exchange names one.</param>
    public static PayoutProof? Read(JObject? proof, Func<string, string?, string?> linkOf)
    {
        ArgumentNullException.ThrowIfNull(linkOf);
        if (RowIdOf(proof) is not { } rowId)
            return null;
        var txId = proof!.Value<string>("txId") is { } named && !string.IsNullOrWhiteSpace(named) ? named : null;
        return new PayoutProof(rowId, txId, linkOf(rowId, txId));
    }

    public override string ToString() => JsonConvert.SerializeObject(ToJson(RowId, TxId));
}
