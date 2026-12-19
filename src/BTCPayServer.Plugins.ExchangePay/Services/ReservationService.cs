using System.Data;
using System.Linq.Expressions;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Reservations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>What an invoice asks for when the payer picks a network.</summary>
public sealed record ReserveRequest
{
    public required string StoreId { get; init; }
    public required string InvoiceId { get; init; }
    public required string PaymentMethodId { get; init; }
    /// <summary>Canonical asset code.</summary>
    public required string Asset { get; init; }
    /// <summary>Canonical network id.</summary>
    public required string NetworkId { get; init; }
    public required DateTimeOffset InvoiceExpiresAt { get; init; }
    /// <summary>End of BTCPay's monitoring time for the invoice: late payments count until then.</summary>
    public required DateTimeOffset MonitoringUntil { get; init; }
    /// <summary>The store's underpaid tolerance in percent.</summary>
    public decimal TolerancePercent { get; init; }
    /// <summary>The asset's configuration in the store. Null allows every network.</summary>
    public ExchangePayAssetConfig? Config { get; init; }
    /// <summary>Exact-amount mode: what the payer would be asked to send for slot 0, 1, 2...</summary>
    public Func<int, decimal>? AmountForSlot { get; init; }
    /// <summary>
    /// True when the plugin itself replaces a claim (exact-amount mode after a partial payment). Such a
    /// request always takes a new claim and is not counted against the invoice's limit.
    /// </summary>
    public bool Renewal { get; init; }
}

public enum ReserveOutcome
{
    /// <summary>A new claim was taken.</summary>
    Reserved,
    /// <summary>The invoice already had a reservation for this network; it is returned unchanged.</summary>
    Existing,
    /// <summary>The invoice's claim already covered the account; only the network shown changed.</summary>
    Switched,
    /// <summary>No account of the store takes this asset on this network (any more).</summary>
    NetworkUnavailable,
    /// <summary>Every account that could take the payment is held by another invoice, or failed.</summary>
    Busy,
    /// <summary>The invoice has used up its reservations.</summary>
    LimitReached,
    /// <summary>A payment already arrived on the invoice's current claim; the network can't change any more.</summary>
    PaymentReceived,
    /// <summary>The store's mode needs an amount and the invoice has none.</summary>
    AmountRequired
}

public sealed record ReserveResult(ReserveOutcome Outcome, ReservationData? Reservation, AccountData? Account, AssetNetwork? Network)
{
    public bool Ok => Reservation is not null;

    /// <summary>What to tell the payer when there is no reservation.</summary>
    public PayerText ForPayer(string asset) => Outcome switch
    {
        ReserveOutcome.NetworkUnavailable => new("This network is not available for {0} right now. Please pick another network.", asset),
        ReserveOutcome.Busy => new("All accounts are busy for {0} right now. Please try again in a moment or pick another asset.", asset),
        ReserveOutcome.LimitReached => new("This invoice can't take another asset or network any more. Please pay to an address it already showed, or ask the merchant for a new invoice."),
        ReserveOutcome.PaymentReceived => new("A payment was already received for this invoice, so the network can't be changed any more."),
        ReserveOutcome.AmountRequired => new("{0} can't be used for an invoice without a fixed amount.", asset),
        _ => new("")
    };

    /// <summary>The same in English, for a log.</summary>
    public string PayerMessage(string asset) => ForPayer(asset).ToString();
}

/// <summary>
/// A sentence for the payer: its English words with the places for what changes from case to case. Kept in
/// two parts so that who shows it to the payer can hand the words to BTCPay Server's translations first;
/// a translation is found by the words, not by the finished sentence.
/// </summary>
public sealed record PayerText(string Template, params object[] Arguments)
{
    /// <summary>The sentence in English.</summary>
    public override string ToString() =>
        Arguments.Length == 0 ? Template : string.Format(System.Globalization.CultureInfo.InvariantCulture, Template, Arguments);
}

/// <summary>
/// Where a page of the reservations that are due ended: the planned release time of its last reservation,
/// and its id for those that are due at the same moment.
/// </summary>
public readonly record struct DuePosition(DateTimeOffset ReleaseAt, string Id);

/// <summary>
/// Sets an exchange account aside for an invoice and gives it back. The claim is global: the same exchange
/// account connected to two stores is never reserved twice.
/// </summary>
public sealed class ReservationService(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    AccountService accounts,
    AccountCatalogues catalogues,
    AccountMarks marks,
    StoreSettingsService storeSettings,
    AddressCacheService addresses,
    IAccountHistoryReader reader,
    TimeProvider time,
    ILogger<ReservationService> logger)
{
    /// <summary>A history read this recent makes a baseline read unnecessary.</summary>
    public static readonly TimeSpan BaselineFreshness = TimeSpan.FromSeconds(60);
    /// <summary>How far back the baseline read looks.</summary>
    public static readonly TimeSpan BaselineWindow = TimeSpan.FromMinutes(30);

    private const int MaxClaimAttempts = 4;

    private readonly KeyedLock _invoiceLocks = new();

    private sealed record Offer(AccountData Account, AssetNetwork Network);

    // ---- Reserving ---------------------------------------------------------------------------

    public async Task<ReserveResult> ReserveAsync(ReserveRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var asset = request.Asset.ToUpperInvariant();
        var settings = await storeSettings.GetAsync(request.StoreId, cancellationToken);
        if (settings.Mode == MatchMode.ExactAmount && request.AmountForSlot is null)
            return new ReserveResult(ReserveOutcome.AmountRequired, null, null, null);
        if (request.Config is { } config && !config.Allows(request.NetworkId))
            return new ReserveResult(ReserveOutcome.NetworkUnavailable, null, null, null);

        var offers = (await accounts.GetReceivingAccountsAsync(request.StoreId, cancellationToken))
            .Select(a => (a.Account, Network: NetworkOptions.Find(a.Catalogue, asset, request.NetworkId)))
            .Where(x => x.Network is not null)
            .Select(x => new Offer(x.Account, x.Network!))
            .ToList();

        // Requests for one invoice are handled one after the other: the endpoint is public and cheap to hammer.
        using var invoiceLock = await _invoiceLocks.AcquireAsync(request.InvoiceId, cancellationToken);

        if (!request.Renewal)
        {
            if (await FindExistingAsync(request, cancellationToken) is { } existing)
                return existing;
            if (await HasPaymentOnOpenClaimAsync(request, cancellationToken))
                return new ReserveResult(ReserveOutcome.PaymentReceived, null, null, null);
            if (await TrySwitchNetworkAsync(request, asset, offers, cancellationToken) is { } switched)
                return switched;
        }
        if (offers.Count == 0)
            return new ReserveResult(ReserveOutcome.NetworkUnavailable, null, null, null);

        var remaining = offers.ToList();
        var lastUsed = await LastUsedAsync(asset, remaining.Select(o => o.Account.AccountKey).Distinct().ToArray(), cancellationToken);
        var refused = 0;
        while (remaining.Count > 0)
        {
            ClaimAttempt claim;
            try
            {
                claim = await TryClaimAsync(request, asset, settings, remaining, lastUsed, cancellationToken);
            }
            catch (DbUpdateException ex) when (IsClaimTaken(ex))
            {
                // The database refused our claim: between our look and our insert someone took the same
                // one, or one that overlaps it. Nothing was written. Look again, with that claim in view.
                if (++refused <= MaxClaimAttempts)
                    continue;
                logger.LogWarning("Invoice {InvoiceId}: the database refused a claim for {Asset} on {Network} {Count} times in a row; the payer is asked to try again",
                    request.InvoiceId, asset, request.NetworkId, refused);
                return new ReserveResult(ReserveOutcome.Busy, null, null, null);
            }
            if (claim.Row is null)
                return new ReserveResult(claim.Outcome, claim.Existing, claim.Existing is null ? null : await accounts.FindAsync(claim.Existing.AccountId, cancellationToken), null);

            var offer = remaining.First(o => o.Account.Id == claim.Row.AccountId);
            try
            {
                var ready = await CompleteAsync(claim.Row, offer, cancellationToken);
                logger.LogInformation("Invoice {InvoiceId}: reserved {Asset} on {Network} at account {AccountId} ({Mode}, slot {Slot})",
                    request.InvoiceId, asset, request.NetworkId, offer.Account.Id, ready.Mode, ready.AmountSlot);
                return new ReserveResult(ReserveOutcome.Reserved, ready, offer.Account, offer.Network);
            }
            catch (Exception ex)
            {
                // The claim goes back, so the account is free for whoever can use it.
                await GiveBackAsync(claim.Row.Id);
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    throw;
                // The history reader notes its own errors on the account; a failed address request is noted here.
                if (ex is ExchangeApiException or HttpRequestException or NotSupportedException)
                    await NoteAccountErrorAsync(offer.Account, ex);
                logger.LogWarning("Invoice {InvoiceId}: account {AccountId} could not be used for {Asset} on {Network}: {Error}",
                    request.InvoiceId, offer.Account.Id, asset, request.NetworkId, ErrorText.Describe(ex));
                remaining.Remove(offer);
            }
        }
        return new ReserveResult(ReserveOutcome.Busy, null, null, null);
    }

    /// <summary>The reservation the invoice already has for this network, if any: asking twice changes nothing.</summary>
    private async Task<ReserveResult?> FindExistingAsync(ReserveRequest request, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.Reservations.AsNoTracking()
            .Where(r => r.InvoiceId == request.InvoiceId && r.PaymentMethodId == request.PaymentMethodId &&
                        r.NetworkId == request.NetworkId && r.Active && r.Address != null)
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (existing is null)
            return null;
        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == existing.AccountId, cancellationToken);
        var network = account is null
            ? null
            : NetworkOptions.Find(await catalogues.OfAsync(db, account.Id, cancellationToken), existing.Asset, existing.NetworkId);
        return new ReserveResult(ReserveOutcome.Existing, existing, account, network);
    }

    /// <summary>True when a deposit was already credited to one of the invoice's open claims for this asset.</summary>
    private async Task<bool> HasPaymentOnOpenClaimAsync(ReserveRequest request, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var mine = db.Reservations
            .Where(r => r.InvoiceId == request.InvoiceId && r.PaymentMethodId == request.PaymentMethodId && r.Active)
            .Select(r => r.Id);
        return await db.Deposits.AnyAsync(d => d.ReservationId != null && mine.Contains(d.ReservationId), cancellationToken);
    }

    /// <summary>
    /// Under the default lock a claim covers every network of its account. When that account offers the
    /// network asked for, the reservation stays and only the address shown changes.
    /// </summary>
    private async Task<ReserveResult?> TrySwitchNetworkAsync(ReserveRequest request, string asset, List<Offer> offers, CancellationToken cancellationToken)
    {
        List<ReservationData> mine;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            mine = await db.Reservations.AsNoTracking()
                .Where(r => r.InvoiceId == request.InvoiceId && r.PaymentMethodId == request.PaymentMethodId &&
                            r.Active && r.Address != null && r.ClaimNetworkId == null)
                .OrderByDescending(r => r.CreatedAt)
                .ToListAsync(cancellationToken);
        }
        foreach (var reservation in mine)
        {
            var offer = offers.FirstOrDefault(o => o.Account.Id == reservation.AccountId);
            if (offer is null)
                continue;
            DepositAddress address;
            try
            {
                address = await addresses.GetAsync(offer.Account, asset, offer.Network.Chain, request.NetworkId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await NoteAccountErrorAsync(offer.Account, ex);
                logger.LogWarning("Invoice {InvoiceId}: account {AccountId} gave no {Asset} address on {Network}: {Error}",
                    request.InvoiceId, offer.Account.Id, asset, request.NetworkId, ErrorText.Describe(ex));
                continue;
            }
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var updated = await db.Reservations.Where(r => r.Id == reservation.Id && r.Active).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.NetworkId, request.NetworkId)
                .SetProperty(r => r.Chain, offer.Network.Chain)
                .SetProperty(r => r.Address, address.Address)
                .SetProperty(r => r.Memo, address.Memo), cancellationToken);
            if (updated == 0)
                continue;
            var row = await db.Reservations.AsNoTracking().FirstAsync(r => r.Id == reservation.Id, cancellationToken);
            logger.LogInformation("Invoice {InvoiceId}: {Asset} now shown on {Network}, same claim on account {AccountId}",
                request.InvoiceId, asset, request.NetworkId, offer.Account.Id);
            return new ReserveResult(ReserveOutcome.Switched, row, offer.Account, offer.Network);
        }
        return null;
    }

    private sealed record ClaimAttempt(ReserveOutcome Outcome, ReservationData? Row, ReservationData? Existing);

    /// <summary>
    /// One database transaction: lock the invoice and every bucket a candidate would claim in, look at the
    /// claims that are held, let the allocator choose, insert the reservation. The row has no address yet,
    /// which keeps deposits from being attributed to it until it is complete.
    /// <para>
    /// The locks are the database's own (advisory locks that end with the transaction), so they hold between
    /// server processes too. Behind them stands the database's refusal of every active claim that overlaps
    /// another (<see cref="IsClaimTaken"/>): if anything ever gets past the locks, the insert fails and
    /// nothing is shown to a payer.
    /// </para>
    /// </summary>
    private async Task<ClaimAttempt> TryClaimAsync(ReserveRequest request, string asset, ExchangePayStoreSettings settings,
        List<Offer> offers, IReadOnlyDictionary<string, DateTimeOffset> lastUsed, CancellationToken cancellationToken)
    {
        // What holds for each account: the store's values, or the ones its exchange or the account itself has.
        var own = offers.ToDictionary(o => o.Account.Id, o => settings.EffectiveFor(o.Account.Exchange, o.Account.Id), StringComparer.Ordinal);
        var candidates = offers.Select(o => new SlotCandidate
        {
            AccountKey = o.Account.AccountKey,
            AccountRef = o.Account.Id,
            NetworkScopeAllowed = ExchangeClientProvider.GetDescriptor(o.Account).NetworkKnownForEveryDeposit,
            Scope = own[o.Account.Id].LockScope,
            MaxAmountSlots = own[o.Account.Id].MaxAmountSlots,
            Priority = o.Account.Priority,
            LastUsed = lastUsed.TryGetValue(o.Account.AccountKey, out var used) ? used : null
        }).ToArray();
        var buckets = candidates.Select(c => $"{c.AccountKey}|{asset}").Distinct(StringComparer.Ordinal)
            .OrderBy(b => b, StringComparer.Ordinal).ToArray();

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // The connection retries on its own, so a transaction has to be one unit it can run again.
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            // Read committed, said out loud: after waiting for a lock, the next statement has to see what
            // the previous holder wrote. At a stricter level it would look at the claims as they were when
            // the transaction began. The level is named here so that neither the database server's default
            // nor the driver's decides it.
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await NamedLocks.TakeAsync(db, "invoice|" + request.InvoiceId, cancellationToken);

            var mine = await db.Reservations.AsNoTracking()
                .Where(r => r.InvoiceId == request.InvoiceId)
                .ToListAsync(cancellationToken);
            if (!request.Renewal)
            {
                // Another server process may have served the same request since we looked.
                var same = mine.Where(r => r.Active && r.PaymentMethodId == request.PaymentMethodId && r.NetworkId == request.NetworkId)
                    .OrderByDescending(r => r.CreatedAt).FirstOrDefault();
                if (same is not null)
                    return same.Address is null
                        ? new ClaimAttempt(ReserveOutcome.Busy, null, null)
                        : new ClaimAttempt(ReserveOutcome.Existing, null, same);
                // The limit is on what the invoice holds. A claim that was given back keeps no account busy,
                // so it is not counted: otherwise an invoice that was paid in part, whose claim the plugin
                // itself replaced, could be refused an address while it holds less than the limit.
                if (mine.Count(r => r.Active) >= settings.MaxReservationsPerInvoice)
                    return new ClaimAttempt(ReserveOutcome.LimitReached, null, null);
            }

            // Always in the same order, so two requests can never wait for each other.
            foreach (var bucket in buckets)
                await NamedLocks.TakeAsync(db, "bucket|" + bucket, cancellationToken);
            var active = await db.Reservations.AsNoTracking()
                .Where(r => r.Active && buckets.Contains(r.BucketKey))
                .ToListAsync(cancellationToken);
            var claims = active.Select(r => r.ToClaim()).ToArray();

            var choice = settings.Mode == MatchMode.ExactAmount
                ? SlotAllocator.PickExact(candidates, asset, request.NetworkId, settings.LockScope, claims, settings.SlotOrder,
                    request.AmountForSlot!, settings.MaxAmountSlots)
                : SlotAllocator.PickReserved(candidates, asset, request.NetworkId, settings.LockScope, claims, settings.SlotOrder);
            if (choice is null)
            {
                // Written down because nothing else shows it: the payer reads a sentence and leaves, and
                // the store's owner otherwise never learns that a sale found no free account.
                logger.LogWarning("Invoice {InvoiceId}: no account is free for {Asset} on {Network}: {Accounts} account(s) offer it and {Held} claim(s) of other invoices hold them; the payer is asked to try again",
                    request.InvoiceId, asset, request.NetworkId, candidates.Length, claims.Length);
                return new ClaimAttempt(ReserveOutcome.Busy, null, null);
            }

            var offer = offers.First(o => o.Account.Id == choice.Candidate.AccountRef);
            var now = time.GetUtcNow();
            var expires = request.InvoiceExpiresAt.ToUniversalTime();
            var releaseAt = expires + own[offer.Account.Id].ReleaseGrace;
            var row = new ReservationData
            {
                Id = AccountService.NewId(),
                StoreId = request.StoreId,
                InvoiceId = request.InvoiceId,
                PaymentMethodId = request.PaymentMethodId,
                AccountId = offer.Account.Id,
                AccountKey = offer.Account.AccountKey,
                Asset = asset,
                NetworkId = request.NetworkId,
                Chain = offer.Network.Chain,
                Mode = settings.Mode,
                Scope = SlotAllocator.EffectiveScope(choice.Candidate, settings.LockScope),
                ClaimNetworkId = choice.Claim.NetworkId,
                ClaimAmount = choice.Claim.Amount,
                BucketKey = choice.Claim.BucketKey,
                LockKey = choice.Claim.LockKey,
                Active = true,
                AmountSlot = choice.AmountSlot,
                ExpectedAmount = choice.Claim.Amount,
                TolerancePercent = Math.Clamp(request.TolerancePercent, 0m, 100m),
                // Provisional: the real start is stamped when the reservation is complete.
                From = now,
                ReleaseAt = releaseAt > now ? releaseAt : now,
                LateUntil = request.MonitoringUntil.ToUniversalTime(),
                CreatedAt = now
            };
            db.Reservations.Add(row);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new ClaimAttempt(ReserveOutcome.Reserved, row, null);
        });
    }

    /// <summary>
    /// Gets the address, makes sure the account's history is known up to now, and only then lets the
    /// reservation start. Throws when the exchange fails; the caller gives the claim back.
    /// </summary>
    private async Task<ReservationData> CompleteAsync(ReservationData row, Offer offer, CancellationToken cancellationToken)
    {
        var address = await addresses.GetAsync(offer.Account, row.Asset, offer.Network.Chain, row.NetworkId, cancellationToken);

        // Baseline: whatever is already on its way to this address belongs to someone else. It has to be on
        // record as seen before this reservation starts, or it would be taken for this invoice's payment.
        var now = time.GetUtcNow();
        var lastRead = reader.LastRead(row.AccountKey, row.Asset);
        if (lastRead is null || now - lastRead.Value > BaselineFreshness || lastRead.Value > now)
        {
            var read = await reader.ReadAsync(new HistoryRead(row.AccountKey, now - BaselineWindow, now, [row.Asset]), cancellationToken);
            lastRead = read.SeenAt;
        }

        // The start is strictly after the last read, in the precision the database keeps.
        var from = time.GetUtcNow();
        var earliest = lastRead.Value.AddMilliseconds(1);
        if (from < earliest)
            from = earliest;

        // One connection at a time: many invoices can be at this point together, and none of them may wait
        // for a second connection while it holds a first.
        ReservationData ready;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var updated = await db.Reservations.Where(r => r.Id == row.Id && r.Active).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Address, address.Address)
                .SetProperty(r => r.Memo, address.Memo)
                .SetProperty(r => r.From, from), cancellationToken);
            if (updated == 0)
                throw new InvalidOperationException("The reservation was released before it was complete.");
            ready = await db.Reservations.AsNoTracking().FirstAsync(r => r.Id == row.Id, cancellationToken);
        }
        // From here on the reservation is complete; nothing below may make the caller give it back.
        try
        {
            await marks.MarkUsedAsync(offer.Account.Id, from, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Only the "last used" note on the account, which the account order does not depend on.
            logger.LogWarning(ex, "Account {AccountId}: its last use could not be noted", offer.Account.Id);
        }
        return ready;
    }

    /// <summary>Removes a reservation that never became complete. Nothing was shown to a payer for it.</summary>
    private async Task GiveBackAsync(string reservationId)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            await db.Reservations.Where(r => r.Id == reservationId && r.Address == null).ExecuteDeleteAsync();
        }
        catch (Exception ex)
        {
            // The row has no address, so nothing is attributed to it; the releaser removes it when it is due.
            logger.LogError(ex, "Reservation {ReservationId} could not be given back", reservationId);
        }
    }

    private async Task NoteAccountErrorAsync(AccountData account, Exception ex)
    {
        try
        {
            await marks.MarkErrorAsync(account.Id, ErrorText.Describe(ex),
                ex is ExchangeApiException { IsAuthenticationError: true }, CancellationToken.None);
        }
        catch (Exception markError)
        {
            logger.LogWarning(markError, "Account {AccountId}: an error could not be noted", account.Id);
        }
    }

    /// <summary>When each account last took a reservation for the asset, in any store.</summary>
    private async Task<Dictionary<string, DateTimeOffset>> LastUsedAsync(string asset, string[] accountKeys, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var last = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        // One question per account, on purpose: the newest reservation of one account for one asset is
        // the end of an index, while the newest of several accounts in one statement makes the database
        // go through every reservation those accounts ever had. This runs for every invoice.
        foreach (var key in accountKeys)
        {
            var used = await db.Reservations.AsNoTracking()
                .Where(r => r.AccountKey == key && r.Asset == asset && r.Address != null)
                .MaxAsync(r => (DateTimeOffset?)r.CreatedAt, cancellationToken);
            if (used is { } at)
                last[key] = at;
        }
        return last;
    }

    /// <summary>
    /// True when the database itself refused a reservation because an active one already holds the same
    /// claim (the unique index) or one that overlaps it (the exclusion constraint).
    /// </summary>
    private static bool IsClaimTaken(DbUpdateException ex) =>
        ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: ExchangePayDbContext.ClaimIndex
        } or PostgresException
        {
            SqlState: PostgresErrorCodes.ExclusionViolation, ConstraintName: ExchangePayDbContext.ClaimExclusion
        };

    // ---- Releasing ---------------------------------------------------------------------------

    /// <summary>The invoice was paid in full: its claims are given back after the cooldown.</summary>
    public async Task<int> OnInvoicePaidAsync(string invoiceId, CancellationToken cancellationToken = default) =>
        await PlanReleaseAsync(invoiceId, s => s.PaidCooldown, cancellationToken);

    /// <summary>The invoice expired or was marked invalid: its claims are given back after the grace time.</summary>
    public async Task<int> OnInvoiceEndedAsync(string invoiceId, CancellationToken cancellationToken = default) =>
        await PlanReleaseAsync(invoiceId, s => s.ReleaseGrace, cancellationToken);

    private async Task<int> PlanReleaseAsync(string invoiceId, Func<ExchangePayStoreSettings, TimeSpan> delay, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // By account: the wait can be the store's, the one of the account's exchange or the account's own.
        var held = await db.Reservations.Where(r => r.InvoiceId == invoiceId && r.Active)
            .Select(r => new { r.StoreId, r.AccountId, r.AccountKey }).Distinct().ToListAsync(cancellationToken);
        var changed = 0;
        foreach (var claim in held)
        {
            var settings = await storeSettings.GetForAccountAsync(claim.StoreId, AccountService.ExchangeOfKey(claim.AccountKey), claim.AccountId, cancellationToken);
            var releaseAt = time.GetUtcNow() + delay(settings);
            // Only ever earlier: a second event must not keep an account away from other invoices for longer.
            changed += await db.Reservations
                .Where(r => r.InvoiceId == invoiceId && r.StoreId == claim.StoreId && r.AccountId == claim.AccountId && r.Active && r.ReleaseAt > releaseAt)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ReleaseAt, releaseAt), cancellationToken);
        }
        return changed;
    }

    /// <summary>
    /// The reservations whose planned release time has passed, the one that is due for longest first, a
    /// page at a time: after a server was down for long a great many are due at once, and nobody holds
    /// all of them.
    /// </summary>
    /// <param name="after">Where the page before ended; null for the first page.</param>
    /// <param name="take">How many reservations a page holds at most.</param>
    public async Task<IReadOnlyList<ReservationData>> GetDueAsync(DuePosition? after, int take, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var due = db.Reservations.AsNoTracking().Where(r => r.Active && r.ReleaseAt <= now);
        if (after is { } last)
        {
            // The first condition says nothing that the second does not. It is there for the database: with
            // it the index over the release times is entered at the page's place and not read from its start.
            due = due.Where(r => r.ReleaseAt >= last.ReleaseAt &&
                                 (r.ReleaseAt > last.ReleaseAt || string.Compare(r.Id, last.Id) > 0));
        }
        return await due.OrderBy(r => r.ReleaseAt).ThenBy(r => r.Id).Take(take).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Gives a claim back now. The reservation stays on record: a deposit that still arrives is credited
    /// to its invoice by the late rule until <see cref="ReservationData.LateUntil"/>.
    /// </summary>
    public Task<bool> ReleaseAsync(string reservationId, CancellationToken cancellationToken = default) =>
        GiveBackAsync(r => r.Id == reservationId && r.Active, time.GetUtcNow(), cancellationToken);

    /// <summary>
    /// Gives back a claim whose invoice could not be asked about, when no late payment counts for that
    /// invoice any more. That was decided from the claim as it was read at the start of a run and without
    /// an answer about the invoice, so it only holds while the claim is still what was read: due, and with
    /// its late time over. Another process of the server that was answered may have moved both in the
    /// meantime (see <see cref="PostponeAsync"/>); then its answer stands and nothing is given back.
    /// </summary>
    public Task<bool> ReleaseUnreadAsync(string reservationId, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        return GiveBackAsync(r => r.Id == reservationId && r.Active && r.ReleaseAt <= now && r.LateUntil < now, now, cancellationToken);
    }

    private async Task<bool> GiveBackAsync(Expression<Func<ReservationData, bool>> which, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // A reservation that never got an address was never shown to anyone: it is simply removed.
        if (await db.Reservations.Where(which).Where(r => r.Address == null).ExecuteDeleteAsync(cancellationToken) > 0)
            return true;
        return await db.Reservations.Where(which).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Active, false)
            .SetProperty(r => r.ReleasedAt, now), cancellationToken) > 0;
    }

    /// <summary>
    /// Moves the planned release, for an invoice whose expiry was moved. BTCPay Server moves the end of its
    /// monitoring time together with the expiry, so the claim's late time is moved in the same step:
    /// <paramref name="lateUntil"/> is the end of the monitoring time as BTCPay Server gives it now. Left
    /// as it was when the reservation was made, it would end the late rule, the exchange read and the wait
    /// for an invoice that cannot be read while BTCPay Server still watches the invoice.
    /// </summary>
    public async Task PostponeAsync(string reservationId, DateTimeOffset releaseAt, DateTimeOffset lateUntil, CancellationToken cancellationToken = default)
    {
        releaseAt = releaseAt.ToUniversalTime();
        lateUntil = lateUntil.ToUniversalTime();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Reservations.Where(r => r.Id == reservationId && r.Active)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.ReleaseAt, releaseAt)
                .SetProperty(r => r.LateUntil, lateUntil), cancellationToken);
    }

    // ---- Queries -----------------------------------------------------------------------------

    public async Task<ReservationData?> GetAsync(string reservationId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Reservations.AsNoTracking().FirstOrDefaultAsync(r => r.Id == reservationId, cancellationToken);
    }

    /// <summary>The claims a store's invoices hold right now, oldest first.</summary>
    public async Task<IReadOnlyList<ReservationData>> ListActiveAsync(string storeId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Reservations.AsNoTracking()
            .Where(r => r.StoreId == storeId && r.Active)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// How many invoices of a store hold a claim right now. An invoice that holds more than one counts
    /// once. The database counts: a busy store has many of them, and a page needs only the number.
    /// </summary>
    public async Task<int> CountWaitingInvoicesAsync(string storeId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Reservations.AsNoTracking()
            .Where(r => r.StoreId == storeId && r.Active)
            .Select(r => r.InvoiceId).Distinct()
            .CountAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ReservationData>> ListForInvoiceAsync(string invoiceId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Reservations.AsNoTracking()
            .Where(r => r.InvoiceId == invoiceId)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .ToListAsync(cancellationToken);
    }

    /// <summary>Every active reservation, for the start-up check.</summary>
    internal async Task<IReadOnlyList<ReservationData>> ListAllActiveAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Reservations.AsNoTracking().Where(r => r.Active).ToListAsync(cancellationToken);
    }
}
