using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.HostedServices;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Services.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PaymentStatus = BTCPayServer.Data.PaymentStatus;
using PayoutPaidResult = BTCPayServer.HostedServices.MarkPayoutRequest.PayoutPaidResult;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// The removal's side in BTCPay Server's own tables, through BTCPay Server's own services wherever one
/// does the work: a store is saved the way its settings page saves it, a payout is cancelled the way its
/// page cancels it, so that what BTCPay Server keeps in memory hears of the change.
/// </summary>
public sealed class BTCPayRemoval(
    ApplicationDbContextFactory btcpay,
    StoreRepository stores,
    IServiceProvider services,
    ILogger<BTCPayRemoval> logger) : IBTCPayRemoval
{
    private const int BatchSize = 200;

    /// <summary>How often the invoices are gone through again for the ones that were being saved meanwhile.</summary>
    private const int MaxPasses = 5;

    /// <summary>How often one batch of invoices is taken again when somebody else saved one of them first.</summary>
    private const int MaxTries = 5;

    /// <summary>Every payment and payout method of the plugin ends like this.</summary>
    private const string OurMethods = "%-" + ExchangePayConstants.PaymentMethodSuffix;

    private const string OurPrompt = "@.key like_regex \"-" + ExchangePayConstants.PaymentMethodSuffix + "$\" flag \"i\"";

    /// <summary>True for an invoice that carries a prompt of the plugin.</summary>
    private const string HasOurPrompt = "jsonb_path_exists(\"Blob2\", '$.prompts.keyvalue() ? (" + OurPrompt + ")')";

    /// <summary>True for an invoice on which a prompt of the plugin shows an address to pay to.</summary>
    private const string ShowsOurAddress =
        "jsonb_path_exists(\"Blob2\", '$.prompts.keyvalue() ? (" + OurPrompt + " && @.value.destination.type() == \"string\")')";

    // Resolved when first needed: it starts with the server and depends on every payout method handler.
    private PullPaymentHostedService PullPayments => services.GetRequiredService<PullPaymentHostedService>();

    public async Task<BTCPayTraces> CountAsync(CancellationToken cancellationToken = default)
    {
        await using var ctx = btcpay.CreateContext();
        var all = await ctx.Stores.AsNoTracking().ToListAsync(cancellationToken);
        var withOwnScript = all.Count(RemovalEdits.OwnScriptNamesPlugin);
        // The edit itself says whether a store names the plugin; these copies are never saved.
        var named = all.Count(RemovalEdits.CleanStore);
        var template = RemovalEdits.CleanStore(await stores.GetDefaultStoreTemplate());

        var invoices = await CountInvoicesAsync(ctx, HasOurPrompt, cancellationToken);
        var open = await CountInvoicesAsync(ctx, "\"Status\" = 'New' AND " + ShowsOurAddress, cancellationToken);
        var payments = await ctx.Payments.CountAsync(payment => EF.Functions.ILike(payment.PaymentMethodId, OurMethods), cancellationToken);
        var unsettled = await ctx.Payments.CountAsync(payment =>
            EF.Functions.ILike(payment.PaymentMethodId, OurMethods) && payment.Status == PaymentStatus.Processing, cancellationToken);
        var payouts = await ctx.Payouts
            .Where(payout => EF.Functions.ILike(payout.PayoutMethodId, OurMethods))
            .GroupBy(payout => payout.State)
            .Select(group => new { State = group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.State, group => group.Count, cancellationToken);
        return new BTCPayTraces(
            named, withOwnScript, template, invoices, open, payments, unsettled,
            payouts.GetValueOrDefault(PayoutState.AwaitingApproval) + payouts.GetValueOrDefault(PayoutState.AwaitingPayment),
            payouts.GetValueOrDefault(PayoutState.InProgress),
            payouts.GetValueOrDefault(PayoutState.Completed));
    }

    public async Task<StoresCleaned> CleanStoresAsync(CancellationToken cancellationToken = default)
    {
        List<string> ids;
        await using (var ctx = btcpay.CreateContext())
        {
            var all = await ctx.Stores.AsNoTracking().ToListAsync(cancellationToken);
            ids = all.Where(RemovalEdits.CleanStore).Select(store => store.Id).ToList();
        }
        var cleaned = 0;
        foreach (var id in ids)
        {
            // Read again right before the save: the save writes the whole store.
            if (await stores.FindStore(id) is not { } store || !RemovalEdits.CleanStore(store))
                continue;
            await stores.UpdateStore(store);
            cleaned++;
        }

        var template = await stores.GetDefaultStoreTemplate();
        var templateCleaned = RemovalEdits.CleanStore(template);
        // Only when it names the plugin: a server without a template must not get one from this.
        if (templateCleaned)
            await stores.SetDefaultStoreTemplate(template);
        return new StoresCleaned(cleaned, templateCleaned);
    }

    public async Task<PayoutsCleaned> CancelPayoutsAsync(CancellationToken cancellationToken = default)
    {
        var cancelled = 0;
        var after = string.Empty;
        while (true)
        {
            string[] ids;
            await using (var ctx = btcpay.CreateContext())
            {
                ids = await ctx.Payouts
                    .Where(payout => EF.Functions.ILike(payout.PayoutMethodId, OurMethods)
                        && (payout.State == PayoutState.AwaitingApproval || payout.State == PayoutState.AwaitingPayment)
                        && string.Compare(payout.Id, after) > 0)
                    .OrderBy(payout => payout.Id)
                    .Select(payout => payout.Id)
                    .Take(BatchSize)
                    .ToArrayAsync(cancellationToken);
            }
            if (ids.Length == 0)
                break;
            var results = await PullPayments.Cancel(new PullPaymentHostedService.CancelRequest(ids, null));
            cancelled += results.Values.Count(result => result == PayoutPaidResult.Ok);
            after = ids[^1];
        }

        await using var last = btcpay.CreateContext();
        var inProgress = await last.Payouts.CountAsync(payout =>
            EF.Functions.ILike(payout.PayoutMethodId, OurMethods) && payout.State == PayoutState.InProgress, cancellationToken);
        return new PayoutsCleaned(cancelled, inProgress);
    }

    public async Task<InvoicesCleaned> CleanInvoicesAsync(CancellationToken cancellationToken = default)
    {
        var removed = 0;
        // An invoice that was being saved while a pass went by can carry its prompt again. A pass that
        // finds nothing to change ends the work.
        for (var pass = 1; pass <= MaxPasses; pass++)
        {
            var inPass = await CleanInvoicesOnceAsync(cancellationToken);
            removed += inPass.Removed;
            if (inPass.Changed == 0)
                break;
            if (pass == MaxPasses)
                logger.LogWarning("Invoices were still changing after {Passes} passes of the removal", MaxPasses);
        }

        await using var ctx = btcpay.CreateContext();
        var kept = await ctx.Database
            .SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM \"Invoices\", "
                + "jsonb_path_query(\"Blob2\", '$.prompts.keyvalue() ? (" + OurPrompt + ")')")
            .SingleAsync(cancellationToken);
        return new InvoicesCleaned(removed, kept);
    }

    private async Task<(int Changed, int Removed)> CleanInvoicesOnceAsync(CancellationToken cancellationToken)
    {
        var changed = 0;
        var removed = 0;
        var after = string.Empty;
        while (true)
        {
            var batch = await CleanBatchAsync(after, cancellationToken);
            if (batch.Last is null)
                break;
            changed += batch.Changed;
            removed += batch.Removed;
            after = batch.Last;
        }
        return (changed, removed);
    }

    private async Task<(string? Last, int Changed, int Removed)> CleanBatchAsync(string after, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var ctx = btcpay.CreateContext();
            var invoices = await ctx.Invoices
                // The row's version is no column of the table's own: it has to be asked for by name.
                .FromSqlRaw("SELECT *, xmin FROM \"Invoices\" WHERE \"Id\" > {0} AND " + HasOurPrompt + " ORDER BY \"Id\" LIMIT {1}", after, BatchSize)
                .ToListAsync(cancellationToken);
            if (invoices.Count == 0)
                return (null, 0, 0);
            var ids = invoices.Select(invoice => invoice.Id).ToList();
            var paid = (await ctx.Payments
                    .Where(payment => ids.Contains(payment.InvoiceDataId))
                    .Select(payment => new { payment.InvoiceDataId, payment.PaymentMethodId })
                    .Distinct()
                    .ToListAsync(cancellationToken))
                .ToLookup(payment => payment.InvoiceDataId, payment => payment.PaymentMethodId);

            var changed = 0;
            var removed = 0;
            foreach (var invoice in invoices)
            {
                var methods = paid[invoice.Id].ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (RemovalEdits.CleanInvoice(invoice.Blob2, methods) is not { } edit)
                    continue;
                invoice.Blob2 = edit.Blob;
                changed++;
                removed += edit.Removed;
            }
            try
            {
                await ctx.SaveChangesAsync(cancellationToken);
                return (ids[^1], changed, removed);
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxTries)
            {
                // Somebody saved one of these invoices in between. Nothing of the batch was written:
                // it is read again and edited as it stands now.
            }
        }
    }

    private static Task<int> CountInvoicesAsync(ApplicationDbContext ctx, string condition, CancellationToken cancellationToken) =>
        ctx.Database
            .SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM \"Invoices\" WHERE " + condition)
            .SingleAsync(cancellationToken);
}

/// <summary>Queues the plugin's uninstall with BTCPay Server's own plugin service, as its plugins page does.</summary>
public sealed class BTCPayPluginUninstall(IServiceProvider services) : IPluginUninstall
{
    private const string Delete = "delete";

    public bool Queued =>
        services.GetService<BTCPayServer.Plugins.PluginService>() is { } plugins
        && plugins.GetPendingCommands().Any(pending =>
            pending.command == Delete
            && string.Equals(pending.plugin, ExchangePayConstants.PluginIdentifier, StringComparison.OrdinalIgnoreCase));

    // Asked a second time, BTCPay Server takes its own earlier order off its list before it writes the new one.
    public void Queue() =>
        services.GetRequiredService<BTCPayServer.Plugins.PluginService>().UninstallPlugin(ExchangePayConstants.PluginIdentifier);
}
