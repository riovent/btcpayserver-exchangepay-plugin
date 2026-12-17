namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// For how long a deposit is followed after it was first read, how far back a read for it reaches and how
/// soon a second read follows a hint. These are rules of the plugin and not of the worker that keeps
/// them: the watcher reads by them, the deposits' lists and settlement count by them, and the pages say
/// them in days.
/// </summary>
public static class DepositFollowPolicy
{
    /// <summary>
    /// How often an account is read for deposits that were credited to an invoice before the exchange had
    /// finished them. While the invoice can still be paid the reads for it return such a deposit anyway; this
    /// pace is for the time after that. A deposit that is still open then waits for confirmations to unlock,
    /// for a form its owner has to fill in or for a review at the exchange, so minutes do not matter, and
    /// every read of a wide window costs calls the exchange counts against the key. A missing payment is
    /// tried again at the same pace at first.
    /// </summary>
    public static readonly TimeSpan FollowInterval = TimeSpan.FromMinutes(10);
    /// <summary>
    /// For how long after it was first seen a credited deposit is followed. An exchange finishes an ordinary
    /// deposit within hours; the slow cases are deposits it holds until the account's owner acts or until a
    /// review ends, and those take days. Two weeks cover them. A deposit that is still open after that needs
    /// a person at the exchange anyway, and the deposit's page can still ask about it on request. Without an
    /// end a deposit the exchange never finishes would have its account read for ever.
    /// </summary>
    public static readonly TimeSpan FollowLimit = TimeSpan.FromDays(14);
    /// <summary>
    /// A read for unfinished deposits never reaches further back than this: the longest stretch the deposits
    /// page reads on request, which every exchange answers in a few calls. The exchange's own time of a
    /// deposit decides where the read begins, and one odd time must not make every read ask for years.
    /// </summary>
    public static readonly TimeSpan FollowReach = TimeSpan.FromDays(30);
    /// <summary>
    /// The history of an exchange can lag its push message or its webhook call, so a second read follows
    /// the first after this long.
    /// </summary>
    public static readonly TimeSpan FollowUpDelay = TimeSpan.FromSeconds(5);
}
