namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// What the worker that reads the accounts' assets and networks again by itself knows about its last
/// reads. A page asks it here and knows nothing else of the worker.
/// </summary>
public interface IBackgroundCatalogueReads
{
    /// <summary>
    /// The worker's reads of an account's assets and networks that failed in a row, counted in this server
    /// process. Null when its last read worked, when it tried none yet, and for an account it leaves alone.
    /// A read somebody asked for on a page is not the worker's and does not end the row: one that worked
    /// after <see cref="BackgroundFailures.LastAt"/> makes these failures old news all the same.
    /// </summary>
    BackgroundFailures? FailuresOf(string accountId);
}

/// <summary>Reads of the worker that failed one after the other.</summary>
/// <param name="Count">How many.</param>
/// <param name="LastAt">When the last of them failed.</param>
public sealed record BackgroundFailures(int Count, DateTimeOffset LastAt);
