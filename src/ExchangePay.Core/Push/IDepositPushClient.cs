namespace ExchangePay.Core.Push;

/// <summary>
/// Something an exchange pushed about an account. A hint never credits anything by itself: it only tells
/// the caller to read the deposit history now instead of waiting for the next timer tick.
/// </summary>
/// <param name="Asset">Canonical code of the asset that changed, when the message says it.</param>
/// <param name="Record">The deposit itself, when the exchange pushes whole records.</param>
/// <param name="Resync">True when the connection was (re)opened and messages may have been missed.</param>
public sealed record DepositHint(string? Asset = null, DepositRecord? Record = null, bool Resync = false)
{
    public static DepositHint Reconnected { get; } = new(Resync: true);
}

/// <summary>Listens to an exchange's private stream for one account.</summary>
public interface IDepositPushClient
{
    /// <summary>
    /// Connects and stays connected until cancelled, reconnecting on its own. <paramref name="onHint"/> is
    /// called for every message that may mean a new or changed deposit, and once after every (re)connect.
    /// </summary>
    Task RunAsync(Func<DepositHint, ValueTask> onHint, CancellationToken cancellationToken);

    /// <summary>True while the stream is open and subscribed.</summary>
    bool IsConnected { get; }

    /// <summary>
    /// The last connection problem, for the account's status page and for a log. Null when all is well.
    /// A client hands it out ready to be shown: nothing of a key, a secret, a passphrase, a signature or a
    /// token may be in it, whatever went wrong.
    /// </summary>
    string? LastError { get; }
}
