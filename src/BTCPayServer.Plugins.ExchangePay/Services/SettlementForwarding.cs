using System.Globalization;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Sweeping;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What planning a transfer of one pool came to.</summary>
/// <param name="RunId">The run that was made, or null.</param>
/// <param name="Note">The pool's note: why no run was made, or what was passed over.</param>
/// <param name="Wait">How long the pool waits when no run was made; null when the planning is simply left to the next pass.</param>
public sealed record ForwardPlan(string? RunId, string? Note, PlanWait? Wait);

/// <summary>
/// Transfers to the main account: which pools are sent, over which network, to which
/// destination and how much, and every check that must hold before a withdrawal leaves. A destination is
/// an address of the main account, read from that account with its own key and never typed by anyone.
/// By default it is used as it was read. Where the store's settings ask for it
/// (<see cref="SettlementSettings.ConfirmsAddresses"/>), nothing is sent to one that a person has not
/// confirmed, and only its proof amount is sent until that proof arrived.
/// </summary>
public sealed class SettlementForwarding(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    AccountCatalogues catalogues,
    CatalogueReader catalogueReader,
    ILogger<SettlementForwarding> logger)
{
    public const string SwitchedOffText = "Transfers to the main account are switched off for this store.";
    public const string NoMainText = "No main account is chosen for this store.";
    public const string MainGoneText = "The main account is no longer one of this store's main accounts.";
    public const string MainOffText = "The main account is switched off.";
    public const string MainKeyRefusedText = "The exchange refused the main account's key. Test the key first.";
    public const string MainChangedText = "The main account has changed since this transfer was planned.";
    public const string AccountOffText = "The exchange account is switched off.";
    public const string MayNotWithdrawText = "The exchange account may not withdraw.";
    public const string CannotWithdrawText = "The plugin can't withdraw from this exchange account.";
    public const string KeyRefusedText = "The exchange refused this account's key. Test the key first.";
    public const string KeyCheckText = "The key of this account does not pass the check for withdrawing. Test the key first.";
    public const string NoRouteText = "No network with a known withdrawal fee takes {0} from this account to the main account.";
    public const string WaitsForConfirmText = "The address on {0} (fee {1}) waits for you to confirm it.";
    public const string NewAddressText = "The main account's address of {0} on {1} was read and waits for you to confirm it.";
    public const string WaitsForArrivalText = "The next transfer over {0} waits until the last one was seen at the main account.";
    public const string DestinationWaitsText = "The address of this transfer waits for a person to confirm it.";
    public const string SuspendedText = "The address on {0} is suspended: {1}";
    public const string NotNamedText = "The address on {0} takes no transfer from this account: {1}";
    public const string BusyText = "A transfer over {0} is still on its way.";
    public const string BelowProofText = "The pool holds less than the proof amount ({0} {1}) and its fee on {2}.";
    public const string ProofTooSmallText = "The proof amount {0} {1} is below the exchange's minimum on {2}.";
    public const string ProofTooLargeText = "The proof amount {0} {1} is above the most the exchange sends in one withdrawal on {2}.";
    public const string AddressReadFailedText = "The main account's address could not be read: {0}";
    public const string AddressChangedText = "The exchange now gives another address.";
    public const string AddressReplacedText = "The exchange now gives another address on {0}. It was read again and is used from now on.";
    public const string ReceiverAddressText = "This address belongs to an account that receives payments.";
    public const string DestinationGoneText = "The address of this transfer was replaced or suspended.";
    public const string DestinationChangedText = "The address of this transfer is not the one the step was made for.";
    public const string NoNetworkText = "The exchange no longer allows withdrawals of {0} on {1}.";
    public const string FeeRoseText = "The withdrawal fee on {0} is now {1}, more than the {2} planned.";
    public const string CatalogueFailedText = "The account's networks could not be read again: {0}";
    public const string PlannedText = "Transfer of {0} {1} to the main account planned over {2}, fee {3}.";
    public const string ProofPlannedText = "Proof transfer of {0} {1} to the main account planned over {2}, fee {3}.";
    public const string AwaitsApprovalText = " It waits for a person to approve it.";
    // Why no network takes the pool's amount. Each is written once, for the network that comes closest,
    // however many networks the two accounts share. {1} is the asset; the last place holds OfNetworksText
    // when more than one network was refused for the same reason.
    public const string NothingLeftText = "Too little to send: the pool holds {0} {1}, and the network fee is {2} {1} on {3}{4}.";
    public const string BelowOwnMinimumText = "After the network fee, {0} {1} could be sent, less than the \"Smallest transfer\" set in {3} ({2} {1}).";
    public const string BelowWithdrawMinimumText = "{0} sends at least {2} {1} on {3}{5}; after the network fee, the pool could send {4} {1}.";
    public const string BelowDepositMinimumText = "The main account is credited with at least {0} {1} on {2}{3}; less would arrive.";
    public const string FeeShareText = "The network fee of {0} {1} on {2}{3} is more than {4}% of the {5} {1} that would be sent. The share is the \"Largest fee share\" in {6}.";
    public const string OfNetworksText = ", the lowest of {0} networks";
    // In place of OfNetworksText where the account has no list of networks: a transfer then only goes over
    // the network with the lowest fee, and {0} is how many networks both accounts have.
    public const string LowestFeeNetworkText = ", the network with the lowest fee of the {0} both accounts have";
    public const string OnlyLowestFeeText = "A transfer only goes over the network with the lowest fee. To send over another one, choose it under \"Networks for transfers\" on the account.";

    /// <summary>A destination's address is read again before a transfer when it was read longer ago than this.</summary>
    public static readonly TimeSpan AddressServes = TimeSpan.FromHours(1);
    /// <summary>The sending account's networks are read again before a withdrawal when they are older than this.</summary>
    public static readonly TimeSpan CatalogueServes = TimeSpan.FromMinutes(10);

    private const string Schema = ExchangePayConstants.DatabaseSchema;
    private const string LockDestination = $"SELECT * FROM \"{Schema}\".\"SettlementDestinations\" WHERE \"Id\" = {{0}} FOR UPDATE";

    // ---- Who may forward ---------------------------------------------------------------------------

    /// <summary>Who switched transfers off: the store, or a value an exchange or an account has of its own.</summary>
    public static string ForwardingOffText(SettingLayer by) => by switch
    {
        SettingLayer.Account => "Transfers to the main account are switched off for this account, in its own settings.",
        SettingLayer.Exchange => "Transfers to the main account are switched off for this exchange, in its own settings.",
        _ => SwitchedOffText
    };

    /// <summary>Why an account's pools are not sent to the main account, or null when they may be.</summary>
    /// <param name="settings">The settings as they hold for the account.</param>
    public static string? WhyNotForwarding(AccountData account, SettlementSettings settings)
    {
        if (!settings.Forward)
            return ForwardingOffText(settings.SourceOf(SettingCatalog.Forward));
        if (string.IsNullOrEmpty(settings.MainAccountId))
            return NoMainText;
        if (!account.Enabled)
            return AccountOffText;
        if (!account.MayWithdraw)
            return MayNotWithdrawText;
        if (AccountCapabilities.Parse(account.Capabilities) is not { SupportsWithdrawal: true })
            return CannotWithdrawText;
        if (account.AuthFailedAt is not null || account.MoneyKeyRefusedAt is not null)
            return KeyRefusedText;
        if (!AccountService.CheckStoredKey(account).Ok)
            return KeyCheckText;
        return null;
    }

    /// <summary>
    /// The store's main account, when it is one and may take a transfer from <paramref name="source"/>: the rule
    /// that one key never serves both roles is checked again here.
    /// </summary>
    internal static async Task<(AccountData? Main, string? Why)> MainAccountAsync(ExchangePayDbContext db, AccountData source, SettlementSettings settings,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(settings.MainAccountId))
            return (null, NoMainText);
        var main = await db.Accounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == settings.MainAccountId && a.StoreId == source.StoreId && a.Role == AccountRole.Main, cancellationToken);
        if (main is null)
            return (null, MainGoneText);
        if (!main.Enabled)
            return (null, MainOffText);
        if (main.AuthFailedAt is not null)
            return (null, MainKeyRefusedText);
        var name = ExchangeRegistry.Find(source.Exchange)?.DisplayName ?? source.Exchange;
        if (await AccountService.RoleConflictAsync(db, source.Exchange, source.AccountUid, source.AccountKey, AccountRole.Receive, source.Id, name,
                cancellationToken) is { } conflict)
            return (null, conflict);
        if (main.AccountKey == source.AccountKey)
            return (null, AccountService.ReceiveAlsoMainText);
        return (main, null);
    }

    /// <summary>
    /// Whether an address, with its memo, is one that a receiving account was given
    /// for payments, in its stored addresses or in a reservation that is still active.
    /// </summary>
    internal static async Task<bool> BelongsToReceiverAsync(ExchangePayDbContext db, string address, string? memo, CancellationToken cancellationToken)
    {
        var wanted = address.Trim().ToLowerInvariant();
        var wantedMemo = (memo ?? "").Trim();
        var cached = await (
            from c in db.AddressCache.AsNoTracking()
            join a in db.Accounts.AsNoTracking() on c.AccountId equals a.Id
            where a.Role == AccountRole.Receive && c.Address.ToLower() == wanted
            select c.Memo).ToListAsync(cancellationToken);
        var reserved = await db.Reservations.AsNoTracking()
            .Where(r => r.Active && r.Address != null && r.Address.ToLower() == wanted)
            .Select(r => r.Memo).ToListAsync(cancellationToken);
        return cached.Concat(reserved).Any(m => string.Equals((m ?? "").Trim(), wantedMemo, StringComparison.Ordinal));
    }

    /// <summary>The state a destination is in.</summary>
    public static DestinationState StateOf(SettlementDestinationData destination) =>
        destination.ReplacedAt is not null ? DestinationState.Replaced
        : destination.SuspendedAt is not null ? DestinationState.Suspended
        : destination.ConfirmedAt is null ? DestinationState.Read
        : destination.ProvenAt is null ? DestinationState.Confirmed
        : DestinationState.Proven;

    /// <summary>
    /// Whether a destination may take a transfer. One that is suspended or replaced takes none. Where a
    /// person confirms addresses, an address that was only read takes none either, a confirmed one takes
    /// only its proof, and ordinary transfers follow once the proof arrived. Where no person does, an
    /// address takes ordinary transfers as soon as it was read.
    /// </summary>
    internal static bool MayTake(SettlementDestinationData destination, bool isProof, SettlementSettings settings) =>
        StateOf(destination) switch
        {
            DestinationState.Proven => true,
            DestinationState.Confirmed => isProof || !settings.ConfirmsAddresses,
            DestinationState.Read => !settings.ConfirmsAddresses,
            _ => false
        };

    /// <summary>Why a destination does not take a run's transfer, or null when it does.</summary>
    private static string? WhyNotTaking(SettlementDestinationData destination, SettlementRunData run, SettlementSettings settings) =>
        MayTake(destination, run.IsProof, settings) ? null
        : StateOf(destination) == DestinationState.Read ? DestinationWaitsText
        : DestinationGoneText;

    /// <summary>
    /// The proof amount a confirmation offers: the larger of the sending accounts' withdrawal
    /// minimum and the main account's deposit minimum plus the fee, rounded up to the coarsest precision.
    /// Null when no minimum is known: the person then gives the amount.
    /// </summary>
    public static decimal? DefaultProofAmount(IEnumerable<AssetNetwork> sources, AssetNetwork? main)
    {
        var known = new List<decimal>();
        var precision = 8;
        foreach (var source in sources)
        {
            if (source.WithdrawMin is > 0m and var min)
                known.Add(min);
            if (main?.MinDeposit is > 0m and var minDeposit)
                known.Add(minDeposit + (source.WithdrawFee ?? 0m));
            if (source.WithdrawPrecision is { } p)
                precision = Math.Min(precision, p);
        }
        if (known.Count == 0)
            return null;
        return RoundUp(known.Max(), Math.Max(precision, 0));
    }

    private static decimal RoundUp(decimal value, int decimals)
    {
        var down = SweepPlanner.RoundDown(value, decimals);
        if (down == value)
            return value;
        var step = 1m;
        for (var i = 0; i < Math.Min(decimals, 18); i++)
            step /= 10m;
        return down + step;
    }

    /// <summary>
    /// The networks a transfer of an account may use. With no list on the account it is the network with the
    /// lowest fee among all both accounts have, and no other: a transfer that this network does not take
    /// waits, it never goes over a dearer one. Networks with the same lowest fee are all allowed. With a
    /// list it is the networks of the list, in its order.
    /// </summary>
    internal static IReadOnlyList<SweepRoute> AllowedRoutes(AccountData account, IReadOnlyList<SweepRoute> routes)
    {
        if (string.IsNullOrWhiteSpace(account.ForwardNetworks))
            return LowestFee(routes);
        List<string>? allowed;
        try
        {
            allowed = JsonConvert.DeserializeObject<List<string>>(account.ForwardNetworks);
        }
        catch (JsonException)
        {
            allowed = null;
        }
        if (allowed is null || allowed.Count == 0)
            return LowestFee(routes);
        return allowed.Select(id => routes.FirstOrDefault(r => string.Equals(r.Source.NetworkId, id, StringComparison.OrdinalIgnoreCase)))
            .OfType<SweepRoute>().Distinct().ToArray();
    }

    /// <summary>The routes with the lowest fee of all, in the order they came in.</summary>
    internal static IReadOnlyList<SweepRoute> LowestFee(IReadOnlyList<SweepRoute> routes)
    {
        if (routes.Count == 0)
            return routes;
        var lowest = routes.Min(r => r.Fee);
        return routes.Where(r => r.Fee == lowest).ToArray();
    }

    internal static string NetworkName(AssetNetwork network) => network.NetworkId;

    // ---- Destinations ----------------------------------------------------------------------------

    /// <summary>Reads the main account's address for an asset on a network.</summary>
    internal async Task<DepositAddress> ReadAddressAsync(AccountData main, string asset, string chain, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(MoneyRequests.CallLimit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        return await clients.GetClient(main).GetDepositAddressAsync(asset, chain, linked.Token);
    }

    /// <summary>
    /// What checking a destination before a transfer came to: a refusal (the destination may not be used
    /// now), and whether that refusal passes with time (a read that failed) rather than needing a person.
    /// </summary>
    internal sealed record DestinationCheck(string? Refusal, bool Passes);

    /// <summary>
    /// Checks a destination before a transfer is planned or sent: its address read
    /// within the hour (read again otherwise), and not one that a receiving account was given (which
    /// suspends it). A changed address or memo suspends it where a person confirms addresses
    /// (<paramref name="confirms"/>); elsewhere the row gives way to a new one with the address the exchange
    /// gives now, and the transfer at hand is not sent: it is planned again for the new address. A read
    /// that fails suspends nothing.
    /// </summary>
    internal async Task<DestinationCheck> CheckDestinationAsync(SettlementDestinationData destination, AccountData main, bool confirms,
        CancellationToken cancellationToken)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var now = await db.NowAsync(cancellationToken);
            if (await BelongsToReceiverAsync(db, destination.Address, destination.Memo, cancellationToken))
                return new DestinationCheck(await SuspendAsync(destination, ReceiverAddressText, cancellationToken), false);
            if (now - destination.ReadAt < AddressServes)
                return new DestinationCheck(null, false);
        }
        DepositAddress read;
        try
        {
            read = await ReadAddressAsync(main, destination.Asset, destination.Chain, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "Destination {DestinationId}: the main account's address of {Asset} on {Network} could not be read again",
                destination.Id, destination.Asset, destination.NetworkId);
            return new DestinationCheck(string.Format(CultureInfo.InvariantCulture, AddressReadFailedText, ErrorText.Describe(e)), true);
        }
        if (!SameAddress(read.Address, read.Memo, destination.Address, destination.Memo))
        {
            if (confirms)
                return new DestinationCheck(await SuspendAsync(destination, AddressChangedText, cancellationToken), false);
            await ReplaceAsync(destination, read, cancellationToken);
            return new DestinationCheck(string.Format(CultureInfo.InvariantCulture, AddressReplacedText, destination.NetworkId), true);
        }
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var now = await db.NowAsync(cancellationToken);
            await db.SettlementDestinations.Where(d => d.Id == destination.Id && d.ReplacedAt == null && d.SuspendedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.ReadAt, now), cancellationToken);
            destination.ReadAt = now;
        }
        return new DestinationCheck(null, false);
    }

    internal static bool SameAddress(string address, string? memo, string otherAddress, string? otherMemo) =>
        string.Equals(address.Trim(), otherAddress.Trim(), StringComparison.Ordinal) &&
        string.Equals((memo ?? "").Trim(), (otherMemo ?? "").Trim(), StringComparison.Ordinal);

    /// <summary>
    /// A destination whose address the exchange no longer gives makes way for a row with the address it
    /// gives now. The old row stays as a record, and whatever was planned for it is not sent.
    /// </summary>
    private async Task ReplaceAsync(SettlementDestinationData destination, DepositAddress read, CancellationToken cancellationToken)
    {
        try
        {
            await SettlementSql.TransactAsync(dbFactory, async db =>
            {
                var locked = (await db.SettlementDestinations.FromSqlRaw(LockDestination, destination.Id).ToListAsync(cancellationToken)).SingleOrDefault();
                if (locked is null || locked.ReplacedAt is not null || locked.SuspendedAt is not null)
                {
                    destination.ReplacedAt ??= locked?.ReplacedAt;
                    destination.SuspendedAt ??= locked?.SuspendedAt;
                    return 0;
                }
                var now = await db.NowAsync(cancellationToken);
                locked.ReplacedAt = now;
                await db.SaveChangesAsync(cancellationToken);
                db.SettlementDestinations.Add(new SettlementDestinationData
                {
                    Id = AccountService.NewId(),
                    StoreId = locked.StoreId,
                    MainAccountId = locked.MainAccountId,
                    MainAccountKey = locked.MainAccountKey,
                    Asset = locked.Asset,
                    NetworkId = locked.NetworkId,
                    Chain = locked.Chain,
                    Address = read.Address,
                    Memo = string.IsNullOrWhiteSpace(read.Memo) ? null : read.Memo,
                    ReadAt = now
                });
                await db.SaveChangesAsync(cancellationToken);
                destination.ReplacedAt = now;
                logger.LogWarning("Destination {DestinationId} ({Asset} on {Network} of main account {MainAccountId}): the exchange now gives another address; it was read again and replaces this one",
                    locked.Id, locked.Asset, locked.NetworkId, locked.MainAccountId);
                return 1;
            }, cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another pass replaced it at the same moment; its row stands.
        }
    }

    /// <summary>Suspends a destination with the sentence its page prints. Returns that sentence.</summary>
    private async Task<string> SuspendAsync(SettlementDestinationData destination, string reason, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var now = await db.NowAsync(CancellationToken.None);
        var suspended = await db.SettlementDestinations.Where(d => d.Id == destination.Id && d.SuspendedAt == null && d.ReplacedAt == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(d => d.SuspendedAt, now)
                .SetProperty(d => d.SuspendedReason, reason), CancellationToken.None);
        if (suspended == 1)
            logger.LogWarning("Destination {DestinationId} ({Asset} on {Network} of main account {MainAccountId}) is suspended: {Reason}",
                destination.Id, destination.Asset, destination.NetworkId, destination.MainAccountId, reason);
        destination.SuspendedAt ??= now;
        destination.SuspendedReason ??= reason;
        return string.Format(CultureInfo.InvariantCulture, SuspendedText, destination.NetworkId, reason);
    }

    /// <summary>
    /// Reads the main account's address of a network for the first time and stores it as <c>Read</c>.
    /// Null when another pool of the store stored it at the same moment.
    /// </summary>
    private async Task<SettlementDestinationData?> AddDestinationAsync(AccountData main, string asset, SweepRoute route, bool confirms,
        CancellationToken cancellationToken)
    {
        var read = await ReadAddressAsync(main, asset, route.Destination.Chain, cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = await db.NowAsync(cancellationToken);
        var destination = new SettlementDestinationData
        {
            Id = AccountService.NewId(),
            StoreId = main.StoreId,
            MainAccountId = main.Id,
            MainAccountKey = main.AccountKey,
            Asset = asset,
            NetworkId = route.Destination.NetworkId,
            Chain = route.Destination.Chain,
            Address = read.Address,
            Memo = string.IsNullOrWhiteSpace(read.Memo) ? null : read.Memo,
            ReadAt = now
        };
        db.SettlementDestinations.Add(destination);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Store {StoreId}: the main account's address of {Asset} on {Network} was read{Waits}",
                main.StoreId, asset, route.Destination.NetworkId, confirms ? " and waits for a person to confirm it" : "");
            return destination;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another pool of the store read it at the same moment; its row stands.
            return null;
        }
    }

    /// <summary>A new <c>Read</c> row in place of a destination (decision ReplaceDestination); the old row stays as a record.</summary>
    internal async Task<SettlementDestinationData> ReadReplacementAsync(SettlementDestinationData old, AccountData main, CancellationToken cancellationToken)
    {
        var read = await ReadAddressAsync(main, old.Asset, old.Chain, cancellationToken);
        return new SettlementDestinationData
        {
            Id = AccountService.NewId(),
            StoreId = old.StoreId,
            MainAccountId = old.MainAccountId,
            MainAccountKey = old.MainAccountKey,
            Asset = old.Asset,
            NetworkId = old.NetworkId,
            Chain = old.Chain,
            Address = read.Address,
            Memo = string.IsNullOrWhiteSpace(read.Memo) ? null : read.Memo
        };
    }

    /// <summary>Destinations a transfer is on its way to: an open run towards them, or an arrival still awaited.</summary>
    internal static Task<List<string>> BusyAsync(ExchangePayDbContext db, IReadOnlyCollection<string> destinationIds, CancellationToken cancellationToken) =>
        db.SettlementRuns.AsNoTracking()
            .Where(r => r.DestinationId != null && destinationIds.Contains(r.DestinationId) &&
                        (r.FinishedAt == null || r.ArrivalState == ArrivalState.Waiting || r.ArrivalState == ArrivalState.Overdue))
            .Select(r => r.DestinationId!).Distinct().ToListAsync(cancellationToken);

    // ---- Planning ----------------------------------------------------------------------------------

    private sealed record Choice(SweepRoute Route, SettlementDestinationData Destination, decimal Amount, bool IsProof);

    /// <summary>
    /// Plans a transfer of the pool to the main account: the network, the
    /// destination and the amount, and inserts the run with its reservation of the amount and the fee.
    /// The caller has checked the pool, the settings and that the account forwards.
    /// </summary>
    internal async Task<ForwardPlan> PlanAsync(SettlementPoolData pool, AccountData account, SettlementSettings settings, CancellationToken cancellationToken)
    {
        AccountData main;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var (found, why) = await MainAccountAsync(db, account, settings, cancellationToken);
            if (found is null)
                return new ForwardPlan(null, $"{SettlementPlanner.KeptText} {why}", PlanWait.Stops);
            main = found;
        }
        // The cheapest network is judged by the fees the exchange reports now. A read that fails leaves the
        // stored ones to plan with: a withdrawal is never sent for more than the fee it was planned with.
        if (account.CatalogueAt is not { } readAt || DateTimeOffset.UtcNow - readAt > CatalogueServes)
        {
            if (await catalogueReader.ReadInBackgroundAsync(account.Id, cancellationToken) is { } failed)
                logger.LogInformation("Pool {PoolId}: the account's networks could not be read again before planning ({Failure}); the stored ones are used",
                    pool.Id, failed);
        }
        var lists = await catalogues.OfAsync([account.Id, main.Id], cancellationToken);
        var shared = SweepPlanner.Routes(pool.Asset, lists[account.Id], lists[main.Id], account.Exchange == main.Exchange);
        var routes = AllowedRoutes(account, shared);
        // With no list on the account only the network with the lowest fee is a route; the notes say so.
        var lowestOnly = routes.Count < shared.Count && routes.SequenceEqual(LowestFee(shared));
        if (routes.Count == 0)
            return new ForwardPlan(null, string.Format(CultureInfo.InvariantCulture, NoRouteText, pool.Asset), PlanWait.NeedsMore);

        List<SettlementDestinationData> current;
        List<string> busy;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            current = await db.SettlementDestinations.AsNoTracking()
                .Where(d => d.StoreId == pool.StoreId && d.MainAccountId == main.Id && d.Asset == pool.Asset && d.ReplacedAt == null)
                .ToListAsync(cancellationToken);
            busy = await BusyAsync(db, current.Select(d => d.Id).ToArray(), cancellationToken);
        }

        var notes = new List<string>();
        var overLimit = new List<RefusedRoute>();
        var wait = PlanWait.Stops;
        var mode = ExchangeRegistry.Find(account.Exchange)?.WithdrawFeeMode ?? WithdrawFeeMode.Unknown;
        var confirms = settings.ConfirmsAddresses;
        Choice? choice = null;
        foreach (var route in routes)
        {
            var network = NetworkName(route.Source);
            var fee = Digits.Plain(route.Fee);
            var destination = current.FirstOrDefault(d => d.NetworkId == route.Destination.NetworkId);
            if (destination is null && confirms)
            {
                // Every network's address is read at once, so that a person can confirm them in one visit.
                try
                {
                    destination = await AddDestinationAsync(main, pool.Asset, route, confirms, cancellationToken);
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(e, "Pool {PoolId}: the main account's address of {Asset} on {Network} could not be read", pool.Id, pool.Asset, network);
                    notes.Add(string.Format(CultureInfo.InvariantCulture, AddressReadFailedText, ErrorText.Describe(e)));
                    wait = PlanWait.Passes;
                    continue;
                }
                notes.Add(string.Format(CultureInfo.InvariantCulture, NewAddressText, pool.Asset, network));
                continue;
            }
            if (destination is not null)
            {
                switch (StateOf(destination))
                {
                    case DestinationState.Read when confirms:
                        notes.Add(string.Format(CultureInfo.InvariantCulture, WaitsForConfirmText, network, fee));
                        continue;
                    case DestinationState.Suspended:
                        notes.Add(string.Format(CultureInfo.InvariantCulture, SuspendedText, network, destination.SuspendedReason));
                        continue;
                    case DestinationState.Replaced:
                        continue;
                }
                if (busy.Contains(destination.Id))
                {
                    if (wait == PlanWait.Stops)
                        wait = PlanWait.Passes;
                    if (confirms)
                    {
                        notes.Add(string.Format(CultureInfo.InvariantCulture, BusyText, network));
                        continue;
                    }
                    // With no person and no proof in between, one transfer at a time is on its way to an
                    // address: the next waits until the last was seen at the main account, and a dearer
                    // network is not taken in its place.
                    notes.Add(string.Format(CultureInfo.InvariantCulture, WaitsForArrivalText, network));
                    break;
                }
            }

            decimal amount;
            var isProof = confirms && destination is not null && StateOf(destination) == DestinationState.Confirmed;
            if (isProof)
            {
                amount = destination!.ProofAmount ?? 0m;
                var smallest = Math.Max(route.Source.WithdrawMin ?? 0m,
                    (route.Destination.MinDeposit ?? 0m) + (mode == WithdrawFeeMode.OnTop ? 0m : route.Fee));
                if (amount <= 0m || amount < smallest || SweepPlanner.RoundDown(amount, route.Source.WithdrawPrecision ?? 8) != amount)
                {
                    notes.Add(string.Format(CultureInfo.InvariantCulture, ProofTooSmallText, Digits.Plain(amount), pool.Asset, network));
                    continue;
                }
                // A proof is the amount a person confirmed, to the digit: it is not made smaller to fit.
                if (route.Source.WithdrawMax is > 0m and var most && amount > most)
                {
                    notes.Add(string.Format(CultureInfo.InvariantCulture, ProofTooLargeText, Digits.Plain(amount), pool.Asset, network));
                    continue;
                }
                if (pool.Available < amount + route.Fee)
                {
                    notes.Add(string.Format(CultureInfo.InvariantCulture, BelowProofText, Digits.Plain(amount), pool.Asset, network));
                    if (wait == PlanWait.Stops)
                        wait = PlanWait.NeedsMore;
                    continue;
                }
            }
            else
            {
                var policy = new SweepPolicy
                {
                    MinAmount = pool.Asset == SettlementSql.TargetOf(account, settings) ? settings.ForwardMinAmount : 0m,
                    KeepAmount = 0m,
                    MaxFeePercent = settings.ForwardMaxFeePercent
                };
                var decision = SweepPlanner.Plan(policy, pool.Available, [route]);
                if (!decision.ShouldSweep)
                {
                    // One sentence a reason is written at the end, not one a network.
                    if (decision.Refusal is SweepRefusal.None or SweepRefusal.Other)
                        notes.Add(decision.Reason);
                    else
                        overLimit.Add(new RefusedRoute(route, decision.Refusal, policy));
                    if (wait == PlanWait.Stops)
                        wait = PlanWait.NeedsMore;
                    continue;
                }
                amount = decision.Amount;
            }

            if (destination is null)
            {
                // No person confirms addresses here, so only the address of the network that is about to
                // be used is read.
                try
                {
                    destination = await AddDestinationAsync(main, pool.Asset, route, confirms, cancellationToken) ??
                                  await CurrentDestinationAsync(main, pool.Asset, route.Destination.NetworkId, cancellationToken);
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(e, "Pool {PoolId}: the main account's address of {Asset} on {Network} could not be read", pool.Id, pool.Asset, network);
                    notes.Add(string.Format(CultureInfo.InvariantCulture, AddressReadFailedText, ErrorText.Describe(e)));
                    wait = PlanWait.Passes;
                    continue;
                }
                if (destination is null || !MayTake(destination, false, settings))
                {
                    if (wait == PlanWait.Stops)
                        wait = PlanWait.Passes;
                    continue;
                }
            }

            // Only a destination that is about to be used is read again: reads of the main account are few.
            var check = await CheckDestinationAsync(destination, main, confirms, cancellationToken);
            if (check.Refusal is { } replacedNote && destination.ReplacedAt is not null &&
                await CurrentDestinationAsync(main, pool.Asset, route.Destination.NetworkId, cancellationToken) is { } fresh &&
                MayTake(fresh, false, settings))
            {
                // The exchange gave another address and the row was replaced: the transfer takes the new one.
                notes.Add(replacedNote);
                destination = fresh;
                check = await CheckDestinationAsync(destination, main, confirms, cancellationToken);
            }
            if (check.Refusal is { } refused)
            {
                notes.Add(refused);
                if (check.Passes)
                    wait = PlanWait.Passes;
                continue;
            }
            // An address and a memo the sending exchange's API cannot name without doubt take no transfer
            // from this account. It is said on the pool, and no transfer is planned only to be cancelled.
            if (ExchangeRegistry.Find(account.Exchange)?.WithdrawalDestinationProblem?.Invoke(destination.Address, destination.Memo) is { } divided)
            {
                notes.Add(string.Format(CultureInfo.InvariantCulture, NotNamedText, network, divided));
                if (wait == PlanWait.Stops)
                    wait = PlanWait.NeedsMore;
                continue;
            }
            choice = new Choice(route, destination, amount, isProof);
            break;
        }
        notes.AddRange(RefusalNotes(ExchangeRegistry.Find(account.Exchange)?.DisplayName ?? account.Exchange, pool.Asset, pool.Available, overLimit,
            lowestOnly ? shared.Count : 0, settings.SourceOf(SettingCatalog.ForwardMinAmount), settings.SourceOf(SettingCatalog.ForwardMaxFeePercent)));
        if (choice is null)
            return new ForwardPlan(null, string.Join(" ", notes.Distinct()), wait);
        return await InsertAsync(pool, account, main, choice, mode, notes, cancellationToken);
    }

    /// <summary>A network that does not take the pool's amount, with the limit that refused it.</summary>
    internal sealed record RefusedRoute(SweepRoute Route, SweepRefusal Refusal, SweepPolicy Policy);

    /// <summary>
    /// Why no network takes the pool's amount, one sentence a reason and not one a network: of the
    /// networks refused for the same reason, the one that comes closest is named. Where a network fails
    /// for another reason than its fee being the whole pool, the networks whose fee is the whole pool are
    /// not named: they cost more still. <paramref name="lowestFeeOf"/> is how many networks both accounts
    /// have where only the one with the lowest fee was a route, and 0 otherwise: the sentence then says
    /// that the network is the one with the lowest fee, and, where another network might take the amount,
    /// how to allow it. <paramref name="minimumBy"/> and <paramref name="feeShareBy"/> say whose the
    /// smallest transfer and the largest fee share are, so that the sentence names where to change them.
    /// </summary>
    internal static IReadOnlyList<string> RefusalNotes(string exchangeName, string asset, decimal available, IReadOnlyList<RefusedRoute> refused,
        int lowestFeeOf = 0, SettingLayer minimumBy = SettingLayer.Store, SettingLayer feeShareBy = SettingLayer.Store)
    {
        var sentences = new List<string>();
        var others = refused.Any(r => r.Refusal != SweepRefusal.NothingLeft);
        foreach (var kind in refused.GroupBy(r => r.Refusal))
        {
            if (kind.Key == SweepRefusal.NothingLeft && others)
                continue;
            var count = kind.Count();
            var among = lowestFeeOf > 1 ? string.Format(CultureInfo.InvariantCulture, LowestFeeNetworkText, lowestFeeOf)
                : count > 1 ? string.Format(CultureInfo.InvariantCulture, OfNetworksText, count) : "";
            var closest = kind.Key switch
            {
                SweepRefusal.BelowWithdrawMinimum => kind.OrderBy(r => r.Route.Source.WithdrawMin ?? 0m).ThenBy(r => r.Route.Fee).First(),
                SweepRefusal.BelowDepositMinimum => kind.OrderBy(r => r.Route.Destination.MinDeposit ?? 0m).ThenBy(r => r.Route.Fee).First(),
                _ => kind.OrderBy(r => r.Route.Fee).First()
            };
            var route = closest.Route;
            var network = NetworkName(route.Source);
            var fee = Digits.Plain(route.Fee);
            var amount = Digits.Plain(Math.Max(SweepPlanner.RoundDown(available - closest.Policy.KeepAmount - route.Fee, route.Source.WithdrawPrecision ?? 8), 0m));
            sentences.Add(kind.Key switch
            {
                SweepRefusal.NothingLeft => string.Format(CultureInfo.InvariantCulture, NothingLeftText,
                    Digits.Plain(available), asset, fee, network, among),
                SweepRefusal.BelowMinimum => string.Format(CultureInfo.InvariantCulture, BelowOwnMinimumText,
                    amount, asset, Digits.Plain(closest.Policy.MinAmount), SettingCatalog.WhereSet(minimumBy)),
                SweepRefusal.BelowWithdrawMinimum => string.Format(CultureInfo.InvariantCulture, BelowWithdrawMinimumText,
                    exchangeName, asset, Digits.Plain(route.Source.WithdrawMin ?? 0m), network, amount, among),
                SweepRefusal.BelowDepositMinimum => string.Format(CultureInfo.InvariantCulture, BelowDepositMinimumText,
                    Digits.Plain(route.Destination.MinDeposit ?? 0m), asset, network, among),
                _ => string.Format(CultureInfo.InvariantCulture, FeeShareText,
                    fee, asset, network, among.Length > 0 ? among + "," : "", Digits.Plain(closest.Policy.MaxFeePercent), amount,
                    SettingCatalog.WhereSet(feeShareBy))
            });
        }
        // A limit of the network itself, not its fee, may not hold on a dearer network.
        if (lowestFeeOf > 1 && refused.Any(r => r.Refusal is SweepRefusal.BelowWithdrawMinimum or SweepRefusal.BelowDepositMinimum))
            sentences.Add(OnlyLowestFeeText);
        return sentences;
    }

    /// <summary>The current row of the main account's address of an asset on a network, or null.</summary>
    private async Task<SettlementDestinationData?> CurrentDestinationAsync(AccountData main, string asset, string networkId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.SettlementDestinations.AsNoTracking()
            .FirstOrDefaultAsync(d => d.StoreId == main.StoreId && d.MainAccountId == main.Id && d.Asset == asset && d.NetworkId == networkId &&
                                      d.ReplacedAt == null, cancellationToken);
    }

    private async Task<ForwardPlan> InsertAsync(SettlementPoolData pool, AccountData account, AccountData main, Choice choice, WithdrawFeeMode mode,
        List<string> passedOver, CancellationToken cancellationToken)
    {
        var fee = choice.Route.Fee;
        var amount = choice.Amount;
        try
        {
            return await SettlementSql.TransactAsync(dbFactory, async db =>
            {
                await NamedLocks.TakeAsync(db, SettlementPlanner.PlanLock(pool.StoreId), cancellationToken);
                var store = await SettlementSql.StoreSettingsAsync(db, pool.StoreId, share: true, cancellationToken);
                var held = (await db.Accounts.FromSqlRaw(SettlementSql.ShareAccount, account.Id).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();
                if (!store.Settlement.Enabled)
                    return new ForwardPlan(null, SettlementPlanner.SwitchedOffText, PlanWait.Stops);
                if (held is null)
                    return new ForwardPlan(null, SettlementPlanner.AccountGoneText, PlanWait.Stops);
                // The stored settings as they hold for the account as it is stored now.
                var settings = SettlementSql.For(store, held);
                if (WhyNotForwarding(held, settings) is { } notForwarding)
                    return new ForwardPlan(null, $"{SettlementPlanner.KeptText} {notForwarding}", PlanWait.Stops);
                if (settings.MainAccountId != main.Id)
                    return new ForwardPlan(null, null, null);
                var storeScope = SettlementPauseData.StoreScope(pool.StoreId);
                var accountScope = SettlementPauseData.AccountScope(pool.AccountKey);
                if (await db.SettlementPauses.AnyAsync(p => p.LiftedAt == null && (p.Scope == storeScope || p.Scope == accountScope), cancellationToken))
                    return new ForwardPlan(null, SettlementPlanner.PausedText, PlanWait.Stops);

                var current = (await db.SettlementPools.FromSqlRaw(SettlementSql.LockPool, pool.Id).AsNoTracking().ToListAsync(cancellationToken)).Single();
                if (current.Shortfall > 0m)
                    return new ForwardPlan(null, string.Format(CultureInfo.InvariantCulture, SettlementPlanner.ShortfallText,
                        Digits.Plain(current.Shortfall), current.Asset), PlanWait.Stops);
                if (current.Available < amount + fee)
                    return new ForwardPlan(null, null, null);
                var destination = (await db.SettlementDestinations.FromSqlRaw(LockDestination, choice.Destination.Id).ToListAsync(cancellationToken)).Single();
                // The settings are the stored ones: a proof is only planned where a person confirms addresses,
                // and an ordinary transfer only to an address that may take one under them.
                var fits = choice.IsProof
                    ? settings.ConfirmsAddresses && StateOf(destination) == DestinationState.Confirmed
                    : MayTake(destination, false, settings);
                if (!fits || (await BusyAsync(db, [destination.Id], cancellationToken)).Count > 0)
                    return new ForwardPlan(null, null, null);

                if (await db.Database.ExecuteSqlRawAsync(SettlementSql.Reserve, [pool.Id, amount + fee], cancellationToken) != 1)
                    return new ForwardPlan(null, null, null);
                var now = await db.NowAsync(cancellationToken);
                var manual = settings.ForwardApproval == ForwardApproval.Manual;
                var run = new SettlementRunData
                {
                    Id = AccountService.NewId(),
                    StoreId = pool.StoreId,
                    AccountId = held.Id,
                    AccountKey = pool.AccountKey,
                    HoldKey = AccountService.HoldKey(held),
                    Kind = SettlementRunKind.Forward,
                    Asset = pool.Asset,
                    PoolId = pool.Id,
                    Amount = amount,
                    ReservedAmount = amount + fee,
                    State = manual ? SettlementRunState.AwaitingApproval : SettlementRunState.Ready,
                    Reason = "",
                    IsProof = choice.IsProof,
                    DestinationId = destination.Id,
                    ExpectedArrival = mode switch
                    {
                        WithdrawFeeMode.OnTop => amount,
                        WithdrawFeeMode.FromAmount => amount - fee,
                        _ => null
                    },
                    ArrivalState = ArrivalState.None,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.SettlementRuns.Add(run);
                if (choice.IsProof)
                    destination.ProofRunId = run.Id;
                await db.SaveChangesAsync(cancellationToken);
                var network = NetworkName(choice.Route.Source);
                var note = string.Format(CultureInfo.InvariantCulture, choice.IsProof ? ProofPlannedText : PlannedText,
                               Digits.Plain(amount), pool.Asset, network, Digits.Plain(fee)) +
                           (manual ? AwaitsApprovalText : "") +
                           (passedOver.Count > 0 ? " " + string.Join(" ", passedOver.Distinct()) : "");
                await db.SettlementPools.Where(p => p.Id == pool.Id).ExecuteUpdateAsync(set => set
                    .SetProperty(p => p.PlanAfter, (DateTimeOffset?)null)
                    .SetProperty(p => p.PlanNote, note), cancellationToken);
                logger.LogInformation("Store {StoreId}: run {RunId} sends {Amount} {Asset} from account {AccountKey} to the main account over {Network}, fee {Fee}{Proof}{Manual}",
                    pool.StoreId, run.Id, amount, pool.Asset, pool.AccountKey, network, fee, choice.IsProof ? " (proof)" : "", manual ? ", waiting for approval" : "");
                return new ForwardPlan(run.Id, null, null);
            }, cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return new ForwardPlan(null, null, null);
        }
    }

    // ---- Sending ----------------------------------------------------------------------------------

    /// <summary>Why a <c>Ready</c> transfer is cancelled before its withdrawal is made: the account, the main account, its destination.</summary>
    internal async Task<string?> WhyNotStartingAsync(SettlementRunData run, AccountData account, SettlementSettings settings, CancellationToken cancellationToken)
    {
        if (WhyNotForwarding(account, settings) is { } why)
            return why;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var (main, notMain) = await MainAccountAsync(db, account, settings, cancellationToken);
        if (main is null)
            return notMain;
        var destination = await db.SettlementDestinations.AsNoTracking().FirstOrDefaultAsync(d => d.Id == run.DestinationId, cancellationToken);
        if (destination is null || destination.MainAccountId != main.Id)
            return MainChangedText;
        return WhyNotTaking(destination, run, settings);
    }

    /// <summary>The withdrawal step of a transfer, made from its destination and the sending account's network.</summary>
    internal async Task<(SettlementStepData? Draft, string? Why)> WithdrawalAsync(SettlementRunData run, AccountData account, CancellationToken cancellationToken)
    {
        SettlementDestinationData? destination;
        IReadOnlyList<AssetNetwork> catalogue;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            destination = await db.SettlementDestinations.AsNoTracking().FirstOrDefaultAsync(d => d.Id == run.DestinationId, cancellationToken);
            if (destination is null)
                return (null, DestinationGoneText);
            catalogue = await catalogues.OfAsync(db, account.Id, cancellationToken);
        }
        var network = catalogue
            .FirstOrDefault(n => string.Equals(n.Asset, run.Asset, StringComparison.OrdinalIgnoreCase) && n.NetworkId == destination.NetworkId);
        if (network is not { WithdrawEnabled: true })
            return (null, string.Format(CultureInfo.InvariantCulture, NoNetworkText, run.Asset, destination.NetworkId));
        // An address and a memo the exchange's API cannot name without doubt are not sent to.
        if (ExchangeRegistry.Find(account.Exchange)?.WithdrawalDestinationProblem?.Invoke(destination.Address, destination.Memo) is { } problem)
            return (null, problem);
        return (new SettlementStepData
        {
            Seq = 1,
            Kind = SettlementStepKind.Withdraw,
            Asset = run.Asset,
            Amount = run.Amount,
            FromWallet = WalletKind.Funding,
            Chain = network.Chain,
            NetworkId = destination.NetworkId,
            Address = destination.Address,
            Memo = destination.Memo,
            PlannedFee = run.ReservedAmount - run.Amount
        }, null);
    }

    /// <summary>
    /// The checks just before a withdrawal to the main account is sent: one key never serving both roles, the address not one a receiving account was given, the
    /// main account still the store's, the same destination neither suspended nor replaced and read within
    /// the hour, and the network still taking withdrawals for no more than the fee that was planned. A
    /// refusal cancels the step; a read that fails throws, and the step is tried again in a minute.
    /// </summary>
    internal Func<SettlementStepData, CancellationToken, Task<SendCheckResult>> SendCheck(SettlementRunData run) =>
        async (step, cancellationToken) =>
        {
            AccountData? account;
            SettlementSettings settings;
            SettlementDestinationData? destination;
            AccountData? main;
            string? notMain;
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            {
                settings = await SettlementSql.SettingsAsync(db, run, share: false, cancellationToken);
                account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == run.AccountId, cancellationToken);
                if (account is null)
                    return new SendCheckResult(SettlementPlanner.AccountGoneText, null);
                if (WhyNotForwarding(account, settings) is { } why)
                    return new SendCheckResult(why, null);
                (main, notMain) = await MainAccountAsync(db, account, settings, cancellationToken);
                destination = await db.SettlementDestinations.AsNoTracking().FirstOrDefaultAsync(d => d.Id == run.DestinationId, cancellationToken);
            }
            if (main is null)
                return new SendCheckResult(notMain, null);
            if (destination is null || destination.MainAccountId != main.Id)
                return new SendCheckResult(MainChangedText, null);
            if (WhyNotTaking(destination, run, settings) is { } notTaking)
                return new SendCheckResult(notTaking, null);
            if (step.Address is null || !SameAddress(step.Address, step.Memo, destination.Address, destination.Memo) || step.NetworkId != destination.NetworkId)
                return new SendCheckResult(DestinationChangedText, null);
            var checkedDestination = await CheckDestinationAsync(destination, main, settings.ConfirmsAddresses, cancellationToken);
            if (checkedDestination.Refusal is { } refused)
            {
                // A read that failed is tried again; a destination that was just replaced ends this
                // transfer, and the pool is planned again for the new address.
                if (checkedDestination.Passes && destination.ReplacedAt is null)
                    throw new InvalidOperationException(refused);
                return new SendCheckResult(refused, null);
            }

            if (account.CatalogueAt is not { } readAt || DateTimeOffset.UtcNow - readAt > CatalogueServes)
            {
                if (await catalogueReader.ReadInBackgroundAsync(account.Id, cancellationToken) is { } failed)
                    throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture, CatalogueFailedText, failed));
            }
            var network = (await catalogues.OfAsync(account.Id, cancellationToken))
                .FirstOrDefault(n => string.Equals(n.Asset, step.Asset, StringComparison.OrdinalIgnoreCase) && n.NetworkId == step.NetworkId);
            if (network is not { WithdrawEnabled: true, WithdrawFee: >= 0m })
                return new SendCheckResult(string.Format(CultureInfo.InvariantCulture, NoNetworkText, step.Asset, step.NetworkId), null);
            if (network.WithdrawFee > (step.PlannedFee ?? 0m))
                return new SendCheckResult(string.Format(CultureInfo.InvariantCulture, FeeRoseText, step.NetworkId,
                    Digits.Plain(network.WithdrawFee.Value), Digits.Plain(step.PlannedFee ?? 0m)), null);
            return new SendCheckResult(null, null);
        };

    /// <summary>A transfer that ended without a withdrawal leaves its destination's proof open for the next one.</summary>
    internal static Task ClearProofAsync(ExchangePayDbContext db, SettlementRunData run, CancellationToken cancellationToken) =>
        db.SettlementDestinations.Where(d => d.Id == run.DestinationId && d.ProofRunId == run.Id && d.ProvenAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.ProofRunId, (string?)null), cancellationToken);

    /// <summary>
    /// Whether the stored network of a transfer still fits it, for its approval: the network
    /// takes withdrawals for no more than the fee that was planned, and the destination may take it.
    /// </summary>
    internal static async Task<string?> WhyNotApprovedAsync(ExchangePayDbContext db, SettlementRunData run, CancellationToken cancellationToken)
    {
        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == run.AccountId, cancellationToken);
        if (account is null)
            return SettlementPlanner.AccountGoneText;
        var settings = await SettlementSql.SettingsAsync(db, run, share: false, cancellationToken);
        if (WhyNotForwarding(account, settings) is { } why)
            return why;
        var destination = await db.SettlementDestinations.AsNoTracking().FirstOrDefaultAsync(d => d.Id == run.DestinationId, cancellationToken);
        if (destination is null || destination.MainAccountId != settings.MainAccountId)
            return MainChangedText;
        if (WhyNotTaking(destination, run, settings) is { } notTaking)
            return notTaking;
        var network = (await AccountCatalogues.ReadAsync(db, account.Id, cancellationToken))
            .FirstOrDefault(n => string.Equals(n.Asset, run.Asset, StringComparison.OrdinalIgnoreCase) && n.NetworkId == destination.NetworkId);
        var planned = run.ReservedAmount - run.Amount;
        if (network is not { WithdrawEnabled: true, WithdrawFee: >= 0m })
            return string.Format(CultureInfo.InvariantCulture, NoNetworkText, run.Asset, destination.NetworkId);
        if (network.WithdrawFee > planned)
            return string.Format(CultureInfo.InvariantCulture, FeeRoseText, destination.NetworkId,
                Digits.Plain(network.WithdrawFee.Value), Digits.Plain(planned));
        return null;
    }
}

/// <summary>The states of a destination.</summary>
public enum DestinationState
{
    /// <summary>Read from the main account. Where a person confirms addresses, nothing is sent until one did.</summary>
    Read,
    /// <summary>Confirmed by a person. Where a person confirms addresses, only the proof amount is sent.</summary>
    Confirmed,
    /// <summary>A transfer arrived; ordinary transfers are sent.</summary>
    Proven,
    /// <summary>Something did not fit; nothing is sent.</summary>
    Suspended,
    /// <summary>Another row took its place; nothing is sent.</summary>
    Replaced
}
