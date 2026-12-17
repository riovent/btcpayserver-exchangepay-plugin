namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>
/// What the plugin shows of a store on BTCPay Server's dashboard: how many exchange accounts the store
/// has, and how much waits for a person. Each number is counted the way the page it leads to counts it,
/// so the number here is the number there.
/// </summary>
public sealed class DashboardBoxViewModel
{
    public required string StoreId { get; init; }

    /// <summary>The store's exchange accounts, switched on or not.</summary>
    public int Accounts { get; init; }

    /// <summary>Accounts that are switched on and whose key the exchange refused: nothing is read from them until the key is replaced.</summary>
    public int KeysRefused { get; init; }

    /// <summary>Deposits no invoice owns and nobody set aside.</summary>
    public int DepositsWaiting { get; init; }

    /// <summary>Settlement runs that stopped for a person, and transfers that wait for an approval.</summary>
    public int RunsWaiting { get; init; }

    /// <summary>Payout withdrawals that wait for a decision or show a difference nobody noted.</summary>
    public int PayoutsWaiting { get; init; }

    /// <summary>Gift cards payers entered whose outcome only a person can say.</summary>
    public int GiftCardsWaiting { get; init; }

    /// <summary>Everything that waits for a person, as one number.</summary>
    public int Waiting => KeysRefused + DepositsWaiting + RunsWaiting + PayoutsWaiting + GiftCardsWaiting;

    /// <summary>A store that never connected an exchange account and has nothing waiting is shown no box.</summary>
    public bool Shown => Accounts > 0 || Waiting > 0;
}
