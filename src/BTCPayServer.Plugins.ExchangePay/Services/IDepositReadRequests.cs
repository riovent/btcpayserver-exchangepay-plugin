namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// Where a hint is handed in that something arrived at an exchange account: a webhook call or a push
/// message. Whoever reads the accounts takes it. The one who hands it in knows nothing else of the reader.
/// </summary>
public interface IDepositReadRequests
{
    /// <summary>
    /// Asks for a read of the account after <paramref name="delay"/>, outside the reader's own timing. A
    /// hint never credits anything by itself, and an account that is not being read anyway is not read
    /// for it.
    /// </summary>
    void RequestRead(string accountKey, TimeSpan delay);
}
