using System.Globalization;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Services.Reporting;
using ExchangePay.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.ExchangePay.Presenters;

/// <summary>
/// What the plugin's reports on BTCPay Server's page "Reports" share. A report is the plugin's own rows of
/// one store between two times, oldest first, for the page's table, its totals and its export; it reads
/// the plugin's tables and asks no exchange.
/// <para>
/// BTCPay Server shows its reports to everybody who may view them, which is more people than may open
/// the plugin's pages. So a report asks the permission of the page that shows the same rows, and whoever
/// lacks it reads one line that says so in place of the rows.
/// </para>
/// <para>
/// A report runs inside a page of BTCPay Server, and BTCPay Server takes an exception that leaves a
/// request with a plugin in its stack as that plugin's crash: it disables the plugin and restarts. So a
/// read that fails ends here, as one line on the page and one in the log.
/// </para>
/// </summary>
public abstract class StoreReport(IDbContextFactory<ExchangePayDbContext> dbFactory, RemovalState removal, IHttpContextAccessor http,
    ILogger<StoreReport> logger) : ReportProvider
{
    /// <summary>The one column of a report that is not shown to its reader.</summary>
    public const string NoticeField = "Notice";
    /// <summary>{0} the permission the reader lacks, as BTCPay Server writes it in an API key.</summary>
    public const string NotShownText = "This report is for those who may open the same list on the plugin's pages. It needs the permission {0} in this store.";
    /// <summary>What a report says when its rows could not be read. A long range is what a reader can change.</summary>
    public const string FailedText = "This report could not be read. If it covers a long time, try a shorter one. The server's log names the kind of error.";
    /// <summary>How a report names an account its row no longer finds on the store.</summary>
    public const string GoneAccountText = PayoutPages.GoneAccountText;

    /// <summary>The permission of the plugin's page that shows the same rows.</summary>
    protected abstract string Policy { get; }

    /// <summary>The columns, and the totals the page works out from them.</summary>
    protected abstract ViewDefinition Definition();

    /// <summary>Adds the rows between the two times of <paramref name="context"/>, oldest first.</summary>
    protected abstract Task FillAsync(ExchangePayDbContext db, QueryContext context, CancellationToken cancellationToken);

    /// <summary>Once the plugin's data is being removed there is nothing to report from.</summary>
    public override bool IsAvailable() => !removal.Begun;

    public sealed override async Task Query(QueryContext queryContext, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(queryContext);
        try
        {
            // A turn like every page takes: the removal waits for a report that is being read.
            using var turn = removal.Enter();
            if (turn is null || !await MayReadAsync(queryContext.StoreId))
            {
                Say(queryContext, string.Format(CultureInfo.InvariantCulture, NotShownText, Policy));
                return;
            }
            queryContext.ViewDefinition = Definition();
            await using var db = await dbFactory.CreateDbContextAsync(cancellation);
            await FillAsync(db, queryContext, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Whoever asked has left: nobody reads the answer, and nothing went wrong.
            Say(queryContext, FailedText);
        }
        catch (Exception exception)
        {
            // The error's own text stays out of the log: nobody has checked what it holds.
            logger.LogWarning("Store {StoreId}: the report \"{Report}\" could not be read ({Error})", queryContext.StoreId, Name, exception.GetType().Name);
            Say(queryContext, FailedText);
        }
    }

    /// <summary>Makes the report one line of words, in place of whatever it held: half a list reads as a whole one.</summary>
    private static void Say(QueryContext context, string words)
    {
        context.ViewDefinition = new ViewDefinition { Fields = [new StoreReportResponse.Field(NoticeField, "string")] };
        context.Data.Clear();
        var line = context.CreateData();
        line.Add(words);
        context.Data.Add(line);
    }

    /// <summary>
    /// Whether whoever asks may open the page with the same rows. The question goes to BTCPay Server's own
    /// rules for the request at hand, so it holds for a signed-in user and for an API key alike. Where no
    /// request is at hand nobody can be asked, and the rows are not shown.
    /// </summary>
    private async Task<bool> MayReadAsync(string storeId)
    {
        if (http.HttpContext is not { } request || string.IsNullOrWhiteSpace(storeId))
            return false;
        // Asked of the request's own services: BTCPay Server keeps what answers it for one request.
        var authorization = request.RequestServices.GetRequiredService<IAuthorizationService>();
        return (await authorization.AuthorizeAsync(request.User, storeId, Policy)).Succeeded;
    }

    /// <summary>
    /// An amount as the report page takes it: the value, and how many decimals to write it with. The
    /// value's own decimals without zeros at the end, so the report shows the digits the plugin's pages
    /// show; a total takes the most decimals of what it adds up.
    /// </summary>
    protected static JObject? Amount(decimal? value)
    {
        if (value is not { } amount)
            return null;
        var plain = Digits.Plain(amount);
        var point = plain.IndexOf('.', StringComparison.Ordinal);
        return new FormattedAmount(decimal.Parse(plain, CultureInfo.InvariantCulture), point < 0 ? 0 : plain.Length - point - 1).ToJObject();
    }

    /// <summary>A time of the two a report is asked for, as the database compares it.</summary>
    protected static DateTimeOffset Utc(DateTimeOffset time) => time.ToUniversalTime();

    /// <summary>How a report names one of the store's accounts.</summary>
    protected sealed record AccountName(string Label, string ExchangeName);

    /// <summary>The store's accounts, by the id of their row and by the exchange account they stand for.</summary>
    protected sealed record AccountNames(IReadOnlyDictionary<string, AccountName> ById, IReadOnlyDictionary<string, AccountName> ByKey)
    {
        /// <summary>The account of a row, or what stands for one the store no longer has.</summary>
        public AccountName Of(string? id, string key)
        {
            if (id is not null && ById.TryGetValue(id, out var byId))
                return byId;
            if (ByKey.TryGetValue(key, out var byKey))
                return byKey;
            return new AccountName(GoneAccountText, PayoutPlanner.ExchangeName(key.Split(':')[0]));
        }
    }

    protected static async Task<AccountNames> AccountsAsync(ExchangePayDbContext db, string storeId, CancellationToken cancellationToken)
    {
        var rows = await db.Accounts.AsNoTracking().Where(a => a.StoreId == storeId).OrderBy(a => a.Priority).ThenBy(a => a.Id)
            .Select(a => new { a.Id, a.AccountKey, a.Label, a.Exchange }).ToListAsync(cancellationToken);
        var byId = new Dictionary<string, AccountName>(StringComparer.Ordinal);
        var byKey = new Dictionary<string, AccountName>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var name = new AccountName(row.Label, PayoutPlanner.ExchangeName(row.Exchange));
            byId[row.Id] = name;
            // Connected twice, the first in the store's order stands for the exchange account.
            byKey.TryAdd(row.AccountKey, name);
        }
        return new AccountNames(byId, byKey);
    }
}

/// <summary>
/// The deposits read from the store's exchange accounts, by the time the plugin first read each: the ones
/// credited to the store's invoices and the ones on its accounts that no invoice owns.
/// </summary>
public sealed class DepositsReport(IDbContextFactory<ExchangePayDbContext> dbFactory, RemovalState removal, IHttpContextAccessor http,
    ILogger<StoreReport> logger) : StoreReport(dbFactory, removal, http, logger)
{
    public const string ReportName = "ExchangePay deposits";

    public override string Name => ReportName;
    protected override string Policy => Policies.CanModifyStoreSettings;

    protected override ViewDefinition Definition() => new()
    {
        Fields =
        [
            new("Date", "datetime"),
            new("ExchangeTime", "datetime"),
            new("Account", "string"),
            new("Exchange", "string"),
            new("Asset", "string"),
            new("Network", "string"),
            new("Amount", "amount"),
            new("State", "string"),
            new("InvoiceId", "invoice_id"),
            new("SetAside", "boolean"),
            new("DepositId", "string"),
            new("TransactionId", "string")
        ],
        Charts =
        {
            new()
            {
                Name = "Aggregated by asset",
                Groups = { "Asset", "State" },
                Totals = { "Asset" },
                HasGrandTotal = false,
                Aggregates = { "Amount" }
            }
        }
    };

    protected override async Task FillAsync(ExchangePayDbContext db, QueryContext context, CancellationToken cancellationToken)
    {
        var accounts = await AccountsAsync(db, context.StoreId, cancellationToken);
        var from = Utc(context.From);
        var to = Utc(context.To);
        var rows = await DepositQueries.Visible(db, context.StoreId)
            .Where(d => d.FirstSeen >= from && d.FirstSeen <= to)
            .OrderBy(d => d.FirstSeen).ThenBy(d => d.Id)
            .Select(d => new
            {
                d.FirstSeen, d.Timestamp, d.AccountKey, d.Asset, d.NetworkId, d.Chain, d.Amount, d.State, d.InvoiceId, d.SetAsideAt, d.DepositId, d.TxId
            })
            .ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            // A deposit is shown under the store's own account for the exchange account it arrived on.
            var account = accounts.Of(null, row.AccountKey);
            var data = context.CreateData();
            data.Add(row.FirstSeen);
            data.Add(row.Timestamp);
            data.Add(account.Label);
            data.Add(account.ExchangeName);
            data.Add(row.Asset);
            data.Add(row.NetworkId ?? row.Chain);
            data.Add(Amount(row.Amount));
            data.Add(row.State.ToString());
            data.Add(row.InvoiceId);
            data.Add(row.SetAsideAt is not null);
            data.Add(row.DepositId);
            data.Add(row.TxId);
            context.Data.Add(data);
        }
    }
}

/// <summary>
/// The store's settlement runs that ended, by the time they ended: what was sold and what it brought, and
/// what was sent to a main account and what arrived there.
/// </summary>
public sealed class SettlementRunsReport(IDbContextFactory<ExchangePayDbContext> dbFactory, RemovalState removal, IHttpContextAccessor http,
    ILogger<StoreReport> logger) : StoreReport(dbFactory, removal, http, logger)
{
    public const string ReportName = "ExchangePay settlement runs";
    public const string SaleWord = "Sale";
    public const string TransferWord = "Transfer";

    public override string Name => ReportName;
    protected override string Policy => Policies.CanModifyStoreSettings;

    protected override ViewDefinition Definition() => new()
    {
        Fields =
        [
            new("Ended", "datetime"),
            new("Started", "datetime"),
            new("Kind", "string"),
            new("Account", "string"),
            new("Exchange", "string"),
            new("Asset", "string"),
            new("Amount", "amount"),
            new("Sold", "amount"),
            new("ReceivedAsset", "string"),
            new("Received", "amount"),
            new("State", "string"),
            new("RunId", "string")
        ],
        Charts =
        {
            new()
            {
                Name = "Aggregated by asset",
                Groups = { "Asset", "Kind", "State" },
                Totals = { "Asset" },
                HasGrandTotal = false,
                Aggregates = { "Amount", "Sold" }
            },
            new()
            {
                Name = "Received by asset",
                Groups = { "ReceivedAsset", "Kind" },
                Totals = { "ReceivedAsset" },
                HasGrandTotal = false,
                Aggregates = { "Received" }
            }
        }
    };

    protected override async Task FillAsync(ExchangePayDbContext db, QueryContext context, CancellationToken cancellationToken)
    {
        var accounts = await AccountsAsync(db, context.StoreId, cancellationToken);
        var storeId = context.StoreId;
        var from = Utc(context.From);
        var to = Utc(context.To);
        var ended = db.SettlementRuns.AsNoTracking().Where(r => r.StoreId == storeId && r.FinishedAt >= from && r.FinishedAt <= to);
        var rows = await ended.OrderBy(r => r.FinishedAt).ThenBy(r => r.Id)
            .Select(r => new
            {
                r.Id, r.FinishedAt, r.CreatedAt, r.Kind, r.AccountId, r.AccountKey, r.Asset, r.Amount, r.TargetAsset, r.ArrivedAmount, r.State
            })
            .ToListAsync(cancellationToken);
        // What the sales of those runs sold and brought, added up by the database: a run sells in one
        // request or in several.
        var sales = (await (from run in ended
                    join step in db.SettlementSteps.AsNoTracking() on run.Id equals step.RunId
                    where step.Kind == SettlementStepKind.Sell
                    group step by step.RunId
                    into steps
                    select new { RunId = steps.Key, Sold = steps.Sum(s => s.Sold ?? 0m), Received = steps.Sum(s => s.Received ?? 0m) })
                .ToListAsync(cancellationToken))
            .ToDictionary(s => s.RunId, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var account = accounts.Of(row.AccountId, row.AccountKey);
            var sale = row.Kind == SettlementRunKind.Convert;
            sales.TryGetValue(row.Id, out var sold);
            var data = context.CreateData();
            data.Add(row.FinishedAt);
            data.Add(row.CreatedAt);
            data.Add(sale ? SaleWord : TransferWord);
            data.Add(account.Label);
            data.Add(account.ExchangeName);
            data.Add(row.Asset);
            data.Add(Amount(row.Amount));
            data.Add(sale ? Amount(sold?.Sold ?? 0m) : null);
            data.Add(sale ? row.TargetAsset : row.Asset);
            data.Add(sale ? Amount(sold?.Received ?? 0m) : Amount(row.ArrivedAmount));
            data.Add(row.State.ToString());
            data.Add(row.Id);
            context.Data.Add(data);
        }
    }
}

/// <summary>
/// The store's payout withdrawals that ended, by the time they ended: what each payout's recipient was
/// sent from which account, the fee the person confirmed, the fee the exchange reported and how it ended.
/// </summary>
public sealed class PayoutWithdrawalsReport(IDbContextFactory<ExchangePayDbContext> dbFactory, RemovalState removal, IHttpContextAccessor http,
    ILogger<StoreReport> logger) : StoreReport(dbFactory, removal, http, logger)
{
    public const string ReportName = "ExchangePay payout withdrawals";

    public override string Name => ReportName;
    protected override string Policy => Policies.CanManagePayouts;

    protected override ViewDefinition Definition() => new()
    {
        Fields =
        [
            new("Ended", "datetime"),
            new("Started", "datetime"),
            new("PayoutId", "string"),
            new("Account", "string"),
            new("Exchange", "string"),
            new("Asset", "string"),
            new("Network", "string"),
            new("Amount", "amount"),
            new("ConfirmedFee", "amount"),
            new("ReportedFee", "amount"),
            new("State", "string"),
            new("Destination", "string"),
            new("TransactionId", "string")
        ],
        Charts =
        {
            new()
            {
                Name = "Aggregated by asset",
                Groups = { "Asset", "State" },
                Totals = { "Asset" },
                HasGrandTotal = false,
                Aggregates = { "Amount", "ConfirmedFee", "ReportedFee" }
            }
        }
    };

    protected override async Task FillAsync(ExchangePayDbContext db, QueryContext context, CancellationToken cancellationToken)
    {
        var accounts = await AccountsAsync(db, context.StoreId, cancellationToken);
        var storeId = context.StoreId;
        var from = Utc(context.From);
        var to = Utc(context.To);
        var rows = await db.PayoutWithdrawals.AsNoTracking()
            .Where(w => w.StoreId == storeId && w.FinishedAt >= from && w.FinishedAt <= to)
            .OrderBy(w => w.FinishedAt).ThenBy(w => w.Id)
            .Select(w => new
            {
                w.FinishedAt, w.CreatedAt, w.PayoutId, w.AccountId, w.AccountKey, w.Asset, w.NetworkId, w.PayoutAmount, w.ConfirmedFee, w.Fee,
                w.State, w.Address, w.TxId
            })
            .ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            var account = accounts.Of(row.AccountId, row.AccountKey);
            var data = context.CreateData();
            data.Add(row.FinishedAt);
            data.Add(row.CreatedAt);
            data.Add(row.PayoutId);
            data.Add(account.Label);
            data.Add(account.ExchangeName);
            data.Add(row.Asset);
            data.Add(row.NetworkId);
            data.Add(Amount(row.PayoutAmount));
            data.Add(Amount(row.ConfirmedFee));
            // The exchange's own word for the fee, where it gives one.
            data.Add(Amount(row.Fee));
            data.Add(row.State.ToString());
            data.Add(row.Address);
            data.Add(row.TxId);
            context.Data.Add(data);
        }
    }
}
