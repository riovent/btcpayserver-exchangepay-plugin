namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>Where the push connection of an exchange account stands.</summary>
public enum PushPhase
{
    /// <summary>No invoice waits on the account, so no connection is kept.</summary>
    NotNeeded,
    /// <summary>A client runs. Whether it is connected right now is <see cref="IPushConnections.IsConnected"/>.</summary>
    Running,
    /// <summary>The last client gave up; the next one is started at <see cref="PushSnapshot.NextStart"/> at the earliest.</summary>
    Paused,
    /// <summary>An invoice waits on the account, but no client could be built for it.</summary>
    Unavailable
}

/// <summary>What a page may know about an account's push connection: no text, no address, no key.</summary>
/// <param name="EndedInARow">How many clients in a row gave up without a working connection in between.</param>
/// <param name="NextStart">With <see cref="PushPhase.Paused"/>: when a new client is started at the earliest. Null until that is decided.</param>
public sealed record PushSnapshot(PushPhase Phase, int EndedInARow, DateTimeOffset? NextStart);

/// <summary>
/// What a page may ask about the push connections of the exchange accounts. Asking changes nothing, and
/// no answer holds any part of an account's key.
/// </summary>
public interface IPushConnections
{
    /// <summary>Where the push connection of an account stands right now.</summary>
    PushSnapshot Snapshot(string accountKey);

    /// <summary>Whether the account's client is connected at this moment.</summary>
    bool IsConnected(string accountKey);

    /// <summary>
    /// The last problem of the account's push connection, ready to be shown: on one line, without any part
    /// of the key. Null when all is well or the account has no push connection.
    /// </summary>
    string? LastError(string accountKey);
}
