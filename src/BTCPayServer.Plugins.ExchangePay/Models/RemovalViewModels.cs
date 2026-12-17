using BTCPayServer.Plugins.ExchangePay.Services;

namespace BTCPayServer.Plugins.ExchangePay.Models;

/// <summary>The page that asks before the plugin's data is removed from the server.</summary>
public sealed class RemovalPageViewModel
{
    public required RemovalPreview Preview { get; init; }

    /// <summary>What the form refused the last time it was sent.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>True when the form was sent with "remove anyway" ticked.</summary>
    public bool Anyway { get; init; }

    public string Phrase => PluginRemoval.ConfirmationPhrase;
}

/// <summary>What the removal page's form posts.</summary>
public sealed class RemovalInput
{
    public string? Phrase { get; set; }
    public bool Anyway { get; set; }
}
