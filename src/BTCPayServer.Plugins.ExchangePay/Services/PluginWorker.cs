namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// One background worker of the plugin, as much of it as the removal needs: its name and how it is stopped.
/// The workers themselves stand above the services, so the removal is handed these instead.
/// </summary>
public sealed record PluginWorker(string Name, Func<CancellationToken, Task> StopAsync);
