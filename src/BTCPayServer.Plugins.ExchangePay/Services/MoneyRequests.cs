using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.ExchangePay.Services;

/// <summary>
/// Books what a finished step moved. The money request engine calls it in the transaction that stores
/// the step's result, so a result and its entries are written together or not at all.
/// It is called for a step that ends <see cref="SettlementStepState.Done"/>, and for one that ends
/// <see cref="SettlementStepState.Failed"/> with something sold all the same.
/// </summary>
public interface ISettlementBooking
{
    /// <param name="db">The context of the transaction; the step's row holds its result already.</param>
    /// <param name="run">The run of the step, as it was read before the transaction.</param>
    /// <param name="step">The step as it was written.</param>
    Task BookAsync(ExchangePayDbContext db, SettlementRunData run, SettlementStepData step, CancellationToken cancellationToken);
}

/// <summary>Where a step stands after the engine worked on it, and when it wants to be asked again.</summary>
public sealed record StepProgress
{
    public required SettlementStepState State { get; init; }
    /// <summary>This process no longer has the run's lease: it stops working on the run and sends nothing more for it.</summary>
    public bool LeaseLost { get; init; }
    /// <summary>When the step wants the engine again: a send that waits, a lookup or a poll. Null when nothing is planned.</summary>
    public DateTimeOffset? NextAt { get; init; }
    /// <summary>Why a person has to look at the step's run, or null.</summary>
    public string? NeedsPerson { get; init; }
    /// <summary>Why the step did not move this time, or what ended it.</summary>
    public string? Note { get; init; }
}

/// <summary>What the last check of a step's kind found, just before the step is made <c>Sending</c>.</summary>
/// <param name="Refusal">Why the step must not be sent; it is then <c>Cancelled</c>. Null when it may go.</param>
/// <param name="Price">For a sale, the price the check read; it is stored on the step.</param>
public readonly record struct SendCheckResult(string? Refusal, decimal? Price);

/// <summary>
/// The engine of the requests that move money, with the hold, the leases and the two clocks that keep a
/// request from leaving twice. It works on one step at a time for a process that holds the step's run, and
/// knows nothing about why a run sells or sends: planning a run, starting and ending it, and booking its
/// entries are the business of the run's kind.
/// </summary>
/// <remarks>
/// <para>
/// The rule it keeps above all: a step is sent at most once. Its client id is committed before the
/// request leaves; the request leaves within <see cref="SendWindow"/> plus <see cref="CallLimit"/> of
/// the moment <c>Sending</c> was committed, or never; and only a refusal, a result, a lookup that finds the
/// request, two lookups that prove it absent, or a person settles it. Nothing here ever sends a step again.
/// </para>
/// <para>
/// Every write to a step names the state it expects and, for the run's own steps, that this process
/// holds the run's lease. Rows are locked in one order: the run, then the step.
/// </para>
/// </remarks>
public sealed class MoneyRequests(
    IDbContextFactory<ExchangePayDbContext> dbFactory,
    ExchangeClientProvider clients,
    SettlementClock clock,
    TimeProvider time,
    PayoutLateResults payoutLateResults,
    CreditedSince credited,
    ILogger<MoneyRequests> logger)
{
    /// <summary>How long a lease lasts from its last renewal.</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    /// <summary>The request leaves within this time of the commit of <c>Sending</c>, or not at all.</summary>
    public static readonly TimeSpan SendWindow = TimeSpan.FromSeconds(10);
    /// <summary>A call into an exchange client is cancelled after this time.</summary>
    public static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(60);
    /// <summary>
    /// How long a request is looked up by its client id. Inside <see cref="ExchangeLookup.ClientIdWindow"/>,
    /// which is as far back as an exchange client searches.
    /// </summary>
    public static readonly TimeSpan LookupSpan = TimeSpan.FromHours(23);
    /// <summary>A step whose outcome is still unknown this long after it was sent needs a person.</summary>
    public static readonly TimeSpan UnknownNeedsPersonAfter = TimeSpan.FromMinutes(5);
    /// <summary>The second "not found" counts only this long after the first.</summary>
    public static readonly TimeSpan SecondAbsenceAfter = TimeSpan.FromMinutes(5);
    /// <summary>A step settled as not sent is looked up again before a request of its hold key, at most once in this time.</summary>
    public static readonly TimeSpan LateLookupSpacing = TimeSpan.FromMinutes(5);
    /// <summary>The last lookup of a step settled as not sent is made this long before its lookups end.</summary>
    public static readonly TimeSpan LastLateLookupBefore = TimeSpan.FromMinutes(15);
    /// <summary>A read that failed before a send is tried again after this time.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    /// <summary>Why a step waits when a read of its last check before sending failed.</summary>
    public const string CheckNotMadeText = "The check before sending could not be made.";

    public const string BalanceLowerText = "The balance at the exchange is lower than the amount of this request.";
    public const string LateResultText = "A request the exchange had not listed turned up later.";
    public const string TakenOverText = "The answer to this request was not stored. It is looked up by its client id.";
    public const string AnswerNotStoredText = "The answer to this request could not be stored. It is looked up by its client id.";
    public const string BalanceObjectsText =
        "Two lookups did not find this request, but the balance of the wallet it takes from is lower than before it was sent.";
    public const string DepositsHideText =
        "Two lookups did not find this request, and the balance of the wallet it takes from is not lower than before it was sent, " +
        "but what was credited to the account since then may hide what left it.";
    public const string ProvenAbsentText = "Two lookups, five minutes apart, did not find this request at the exchange.";
    public const string UnknownNeedsPersonText = "The exchange has not shown whether this request happened.";
    public const string LookupsEndedText = "The exchange has not shown whether this request happened, and it is no longer looked up.";
    public const string SaleOpenText = "The order is still open at the exchange after 30 minutes.";
    public const string TransferOpenText = "The transfer between wallets has not ended after 10 minutes.";
    public const string WithdrawalPendingText = "The withdrawal is still pending at the exchange.";
    public const string WithdrawalNotListedText = "The exchange no longer lists this withdrawal.";

    private const string Schema = ExchangePayConstants.DatabaseSchema;

    private const string LockLeasedStep =
        $"SELECT s.* FROM \"{Schema}\".\"SettlementSteps\" s JOIN \"{Schema}\".\"SettlementRuns\" r ON r.\"Id\" = s.\"RunId\" " +
        "WHERE s.\"Id\" = {0} AND s.\"State\" = {1} AND r.\"LeaseOwner\" = {2} FOR UPDATE";

    private const string LockAnyStep =
        $"SELECT * FROM \"{Schema}\".\"SettlementSteps\" WHERE \"Id\" = {{0}} FOR UPDATE";

    private const string LockStep =
        $"SELECT s.* FROM \"{Schema}\".\"SettlementSteps\" s WHERE s.\"Id\" = {{0}} AND s.\"State\" = {{1}} FOR UPDATE";

    private const string RenewLease =
        $"UPDATE \"{Schema}\".\"SettlementRuns\" SET \"LeaseUntil\" = now() + {{2}} " +
        "WHERE \"Id\" = {0} AND \"LeaseOwner\" = {1} RETURNING now() AS \"Value\"";

    private const string TakeLease =
        $"UPDATE \"{Schema}\".\"SettlementRuns\" SET \"LeaseOwner\" = {{1}}, \"LeaseUntil\" = now() + {{2}} " +
        "WHERE \"Id\" = {0} AND (\"LeaseOwner\" IS NULL OR \"LeaseUntil\" < now() OR \"LeaseOwner\" = {1}) RETURNING now() AS \"Value\"";

    private const string LockLeasedRun =
        $"SELECT 1 AS \"Value\" FROM \"{Schema}\".\"SettlementRuns\" WHERE \"Id\" = {{0}} AND \"LeaseOwner\" = {{1}} FOR UPDATE";

    private const string LockAccountRow =
        $"SELECT 1 AS \"Value\" FROM \"{Schema}\".\"Accounts\" WHERE \"Id\" = {{0}} FOR UPDATE";

    private const string ShareAccountRow =
        $"SELECT * FROM \"{Schema}\".\"Accounts\" WHERE \"Id\" = {{0}} FOR SHARE";

    private const string ShareStoreSettings =
        $"SELECT \"Settings\"::text AS \"Value\" FROM \"{Schema}\".\"StoreSettings\" WHERE \"StoreId\" = {{0}} FOR SHARE";

    /// <summary>
    /// The last check before a request leaves, with the database's clock: the step is still the one this process made
    /// <c>Sending</c>, the lease is still this process's, and the request may still leave.
    /// </summary>
    private const string MayStillSend =
        $"SELECT EXISTS (SELECT 1 FROM \"{Schema}\".\"SettlementSteps\" s JOIN \"{Schema}\".\"SettlementRuns\" r ON r.\"Id\" = s.\"RunId\" " +
        "WHERE s.\"Id\" = {0} AND s.\"State\" = 'Sending' AND r.\"LeaseOwner\" = {1} AND r.\"LeaseUntil\" > now() " +
        "AND now() - s.\"RequestedAt\" < {2}) AS \"Value\"";

    private const string AddPause =
        $"INSERT INTO \"{Schema}\".\"SettlementPauses\" (\"Id\", \"Scope\", \"Reason\", \"Detail\", \"CreatedAt\") " +
        "VALUES ({0}, {1}, {2}, {3}, now()) ON CONFLICT (\"Scope\", \"Reason\") WHERE \"LiftedAt\" IS NULL DO NOTHING";

    private const string MarkKeyRefused =
        $"UPDATE \"{Schema}\".\"Accounts\" SET \"MoneyKeyRefusedAt\" = now() WHERE \"Id\" = {{0}}";

    private readonly SemaphoreSlim _installationGate = new(1, 1);
    private string? _installationId;

    /// <summary>
    /// This process's name on the leases it takes. Drawn when the process starts; two processes never
    /// have the same one.
    /// </summary>
    public string LeaseOwner { get; } = "p" + ClientIds.New(new string('a', InstallationId.Length))[(ClientIds.Prefix.Length + ClientIds.InstallationPart)..];

    // ---- Leases and the hold -------------------------------------------------------------------

    /// <summary>Takes a run's lease, when nobody holds it or its holder's lease ran out. True when this process has it.</summary>
    public async Task<bool> TakeRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>(TakeLease, runId, LeaseOwner, LeaseDuration).ToListAsync(cancellationToken);
        if (now.Count == 0)
            return false;
        clock.Agrees(now[0]);
        return true;
    }

    /// <summary>
    /// Renews a run's lease, and compares the two clocks on the way. False when the lease
    /// is no longer this process's.
    /// </summary>
    public async Task<bool> RenewRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>(RenewLease, runId, LeaseOwner, LeaseDuration).ToListAsync(cancellationToken);
        if (now.Count == 0)
            return false;
        clock.Agrees(now[0]);
        return true;
    }

    /// <summary>Gives a run's lease up, so that another process may take the run at once.</summary>
    public async Task ReleaseRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.SettlementRuns.Where(r => r.Id == runId && r.LeaseOwner == LeaseOwner)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.LeaseOwner, (string?)null).SetProperty(r => r.LeaseUntil, (DateTimeOffset?)null), cancellationToken);
    }

    /// <summary>
    /// Takes the hold of the run's exchange account for the run. True when the run has it.
    /// Only the process that holds the run's lease can take it.
    /// </summary>
    public async Task<bool> TakeHoldAsync(string runId, CancellationToken cancellationToken = default)
    {
        return await TransactAsync(async db =>
        {
            if (!await LockRunAsync(db, runId, cancellationToken))
                return false;
            var holdKey = await db.SettlementRuns.Where(r => r.Id == runId).Select(r => r.HoldKey).SingleAsync(cancellationToken);
            return await AccountLimits.TakeHoldAsync(db, holdKey, AccountLimits.RunHolder(runId), cancellationToken);
        }, cancellationToken);
    }

    /// <summary>Gives up the run's hold. Only the process that holds the run's lease can do it.</summary>
    public async Task<bool> ReleaseHoldAsync(string runId, CancellationToken cancellationToken = default)
    {
        return await TransactAsync(async db =>
        {
            if (!await LockRunAsync(db, runId, cancellationToken))
                return false;
            var holdKey = await db.SettlementRuns.Where(r => r.Id == runId).Select(r => r.HoldKey).SingleAsync(cancellationToken);
            return await AccountLimits.ReleaseHoldAsync(db, holdKey, AccountLimits.RunHolder(runId), cancellationToken);
        }, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="work"/> in one transaction and commits it when the work returns. The database's
    /// retrying strategy may run it again after a fault, each time on a context of its own, so the work
    /// only writes to the database and leaves everything else to its caller.
    /// </summary>
    private async Task<T> TransactAsync<T>(Func<ExchangePayDbContext, Task<T>> work, CancellationToken cancellationToken)
    {
        await using var outer = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await outer.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(token);
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var result = await work(db);
            await transaction.CommitAsync(token);
            return result;
        }, cancellationToken);
    }

    private async Task<bool> LockRunAsync(ExchangePayDbContext db, string runId, CancellationToken cancellationToken) =>
        (await db.Database.SqlQueryRaw<int>(LockLeasedRun, runId, LeaseOwner).ToListAsync(cancellationToken)).Count == 1;

    // ---- Client ids and new steps --------------------------------------------------------------

    /// <summary>A new client id of this installation.</summary>
    public async Task<string> NewClientIdAsync(CancellationToken cancellationToken = default)
    {
        if (_installationId is null)
        {
            await _installationGate.WaitAsync(cancellationToken);
            try
            {
                _installationId ??= await InstallationId.GetOrCreateAsync(dbFactory, cancellationToken);
            }
            finally
            {
                _installationGate.Release();
            }
        }
        return ClientIds.New(_installationId);
    }

    /// <summary>
    /// The first part of sending a request: inserts a step as <c>Planned</c>, with a new client id, and commits it. The
    /// account row is held for the insert, so the account cannot be deleted under a step that is being
    /// written. Null when this process does not hold the run's lease, or the account is gone.
    /// </summary>
    /// <param name="draft">
    /// The step to write: its place, kind, asset and amount and what its kind needs. Its id, client id,
    /// state and times are set here.
    /// </param>
    public async Task<SettlementStepData?> AddStepAsync(string runId, SettlementStepData draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (draft.Amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(draft), "A step moves a positive amount.");
        var clientId = await NewClientIdAsync(cancellationToken);
        return await TransactAsync<SettlementStepData?>(async db =>
        {
        if (!await LockRunAsync(db, runId, cancellationToken))
            return null;
        var accountId = await db.SettlementRuns.Where(r => r.Id == runId).Select(r => r.AccountId).SingleAsync(cancellationToken);
        if ((await db.Database.SqlQueryRaw<int>(LockAccountRow, accountId).ToListAsync(cancellationToken)).Count == 0)
            return null;
        var now = await db.NowAsync(cancellationToken);
        var step = new SettlementStepData
        {
            Id = AccountService.NewId(),
            RunId = runId,
            Seq = draft.Seq,
            Kind = draft.Kind,
            ClientId = clientId,
            Asset = draft.Asset,
            Amount = draft.Amount,
            Market = draft.Market,
            FromWallet = draft.FromWallet,
            ToWallet = draft.ToWallet,
            Chain = draft.Chain,
            NetworkId = draft.NetworkId,
            Address = draft.Address,
            Memo = draft.Memo,
            PlannedFee = draft.PlannedFee,
            State = SettlementStepState.Planned,
            NextLookupAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.SettlementSteps.Add(step);
        await db.SaveChangesAsync(cancellationToken);
        return step;
        }, cancellationToken);
    }

    // ---- Sending -------------------------------------------------------------------------------

    /// <summary>
    /// The rest of sending a request, for a step that is <c>Planned</c>: the reads, the move to
    /// <c>Sending</c>, the last check, the call and the storing of its answer. The run must hold its hold.
    /// A step in any other state is left as it is.
    /// </summary>
    /// <param name="check">
    /// The check of the step's kind, called after the reads and before the step is made <c>Sending</c>:
    /// for a sale, the second check of the price guard.
    /// </param>
    public async Task<StepProgress> SendAsync(string stepId, ISettlementBooking booking, CancellationToken cancellationToken = default,
        Func<SettlementStepData, CancellationToken, Task<SendCheckResult>>? check = null)
    {
        ArgumentNullException.ThrowIfNull(booking);
        var (step, run) = await ReadAsync(stepId, cancellationToken);
        if (run.LeaseOwner != LeaseOwner)
            return Lost(step);
        if (step.State != SettlementStepState.Planned)
            return await ProgressAsync(step, run, null, cancellationToken);

        AccountData? account;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == run.AccountId, cancellationToken);
        if (account is null)
            return await CancelAsync(step, run, "The exchange account of this run no longer exists.", cancellationToken);

        IExchangeClient client;
        try
        {
            client = clients.GetClient(account);
        }
        catch (AccountUnavailableException e)
        {
            return await WaitAsync(step, run, e.Message, cancellationToken);
        }

        // First the reads, none of which moves anything.
        DateTimeOffset readNow;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            readNow = await db.NowAsync(cancellationToken);
            if (await AccountLimits.RateLimitedUntilAsync(db, run.HoldKey, cancellationToken) is { } limitedUntil)
                return await WaitAsync(step, run, "The exchange asked for fewer requests.", cancellationToken, limitedUntil);
        }
        if (!clock.Agrees(readNow))
            return await WaitAsync(step, run, "The clocks of this server and of the database differ.", cancellationToken);

        var late = await LookUpLateAsync(run.HoldKey, booking, beforeSend: true, cancellationToken);
        if (late.Found)
            return await CancelAsync(step, run, LateResultText, cancellationToken);
        if (late.Failed)
            return await WaitAsync(step, run, "An earlier request of this exchange account could not be looked up.", cancellationToken);

        decimal balance;
        DateTimeOffset balanceAt;
        try
        {
            // What was credited to the account before this time is in the balance read next.
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
                balanceAt = await db.NowAsync(cancellationToken);
            balance = await ReadBalanceAsync(client, step, cancellationToken);
            await AccountBackoff.NoteAnsweredAsync(dbFactory, logger, run.HoldKey);
        }
        catch (Exception e)
        {
            await AccountBackoff.NoteFailureAsync(dbFactory, logger, run.HoldKey, e);
            logger.LogWarning(e, "Step {StepId}: the balance of {Asset} could not be read before sending. Tried again in a minute.", step.Id, step.Asset);
            return await WaitAsync(step, run, "The balance could not be read.", cancellationToken);
        }
        var required = step.Amount + (step.Kind == SettlementStepKind.Withdraw && FeeOnTop(account) ? step.PlannedFee ?? 0m : 0m);
        if (balance < required)
            return await CancelForBalanceAsync(step, run, account, balance, required, cancellationToken);
        decimal? price = null;
        if (check is not null)
        {
            SendCheckResult checkResult;
            try
            {
                checkResult = await check(step, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                // A read the check needs failed. Like the balance read above, it is made again in a
                // minute, not at every pass: each try reads the balance at the exchange first.
                logger.LogWarning(e, "Step {StepId}: the check before sending could not be made. Tried again in a minute.", step.Id);
                return await WaitAsync(step, run, CheckNotMadeText, cancellationToken);
            }
            if (checkResult.Refusal is { } refusal)
                return await CancelAsync(step, run, refusal, cancellationToken);
            price = checkResult.Price;
        }

        // Then the move to Sending, with everything that must still hold.
        var started = time.GetTimestamp();
        var moved = await TransactAsync(async db =>
        {
            var renewed = await db.Database.SqlQueryRaw<DateTimeOffset>(RenewLease, run.Id, LeaseOwner, LeaseDuration).ToListAsync(cancellationToken);
            if (renewed.Count == 0)
                return (Move.LeaseLost, (SettlementStepData?)null, (string?)null);
            if (!clock.Agrees(renewed[0]))
                return (Move.Wait, null, "The clocks of this server and of the database differ.");
            if (await AccountLimits.HolderAsync(db, run.HoldKey, cancellationToken) != AccountLimits.RunHolder(run.Id))
                return (Move.Wait, null, "The run does not hold the turn of its exchange account.");
            var locked = await LockAsync(db, step.Id, SettlementStepState.Planned, leased: true, cancellationToken);
            if (locked is null)
                return (Move.Again, null, null);
            if (step.Kind != SettlementStepKind.TransferToFunding &&
                await WhyNotAllowedAsync(db, run, step.Kind, cancellationToken) is { } notAllowed)
            {
                Cancel(locked, notAllowed, renewed[0]);
                await db.SaveChangesAsync(cancellationToken);
                return (Move.Cancelled, locked, notAllowed);
            }
            locked.State = SettlementStepState.Sending;
            locked.RequestedAt = renewed[0];
            locked.LookupUntil = renewed[0] + LookupSpan;
            locked.BalanceBefore = balance;
            locked.BalanceBeforeAt = balanceAt;
            locked.PriceBeforeSend = price;
            locked.NextLookupAt = null;
            locked.UpdatedAt = renewed[0];
            await db.SaveChangesAsync(cancellationToken);
            return (Move.Sending, locked, null);
        }, cancellationToken);
        switch (moved)
        {
            case (Move.LeaseLost, _, _):
                return Lost(step);
            case (Move.Wait, _, var why):
                return await WaitAsync(step, run, why!, cancellationToken);
            case (Move.Again, _, _):
                return await AgainAsync(step.Id, cancellationToken);
            case (Move.Cancelled, _, var notAllowed):
                logger.LogInformation("Step {StepId} of run {RunId} was not sent: {Reason}", step.Id, run.Id, notAllowed);
                return new StepProgress { State = SettlementStepState.Cancelled, Note = notAllowed };
        }
        step = moved.Item2!;

        // Then the last check, with both clocks, right before the call.
        bool mayStillSend;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            mayStillSend = await db.Database.SqlQueryRaw<bool>(MayStillSend, step.Id, LeaseOwner, SendWindow).SingleAsync(cancellationToken)
                           && time.GetElapsedTime(started) < SendWindow;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Step {StepId}: the check before sending failed. The request is not sent.", step.Id);
            mayStillSend = false;
        }
        if (!mayStillSend)
            return await TakeBackAsync(step, run, cancellationToken);

        using var limit = new CancellationTokenSource(CallLimit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        Answer answer;
        try
        {
            answer = step.Kind switch
            {
                SettlementStepKind.Sell => FromOrder(await client.SellMarketAsync(new SpotSellRequest
                {
                    Market = MarketOf(step, run),
                    Amount = step.Amount,
                    ClientId = step.ClientId
                }, linked.Token), unknownIsAccepted: false),
                SettlementStepKind.Withdraw => FromWithdrawal(await client.WithdrawAsync(new WithdrawalRequest
                {
                    Asset = step.Asset,
                    Chain = step.Chain ?? throw new InvalidOperationException("A withdrawal step has no network."),
                    Address = step.Address ?? throw new InvalidOperationException("A withdrawal step has no address."),
                    Memo = step.Memo,
                    Amount = step.Amount,
                    ClientId = step.ClientId
                }, linked.Token)),
                _ => FromTransfer(await client.TransferAsync(new WalletTransferRequest
                {
                    Asset = step.Asset,
                    Amount = step.Amount,
                    From = step.FromWallet ?? throw new InvalidOperationException("A transfer step has no wallet to take from."),
                    To = step.ToWallet ?? throw new InvalidOperationException("A transfer step has no wallet to move to."),
                    ClientId = step.ClientId
                }, linked.Token), unknownIsAccepted: false)
            };
        }
        catch (Exception e)
        {
            answer = FromException(e);
        }

        // Last, the answer: it is written to the log first, so the exchange's id is kept even when the
        // database refuses the write that follows.
        if (answer.State == SettlementStepState.Unknown)
            logger.LogWarning(answer.Exception, "Step {StepId} ({Kind} of {Amount} {Asset}, client id {ClientId}): the outcome is unknown. It is looked up by its client id.",
                step.Id, step.Kind, step.Amount, step.Asset, step.ClientId);
        else
            logger.LogInformation("Step {StepId} ({Kind} of {Amount} {Asset}, client id {ClientId}): {Exchange} answered {State}, its id {ExternalId}, status {RawStatus}. {Error}",
                step.Id, step.Kind, step.Amount, step.Asset, step.ClientId, account.Exchange, answer.State, answer.ExternalId, answer.RawStatus, answer.Error);
        return await StoreAnswerAsync(step, run, booking, answer, started);
    }

    /// <summary>The step goes back to <c>Planned</c>: the request was not sent.</summary>
    private async Task<StepProgress> TakeBackAsync(SettlementStepData step, SettlementRunData run, CancellationToken cancellationToken)
    {
        var now = await TransactAsync<DateTimeOffset?>(async db =>
        {
            var locked = await LockAsync(db, step.Id, SettlementStepState.Sending, leased: true, CancellationToken.None);
            if (locked is null)
                return null;
            var now = await db.NowAsync(CancellationToken.None);
            locked.State = SettlementStepState.Planned;
            locked.RequestedAt = null;
            locked.LookupUntil = null;
            locked.BalanceBefore = null;
            locked.BalanceBeforeAt = null;
            locked.PriceBeforeSend = null;
            locked.NextLookupAt = now;
            locked.UpdatedAt = now;
            await db.SaveChangesAsync(CancellationToken.None);
            return now;
        }, CancellationToken.None);
        if (now is null)
        {
            logger.LogWarning("Step {StepId}: not sent, and the run is no longer this process's.", step.Id);
            return Lost(step);
        }
        logger.LogWarning("Step {StepId}: more than {Seconds} seconds passed between the decision to send and the call. The request was not sent.",
            step.Id, SendWindow.TotalSeconds);
        return new StepProgress { State = SettlementStepState.Planned, NextAt = now, Note = "The request was not sent in time and is planned again." };
    }

    /// <summary>
    /// Stores the answer to a request. When the database refuses the result, the step is written as
    /// <c>Unknown</c> instead, so a lookup by its client id finds the result again; when that fails too,
    /// both are tried again for as long as the lease can still be this process's.
    /// </summary>
    private async Task<StepProgress> StoreAnswerAsync(SettlementStepData step, SettlementRunData run, ISettlementBooking booking,
        Answer answer, long started)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await WriteAnswerAsync(step, run, booking, answer, fromStates: [SettlementStepState.Sending], leased: true, lateFind: false);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Step {StepId} (client id {ClientId}): the answer could not be stored: {State}, the exchange's id {ExternalId}.",
                    step.Id, step.ClientId, answer.State, answer.ExternalId);
            }
            if (answer.State != SettlementStepState.Unknown)
            {
                try
                {
                    return await WriteAnswerAsync(step, run, booking,
                        Answer.Unknown(AnswerNotStoredText) with { ExternalId = answer.ExternalId, RawStatus = answer.RawStatus },
                        fromStates: [SettlementStepState.Sending], leased: true, lateFind: false);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Step {StepId}: not even the unknown outcome could be stored.", step.Id);
                }
            }
            if (time.GetElapsedTime(started) >= LeaseDuration)
            {
                // Another process may hold the run by now. It finds the step in Sending and looks it up.
                logger.LogError("Step {StepId}: the answer was not stored. The step stays Sending and is looked up by the next holder of the run.", step.Id);
                return new StepProgress { State = SettlementStepState.Sending, LeaseLost = true, Note = AnswerNotStoredText };
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(1 + attempt, 5)), time);
        }
    }

    // ---- Lookups and polls ---------------------------------------------------------------------

    /// <summary>
    /// Following a step that is not <c>Planned</c>: a step found in <c>Sending</c> becomes
    /// <c>Unknown</c> and is never sent; an <c>Unknown</c> step is looked up by its client id when its
    /// lookup is due; an <c>Accepted</c> one is polled by the exchange's id. Ended steps are left alone.
    /// </summary>
    public async Task<StepProgress> FollowAsync(string stepId, ISettlementBooking booking, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(booking);
        var (step, run) = await ReadAsync(stepId, cancellationToken);
        if (run.LeaseOwner != LeaseOwner)
            return Lost(step);
        if (step.State == SettlementStepState.Sending)
        {
            // Whoever finds a step in Sending did not send it, or no longer knows its answer.
            var taken = await WriteAnswerAsync(step, run, booking, Answer.Unknown(TakenOverText),
                fromStates: [SettlementStepState.Sending], leased: true, lateFind: false);
            if (taken.LeaseLost || taken.State != SettlementStepState.Unknown)
                return taken;
            (step, run) = await ReadAsync(stepId, cancellationToken);
        }
        if (step.State is not (SettlementStepState.Unknown or SettlementStepState.Accepted))
            return await ProgressAsync(step, run, null, cancellationToken);

        DateTimeOffset now;
        AccountData? account;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            now = await db.NowAsync(cancellationToken);
            if (step.NextLookupAt is null || step.NextLookupAt > now)
                return await ProgressAsync(step, run, now, cancellationToken);
            if (step.State == SettlementStepState.Unknown && now > step.LookupUntil)
            {
                await ScheduleAsync(step, null, countLookup: false, cancellationToken);
                return new StepProgress { State = step.State, NeedsPerson = LookupsEndedText };
            }
            if (await AccountLimits.RateLimitedUntilAsync(db, run.HoldKey, cancellationToken) is { } limitedUntil)
                return await ProgressAsync(step, run, now, cancellationToken) with { NextAt = limitedUntil, Note = "The exchange asked for fewer requests." };
            account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == run.AccountId, cancellationToken);
            if (account is null)
                return await ProgressAsync(step, run, now, cancellationToken) with { Note = "The exchange account of this run no longer exists." };
            if (step.Kind == SettlementStepKind.Withdraw && step.ExternalId is null &&
                await AccountLimits.TakeWithdrawalLookupAsync(db, run.HoldKey, cancellationToken) is { } notBefore)
            {
                await ScheduleAsync(step, notBefore, countLookup: false, cancellationToken);
                return await ProgressAsync(step, run, now, cancellationToken) with { NextAt = notBefore };
            }
        }

        IExchangeClient client;
        try
        {
            client = clients.GetClient(account);
        }
        catch (AccountUnavailableException e)
        {
            await ScheduleAsync(step, now + RetryAfter, countLookup: false, cancellationToken);
            return await ProgressAsync(step, run, now, cancellationToken) with { Note = e.Message };
        }

        // The time the proof of absence goes by is the database's, read right before the lookup.
        DateTimeOffset before;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            before = await db.NowAsync(cancellationToken);
        var clocksAgree = clock.Agrees(before);

        Answer? found;
        try
        {
            found = await LookUpAsync(client, step, run, cancellationToken);
            await AccountBackoff.NoteAnsweredAsync(dbFactory, logger, run.HoldKey);
        }
        catch (Exception e)
        {
            // A lookup that throws settles nothing, whatever it throws.
            await AccountBackoff.NoteFailureAsync(dbFactory, logger, run.HoldKey, e);
            logger.LogWarning(e, "Step {StepId} (client id {ClientId}): the lookup failed. It settles nothing.", step.Id, step.ClientId);
            await ScheduleAsync(step, NextLookup(step, before, step.LookupCount + 1), countLookup: true, cancellationToken);
            return await AgainAsync(step.Id, cancellationToken);
        }

        if (found is { State: var state } && state != SettlementStepState.Unknown &&
            !(state == SettlementStepState.Accepted && step.State == SettlementStepState.Accepted))
        {
            logger.LogInformation("Step {StepId} (client id {ClientId}): the lookup found it: {State}, the exchange's id {ExternalId}, status {RawStatus}.",
                step.Id, step.ClientId, state, found.ExternalId, found.RawStatus);
            return await WriteAnswerAsync(step, run, booking, found, fromStates: [step.State], leased: true, lateFind: false);
        }
        if (found is not null)
        {
            // Listed, and still not ended (or in a state nobody can read): the step keeps its state. Asked by
            // its own id, an exchange answers "not listed" for a withdrawal its list does not show, never
            // nothing: for a withdrawal it had taken that is the same as finding nothing, and the time it
            // was first not listed is kept.
            var unlisted = step is { State: SettlementStepState.Accepted, Kind: SettlementStepKind.Withdraw } &&
                           found is { State: SettlementStepState.Unknown, RawStatus: ExchangeLookup.NotListed };
            await ScheduleAsync(step, NextLookup(step, before, step.LookupCount + 1), countLookup: true, cancellationToken,
                absentSeenAt: unlisted ? step.AbsentSeenAt ?? before : step.State == SettlementStepState.Accepted ? null : step.AbsentSeenAt,
                externalId: found.ExternalId, rawStatus: found.RawStatus);
            return await AgainAsync(step.Id, cancellationToken);
        }

        // Not found.
        if (step.State == SettlementStepState.Accepted)
        {
            // Only a withdrawal can be missing here, and the exchange gave it an id: that is never "not sent".
            await ScheduleAsync(step, NextLookup(step, before, step.LookupCount + 1), countLookup: true, cancellationToken,
                absentSeenAt: step.AbsentSeenAt ?? before);
            return await AgainAsync(step.Id, cancellationToken);
        }
        return await AbsentAsync(step, run, client, account, before, clocksAgree, cancellationToken);
    }

    /// <summary>A lookup did not find an <c>Unknown</c> step: what follows from that.</summary>
    private async Task<StepProgress> AbsentAsync(SettlementStepData step, SettlementRunData run, IExchangeClient client, AccountData account,
        DateTimeOffset before, bool clocksAgree, CancellationToken cancellationToken)
    {
        var next = NextLookup(step, before, step.LookupCount + 1);
        var counts = clocksAgree &&
                     !BalanceObjected(step) &&
                     step.ExternalId is null &&
                     step.RequestedAt is { } requestedAt &&
                     before >= requestedAt + ExchangeLookup.AbsenceWait &&
                     before <= step.LookupUntil &&
                     (account.KeyChangedAt is null || requestedAt >= account.KeyChangedAt);
        if (!counts)
        {
            await ScheduleAsync(step, next, countLookup: true, cancellationToken);
            return await AgainAsync(step.Id, cancellationToken);
        }
        if (step.AbsentSeenAt is not { } firstNull)
        {
            await ScheduleAsync(step, next, countLookup: true, cancellationToken, absentSeenAt: before);
            return await AgainAsync(step.Id, cancellationToken);
        }
        if (before < firstNull + SecondAbsenceAfter)
        {
            await ScheduleAsync(step, next, countLookup: true, cancellationToken);
            return await AgainAsync(step.Id, cancellationToken);
        }

        // Two nulls. The balance can still object: something took money from the wallet, and it may have
        // been this request.
        decimal balance;
        try
        {
            balance = await ReadBalanceAsync(client, step, cancellationToken);
            await AccountBackoff.NoteAnsweredAsync(dbFactory, logger, run.HoldKey);
        }
        catch (Exception e)
        {
            await AccountBackoff.NoteFailureAsync(dbFactory, logger, run.HoldKey, e);
            logger.LogWarning(e, "Step {StepId}: the balance could not be read after the second lookup that did not find it.", step.Id);
            await ScheduleAsync(step, next, countLookup: true, cancellationToken);
            return await AgainAsync(step.Id, cancellationToken);
        }
        // What arrived since the request can hide what left: the balance is held against both.
        BalanceReading reading;
        try
        {
            reading = await credited.JudgeAsync(run.AccountKey, step.Asset, step.BalanceBefore, step.BalanceBeforeAt, balance,
                DepositsReachWallet(client, step), cancellationToken);
        }
        catch (Exception e)
        {
            await AccountBackoff.NoteFailureAsync(dbFactory, logger, run.HoldKey, e);
            logger.LogWarning(e, "Step {StepId}: the deposits credited since the request could not be read after the second lookup that did not find it.", step.Id);
            await ScheduleAsync(step, next, countLookup: true, cancellationToken);
            return await AgainAsync(step.Id, cancellationToken);
        }
        if (reading.Objects)
        {
            logger.LogWarning("Step {StepId} (client id {ClientId}): two lookups did not find it, but {Asset} is {Balance} now and was {Before} before sending, and {Credited} was credited since. A person decides.",
                step.Id, step.ClientId, step.Asset, balance, step.BalanceBefore, reading.Credited);
            await ScheduleAsync(step, next, countLookup: true, cancellationToken, error: reading.Lower ? BalanceObjectsText : DepositsHideText);
            return await AgainAsync(step.Id, cancellationToken);
        }

        var written = await TransactAsync(async db =>
        {
            var locked = await LockAsync(db, step.Id, SettlementStepState.Unknown, leased: true, CancellationToken.None);
            if (locked is null)
                return false;
            var now = await db.NowAsync(CancellationToken.None);
            locked.State = SettlementStepState.NotSent;
            locked.LastLookupAt = before;
            locked.LookupCount++;
            locked.Error = ProvenAbsentText;
            locked.NextLookupAt = LastLateLookup(locked, now);
            locked.UpdatedAt = now;
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        }, CancellationToken.None);
        if (!written)
            return await AgainAsync(step.Id, CancellationToken.None);
        logger.LogInformation("Step {StepId} (client id {ClientId}): two lookups five minutes apart did not find it, and the balance did not go down. It was not sent.",
            step.Id, step.ClientId);
        return new StepProgress { State = SettlementStepState.NotSent, Note = ProvenAbsentText };
    }

    // ---- Late results ------------------------------------------------------------

    /// <summary>What the lookups of steps settled as not sent found.</summary>
    public readonly record struct LateLookups(bool Found, bool Failed);

    /// <summary>
    /// Looks up the steps of a hold key that were settled as not sent and are still inside their lookup
    /// time. Before a send (<paramref name="beforeSend"/>) every such step not looked up in the last
    /// <see cref="LateLookupSpacing"/> is looked up; otherwise only those whose last lookup is due. A
    /// step that is found takes its result, is booked, and pauses the exchange account.
    /// </summary>
    public async Task<LateLookups> LookUpLateAsync(string holdKey, ISettlementBooking booking, bool beforeSend, CancellationToken cancellationToken = default)
    {
        List<(SettlementStepData Step, SettlementRunData Run)> rows;
        var limited = false;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var now = await db.NowAsync(cancellationToken);
            var lastBefore = now - LateLookupSpacing;
            var query =
                from s in db.SettlementSteps.AsNoTracking()
                join r in db.SettlementRuns.AsNoTracking() on s.RunId equals r.Id
                where s.State == SettlementStepState.NotSent && r.HoldKey == holdKey && s.LookupUntil > now
                select new { Step = s, Run = r };
            query = beforeSend
                ? query.Where(x => x.Step.LastLookupAt == null || x.Step.LastLookupAt <= lastBefore)
                : query.Where(x => x.Step.NextLookupAt != null && x.Step.NextLookupAt <= now);
            rows = (await query.ToListAsync(cancellationToken)).Select(x => (x.Step, x.Run)).ToList();
            if (rows.Count > 0 && await AccountLimits.RateLimitedUntilAsync(db, holdKey, cancellationToken) is not null)
            {
                rows.Clear();
                limited = true;
            }
        }

        bool found = false, failed = limited;
        foreach (var (step, run) in rows)
        {
            Answer? answer;
            try
            {
                AccountData? account;
                await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
                {
                    account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == run.AccountId, cancellationToken);
                    if (account is not null && step.Kind == SettlementStepKind.Withdraw &&
                        await AccountLimits.TakeWithdrawalLookupAsync(db, holdKey, cancellationToken) is not null)
                    {
                        failed = true;
                        continue;
                    }
                }
                if (account is null)
                    throw new AccountUnavailableException("The exchange account of this request no longer exists.");
                answer = await LookUpAsync(clients.GetClient(account), step, run, cancellationToken);
                await AccountBackoff.NoteAnsweredAsync(dbFactory, logger, holdKey);
            }
            catch (Exception e)
            {
                await AccountBackoff.NoteFailureAsync(dbFactory, logger, holdKey, e);
                logger.LogWarning(e, "Step {StepId} (client id {ClientId}), settled as not sent: the lookup failed.", step.Id, step.ClientId);
                failed = true;
                continue;
            }

            // Asked by its own id, an exchange answers "not listed" for a request its list does not show,
            // and not nothing. Either way it does not show the request: nothing turned up.
            if (answer is null || SaysNotListed(answer))
            {
                await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
                var now = await db.NowAsync(CancellationToken.None);
                await db.SettlementSteps.Where(s => s.Id == step.Id && s.State == SettlementStepState.NotSent)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(s => s.LastLookupAt, now)
                        .SetProperty(s => s.LookupCount, s => s.LookupCount + 1)
                        .SetProperty(s => s.NextLookupAt, s => beforeSend ? s.NextLookupAt : null)
                        .SetProperty(s => s.UpdatedAt, now), CancellationToken.None);
                continue;
            }

            // A request the exchange lists exists, whatever state it is listed in.
            if (answer.State == SettlementStepState.Unknown)
                answer = answer with { State = SettlementStepState.Accepted };
            logger.LogError("Step {StepId} (client id {ClientId}) was settled as not sent, and the exchange lists it now: {State}, its id {ExternalId}. The exchange account is paused.",
                step.Id, step.ClientId, answer.State, answer.ExternalId);
            var written = await WriteAnswerAsync(step, run, booking, answer, fromStates: [SettlementStepState.NotSent], leased: false, lateFind: true);
            found |= written.State != SettlementStepState.NotSent;
        }
        // The payout withdrawals of the hold key that a person settled are requests of the same account.
        var payouts = await payoutLateResults.LookUpAsync(holdKey, beforeSend, cancellationToken);
        return new LateLookups(found || payouts.Found, failed || payouts.Failed);
    }

    // ---- A person's decisions ------------------------------------------------------

    /// <summary>The text of a decision refused because the step changed after the form was shown.</summary>
    public const string StepChangedText = "The request changed after this page was opened. Look at it again.";
    /// <summary>The text of a decision refused because the step's run has ended.</summary>
    public const string RunEndedDecisionText = "The run of this request has ended.";

    /// <summary>
    /// Writes a person's decision about one step in one transaction: the decision's row, the step's new
    /// state and figures, what it books, and the run back to <c>Running</c> when it waited for a person.
    /// The process that holds the run's lease is not needed: every write it makes names the state it
    /// expects, so it leaves a decided step alone and carries the run on from the step's new state. Rows
    /// are locked in the usual order, the run and then the step.
    /// </summary>
    /// <param name="seenUpdatedAt">The step's <c>UpdatedAt</c> the person's form was made for.</param>
    /// <param name="guard">
    /// Checked inside the transaction with the run and the step locked and the database's time: why the
    /// decision may not be taken, or null.
    /// </param>
    /// <param name="book">Books a step that ended <c>Done</c>, or <c>Failed</c> with something sold.</param>
    /// <returns>Why the decision was refused, or null when it was written.</returns>
    internal async Task<string?> DecideStepAsync(string stepId, DateTimeOffset seenUpdatedAt, DecisionData decision, Answer answer,
        Func<ExchangePayDbContext, SettlementStepData, SettlementRunData, DateTimeOffset, Task<string?>> guard,
        Func<ExchangePayDbContext, SettlementRunData, SettlementStepData, Task> book, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(answer);
        string runId;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var found = await db.SettlementSteps.AsNoTracking().Where(s => s.Id == stepId).Select(s => s.RunId).FirstOrDefaultAsync(cancellationToken);
            if (found is null)
                return StepChangedText;
            runId = found;
        }
        var refusal = await TransactAsync<string?>(async db =>
        {
            var run = (await db.SettlementRuns.FromSqlRaw(SettlementSql.LockRun, runId).ToListAsync(CancellationToken.None)).SingleOrDefault();
            if (run is null || run.FinishedAt is not null)
                return RunEndedDecisionText;
            var step = (await db.SettlementSteps.FromSqlRaw(LockAnyStep, stepId).ToListAsync(CancellationToken.None)).Single();
            if (step.UpdatedAt != seenUpdatedAt)
                return StepChangedText;
            var now = await db.NowAsync(CancellationToken.None);
            if (await guard(db, step, run, now) is { } no)
                return no;

            decision.At = now;
            decision.RunId = run.Id;
            decision.StepId ??= step.Id;
            db.Decisions.Add(decision);

            var oldState = step.State;
            step.State = answer.State;
            step.ExternalId = answer.ExternalId ?? step.ExternalId;
            step.RawStatus = answer.RawStatus ?? step.RawStatus;
            step.Sold = answer.Sold ?? step.Sold;
            step.Received = answer.Received ?? step.Received;
            step.Fee = answer.Fee ?? step.Fee;
            step.FeeAsset = answer.FeeAsset ?? step.FeeAsset;
            step.TxId = answer.TxId ?? step.TxId;
            step.Error = answer.Error;
            step.DecisionId = decision.Id;
            if (answer.State is not (SettlementStepState.Unknown or SettlementStepState.NotSent))
                step.AnsweredAt ??= now;
            if (answer.State != oldState)
            {
                step.LookupCount = 0;
                step.AbsentSeenAt = null;
            }
            step.NextLookupAt = answer.State switch
            {
                SettlementStepState.Accepted => now + FirstPoll(step.Kind),
                SettlementStepState.NotSent => LastLateLookup(step, now),
                _ => null
            };
            step.UpdatedAt = now;
            await db.SaveChangesAsync(CancellationToken.None);

            if (step.State == SettlementStepState.Done || (step.State == SettlementStepState.Failed && step.Sold is > 0))
                await book(db, run, step);
            if (step.Kind == SettlementStepKind.Withdraw && step.State is SettlementStepState.Accepted or SettlementStepState.Done)
                await AccountLimits.ReleaseHoldAsync(db, run.HoldKey, AccountLimits.RunHolder(run.Id), CancellationToken.None);
            if (run.State == SettlementRunState.NeedsPerson)
            {
                run.State = SettlementRunState.Running;
                run.Reason = "";
                run.UpdatedAt = now;
            }
            await db.SaveChangesAsync(CancellationToken.None);
            return null;
        }, CancellationToken.None);
        if (refusal is null)
            logger.LogInformation("Step {StepId}: {Action} by {UserId}; the step is {State} now.", stepId, decision.Action, decision.UserId, answer.State);
        return refusal;
    }

    // ---- Writing -------------------------------------------------------------------------------

    /// <summary>
    /// Writes an answer, of the call or of a lookup, into a step that is in one of the given states, in one
    /// transaction with the entries, the hold and the marks it leads to.
    /// </summary>
    private async Task<StepProgress> WriteAnswerAsync(SettlementStepData step, SettlementRunData run, ISettlementBooking booking, Answer answer,
        SettlementStepState[] fromStates, bool leased, bool lateFind)
    {
        var written = await TransactAsync<StepProgress?>(async db =>
        {
        SettlementStepData? locked = null;
        foreach (var from in fromStates)
            locked ??= await LockAsync(db, step.Id, from, leased, CancellationToken.None);
        if (locked is null)
            return null;
        var now = await db.NowAsync(CancellationToken.None);
        var oldState = locked.State;
        locked.State = answer.State;
        locked.ExternalId = answer.ExternalId ?? locked.ExternalId;
        locked.RawStatus = answer.RawStatus ?? locked.RawStatus;
        locked.Sold = answer.Sold ?? locked.Sold;
        locked.Received = answer.Received ?? locked.Received;
        locked.Fee = answer.Fee ?? locked.Fee;
        locked.FeeAsset = answer.FeeAsset ?? locked.FeeAsset;
        locked.TxId = answer.TxId ?? locked.TxId;
        locked.Error = answer.Error;
        if (answer.State != SettlementStepState.Unknown)
            locked.AnsweredAt ??= now;
        locked.UpdatedAt = now;
        if (oldState != SettlementStepState.Sending)
            locked.LastLookupAt = now;
        if (answer.State != oldState)
        {
            locked.LookupCount = 0;
            locked.AbsentSeenAt = null;
        }
        locked.NextLookupAt = answer.State switch
        {
            SettlementStepState.Unknown => now,
            SettlementStepState.Accepted => now + FirstPoll(locked.Kind),
            _ => null
        };
        await db.SaveChangesAsync(CancellationToken.None);

        if (answer.State == SettlementStepState.Done || (answer.State == SettlementStepState.Failed && locked.Sold is > 0))
            await booking.BookAsync(db, run, locked, CancellationToken.None);
        // A run that waits for a person over this step waits no longer once a lookup ends the step: nothing
        // is left to decide. It is set back here, with the answer, and not told from the times of the two
        // rows afterwards: the booking above writes the run at this same time.
        if (!lateFind && answer.State is SettlementStepState.Done or SettlementStepState.Failed or SettlementStepState.Refused or SettlementStepState.NotSent)
            await db.SettlementRuns
                .Where(r => r.Id == run.Id && r.FinishedAt == null && r.State == SettlementRunState.NeedsPerson)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(r => r.State, SettlementRunState.Running)
                    .SetProperty(r => r.Reason, "")
                    .SetProperty(r => r.UpdatedAt, now), CancellationToken.None);
        // A transfer run gives its hold up once its withdrawal is taken: tracking it needs no hold.
        if (locked.Kind == SettlementStepKind.Withdraw && answer.State is SettlementStepState.Accepted or SettlementStepState.Done && !lateFind)
            await AccountLimits.ReleaseHoldAsync(db, run.HoldKey, AccountLimits.RunHolder(run.Id), CancellationToken.None);
        if (answer.KeyRefused)
            await db.Database.ExecuteSqlRawAsync(MarkKeyRefused, [run.AccountId], CancellationToken.None);
        if (lateFind)
            await db.Database.ExecuteSqlRawAsync(AddPause,
            [
                AccountService.NewId(), SettlementPauseData.AccountScope(run.AccountKey), nameof(SettlementPauseReason.LateResult),
                JsonConvert.SerializeObject(new { runId = run.Id, stepId = locked.Id, clientId = locked.ClientId, state = answer.State.ToString(), externalId = locked.ExternalId })
            ], CancellationToken.None);
        if (answer.RateLimited)
            await AccountLimits.NoteRateLimitedAsync(db, run.HoldKey, CancellationToken.None);
        else if (answer.State is not SettlementStepState.Unknown)
            await AccountLimits.NoteAnsweredAsync(db, run.HoldKey, CancellationToken.None);
        return new StepProgress
        {
            State = locked.State,
            NextAt = locked.NextLookupAt,
            NeedsPerson = NeedsPerson(locked, now),
            Note = locked.Error
        };
        }, CancellationToken.None);
        if (written is not null)
            return written;
        logger.LogWarning("Step {StepId}: the answer {State} was not written, because the step or its run changed meanwhile.", step.Id, answer.State);
        return await AgainAsync(step.Id, CancellationToken.None);
    }

    /// <summary>Sets when the step is looked at next, and what the last lookup left, guarded by the step's state and the lease.</summary>
    private async Task ScheduleAsync(SettlementStepData step, DateTimeOffset? next, bool countLookup, CancellationToken cancellationToken,
        DateTimeOffset? absentSeenAt = null, string? error = null, string? externalId = null, string? rawStatus = null)
    {
        await TransactAsync(async db =>
        {
        var locked = await LockAsync(db, step.Id, step.State, leased: true, CancellationToken.None);
        if (locked is null)
            return false;
        var now = await db.NowAsync(CancellationToken.None);
        locked.NextLookupAt = next;
        if (countLookup)
        {
            locked.LookupCount++;
            locked.LastLookupAt = now;
        }
        if (absentSeenAt is not null || step.State == SettlementStepState.Accepted)
            locked.AbsentSeenAt = absentSeenAt ?? locked.AbsentSeenAt;
        if (step.State == SettlementStepState.Accepted && absentSeenAt is null && countLookup && externalId is not null)
            locked.AbsentSeenAt = null;
        if (error is not null)
            locked.Error = error;
        if (externalId is not null)
            locked.ExternalId = externalId;
        if (rawStatus is not null)
            locked.RawStatus = rawStatus;
        locked.UpdatedAt = now;
        await db.SaveChangesAsync(CancellationToken.None);
        return true;
        }, CancellationToken.None);
    }

    /// <summary>The step stays <c>Planned</c> and is tried again later.</summary>
    private async Task<StepProgress> WaitAsync(SettlementStepData step, SettlementRunData run, string why, CancellationToken cancellationToken,
        DateTimeOffset? until = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var now = await db.NowAsync(CancellationToken.None);
        var next = until ?? now + RetryAfter;
        await db.SettlementSteps
            .Where(s => s.Id == step.Id && s.State == SettlementStepState.Planned && db.SettlementRuns.Any(r => r.Id == s.RunId && r.LeaseOwner == LeaseOwner))
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.NextLookupAt, next).SetProperty(s => s.UpdatedAt, now), CancellationToken.None);
        logger.LogInformation("Step {StepId} of run {RunId} waits: {Reason}", step.Id, run.Id, why);
        return new StepProgress { State = SettlementStepState.Planned, NextAt = next, Note = why };
    }

    /// <summary>A <c>Planned</c> step is not sent and never will be.</summary>
    private async Task<StepProgress> CancelAsync(SettlementStepData step, SettlementRunData run, string why, CancellationToken cancellationToken,
        Func<ExchangePayDbContext, Task>? alsoWrite = null, string? needsPerson = null)
    {
        var cancelled = await TransactAsync(async db =>
        {
            var locked = await LockAsync(db, step.Id, SettlementStepState.Planned, leased: true, CancellationToken.None);
            if (locked is null)
                return false;
            Cancel(locked, why, await db.NowAsync(CancellationToken.None));
            await db.SaveChangesAsync(CancellationToken.None);
            if (alsoWrite is not null)
                await alsoWrite(db);
            return true;
        }, CancellationToken.None);
        if (!cancelled)
            return await AgainAsync(step.Id, CancellationToken.None);
        logger.LogWarning("Step {StepId} of run {RunId} was not sent: {Reason}", step.Id, run.Id, why);
        return new StepProgress { State = SettlementStepState.Cancelled, Note = why, NeedsPerson = needsPerson };
    }

    /// <summary>
    /// The wallet holds less than the step would take. For a transfer back the run needs a person;
    /// otherwise the exchange account is paused, because the ledger says the funds are there.
    /// </summary>
    private Task<StepProgress> CancelForBalanceAsync(SettlementStepData step, SettlementRunData run, AccountData account,
        decimal balance, decimal required, CancellationToken cancellationToken)
    {
        if (step.Kind == SettlementStepKind.TransferToFunding)
            return CancelAsync(step, run, BalanceLowerText, cancellationToken,
                needsPerson: $"The trading wallet holds {balance} {step.Asset}, less than the {required} this run moved there.");
        var detail = JsonConvert.SerializeObject(new { asset = step.Asset, balance, claimed = required, exchange = account.Exchange, runId = run.Id, stepId = step.Id });
        return CancelAsync(step, run, BalanceLowerText, cancellationToken, db =>
            db.Database.ExecuteSqlRawAsync(AddPause,
                [AccountService.NewId(), SettlementPauseData.AccountScope(run.AccountKey), nameof(SettlementPauseReason.BalanceLowerThanLedger), detail],
                CancellationToken.None));
    }

    private static void Cancel(SettlementStepData step, string why, DateTimeOffset now)
    {
        step.State = SettlementStepState.Cancelled;
        step.Error = why;
        step.NextLookupAt = null;
        step.UpdatedAt = now;
    }

    /// <summary>
    /// Why the step may not be sent now, or null: the store's settings, the account's switches and its key,
    /// a pause, a shortfall of the pool. Holds the settings and the account row
    /// until the transaction ends, so a change of either waits for the step to be <c>Sending</c>.
    /// </summary>
    private static async Task<string?> WhyNotAllowedAsync(ExchangePayDbContext db, SettlementRunData run, SettlementStepKind kind,
        CancellationToken cancellationToken)
    {
        var json = (await db.Database.SqlQueryRaw<string>(ShareStoreSettings, run.StoreId).ToListAsync(cancellationToken)).FirstOrDefault();
        // What holds for the run's account: the store's switches, its exchange's or its own.
        var settings = SettlementSql.For(ExchangePayStoreSettings.Parse(json), run);
        if (!settings.Enabled)
            return "Settlement is switched off for this store.";
        if (kind == SettlementStepKind.Withdraw ? !settings.Forward : !settings.Convert)
            return kind == SettlementStepKind.Withdraw
                ? SettlementForwarding.ForwardingOffText(settings.SourceOf(SettingCatalog.Forward))
                : SettlementPlanner.ConversionOffText(settings.SourceOf(SettingCatalog.Convert));

        var account = (await db.Accounts.FromSqlRaw(ShareAccountRow, run.AccountId).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();
        if (account is null)
            return "The exchange account of this run no longer exists.";
        if (!account.Enabled)
            return "The exchange account is switched off.";
        if (account.MoneyKeyRefusedAt is not null)
            return "The exchange refused this account's key for a sale, a withdrawal or a transfer. Test the key first.";
        if (kind == SettlementStepKind.Withdraw ? !account.MayWithdraw : !account.MayTrade)
            return kind == SettlementStepKind.Withdraw ? "The exchange account may not withdraw." : "The exchange account may not sell.";

        var storeScope = SettlementPauseData.StoreScope(run.StoreId);
        var accountScope = SettlementPauseData.AccountScope(run.AccountKey);
        if (await db.SettlementPauses.AnyAsync(p => p.LiftedAt == null && (p.Scope == storeScope || p.Scope == accountScope), cancellationToken))
            return "Settlement is paused for this store or this exchange account.";
        if (await db.SettlementPools.AnyAsync(p => p.Id == run.PoolId && p.Shortfall > 0, cancellationToken))
            return "The pool has a shortfall to make up first.";
        return null;
    }

    private async Task<SettlementStepData?> LockAsync(ExchangePayDbContext db, string stepId, SettlementStepState state, bool leased,
        CancellationToken cancellationToken) =>
        (await (leased
            ? db.SettlementSteps.FromSqlRaw(LockLeasedStep, stepId, state.ToString(), LeaseOwner)
            : db.SettlementSteps.FromSqlRaw(LockStep, stepId, state.ToString())).ToListAsync(cancellationToken)).FirstOrDefault();

    private async Task<(SettlementStepData Step, SettlementRunData Run)> ReadAsync(string stepId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var step = await db.SettlementSteps.AsNoTracking().SingleAsync(s => s.Id == stepId, cancellationToken);
        var run = await db.SettlementRuns.AsNoTracking().SingleAsync(r => r.Id == step.RunId, cancellationToken);
        return (step, run);
    }

    /// <summary>Reads the step again and says where it stands.</summary>
    private async Task<StepProgress> AgainAsync(string stepId, CancellationToken cancellationToken)
    {
        var (step, run) = await ReadAsync(stepId, CancellationToken.None);
        if (run.LeaseOwner != LeaseOwner)
            return Lost(step);
        return await ProgressAsync(step, run, null, cancellationToken);
    }

    private async Task<StepProgress> ProgressAsync(SettlementStepData step, SettlementRunData run, DateTimeOffset? now, CancellationToken cancellationToken)
    {
        if (now is null)
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            now = await db.NowAsync(CancellationToken.None);
        }
        return new StepProgress
        {
            State = step.State,
            NextAt = step.NextLookupAt,
            NeedsPerson = NeedsPerson(step, now.Value),
            Note = step.Error
        };
    }

    private static StepProgress Lost(SettlementStepData step) =>
        new() { State = step.State, LeaseLost = true, Note = "Another server process holds the run." };

    // ---- The rules of time ---------------------------------------------------------------------

    /// <summary>Why a person has to look at a step now, or null.</summary>
    public static string? NeedsPerson(SettlementStepData step, DateTimeOffset now)
    {
        if (step.RequestedAt is not { } requestedAt)
            return null;
        return step.State switch
        {
            SettlementStepState.Unknown when BalanceObjected(step) => step.Error,
            SettlementStepState.Unknown when now > step.LookupUntil => LookupsEndedText,
            SettlementStepState.Unknown when now >= requestedAt + UnknownNeedsPersonAfter => UnknownNeedsPersonText,
            SettlementStepState.Accepted when step.Kind == SettlementStepKind.Sell && now >= requestedAt + TimeSpan.FromMinutes(30) => SaleOpenText,
            SettlementStepState.Accepted when step.Kind is SettlementStepKind.TransferToTrading or SettlementStepKind.TransferToFunding &&
                                              now >= requestedAt + TimeSpan.FromMinutes(10) => TransferOpenText,
            SettlementStepState.Accepted when step.Kind == SettlementStepKind.Withdraw && now >= requestedAt + TimeSpan.FromHours(24) => WithdrawalPendingText,
            SettlementStepState.Accepted when step.Kind == SettlementStepKind.Withdraw && step.AbsentSeenAt is { } absent &&
                                              now >= absent + TimeSpan.FromHours(1) => WithdrawalNotListedText,
            _ => null
        };
    }

    /// <summary>The first poll of a request the exchange took and has not ended.</summary>
    internal static TimeSpan FirstPoll(SettlementStepKind kind) =>
        kind == SettlementStepKind.Withdraw ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(1);

    /// <summary>
    /// When to look at a step again after the <paramref name="count"/>th lookup or poll in its state,
    /// made at <paramref name="now"/>.
    /// </summary>
    internal static DateTimeOffset? NextLookup(SettlementStepData step, DateTimeOffset now, int count)
    {
        var requestedAt = step.RequestedAt ?? now;
        if (step.State == SettlementStepState.Unknown)
        {
            TimeSpan[] first = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];
            var gap = count <= first.Length ? first[count - 1]
                : now < requestedAt + TimeSpan.FromMinutes(10) ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(10);
            // The last lookup is made a little before the end, so that it is still inside it.
            var last = (step.LookupUntil ?? requestedAt + LookupSpan) - TimeSpan.FromSeconds(30);
            return now >= last ? null : Min(now + gap, last);
        }
        return step.Kind switch
        {
            SettlementStepKind.Sell => now + (now >= requestedAt + TimeSpan.FromMinutes(30) ? TimeSpan.FromMinutes(10)
                : count switch { 1 => TimeSpan.FromSeconds(1), 2 => TimeSpan.FromSeconds(3), _ => TimeSpan.FromSeconds(10) }),
            SettlementStepKind.Withdraw => now + (now >= requestedAt + TimeSpan.FromHours(24) ? TimeSpan.FromHours(1)
                : count switch { 1 => TimeSpan.FromSeconds(30), 2 => TimeSpan.FromMinutes(1), 3 => TimeSpan.FromMinutes(3), _ => TimeSpan.FromMinutes(10) }),
            _ => now + (now >= requestedAt + TimeSpan.FromMinutes(10) ? TimeSpan.FromMinutes(10)
                : count switch { 1 => TimeSpan.FromSeconds(1), 2 => TimeSpan.FromSeconds(3), 3 => TimeSpan.FromSeconds(5), _ => TimeSpan.FromSeconds(30) })
        };
    }

    /// <summary>The last lookup of a step settled as not sent, shortly before its lookups end.</summary>
    internal static DateTimeOffset? LastLateLookup(SettlementStepData step, DateTimeOffset now) =>
        step.LookupUntil is { } until && until - LastLateLookupBefore > now ? until - LastLateLookupBefore : null;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    // ---- The exchange --------------------------------------------------------------------------

    /// <summary>True for an <c>Unknown</c> step two lookups did not find and the balance spoke against: a person decides, and no lookup counts again.</summary>
    public static bool BalanceObjected(SettlementStepData step) => step.Error is BalanceObjectsText or DepositsHideText;

    /// <summary>True for a step that takes from the wallet deposits arrive in and withdrawals leave from.</summary>
    private static bool TakesFromFunding(SettlementStepData step) =>
        step.Kind is SettlementStepKind.Withdraw or SettlementStepKind.TransferToTrading;

    /// <summary>Whether a deposit credited to the account raises the balance <see cref="ReadBalanceAsync"/> reads for the step.</summary>
    internal static bool DepositsReachWallet(ISpotTrading client, SettlementStepData step) =>
        TakesFromFunding(step) || !client.HasSeparateTradingWallet;

    /// <summary>The balance of the wallet the step takes from.</summary>
    internal static async Task<decimal> ReadBalanceAsync(IExchangeClient client, SettlementStepData step, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<string> assets = [step.Asset];
        var balances = TakesFromFunding(step)
            ? await client.GetBalancesAsync(assets, cancellationToken)
            : await client.GetTradingBalancesAsync(assets, cancellationToken);
        return balances.Where(b => string.Equals(b.Asset, step.Asset, StringComparison.OrdinalIgnoreCase)).Sum(b => b.Available);
    }

    /// <summary>True unless the exchange is known to take the fee out of the amount.</summary>
    private static bool FeeOnTop(AccountData account) =>
        ExchangeRegistry.Find(account.Exchange)?.WithdrawFeeMode != WithdrawFeeMode.FromAmount;

    /// <summary>Looks a step up: by the exchange's id once there is one, otherwise by its client id. Null when the exchange proves it has no such request.</summary>
    private async Task<Answer?> LookUpAsync(IExchangeClient client, SettlementStepData step, SettlementRunData run, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(CallLimit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        return step.Kind switch
        {
            SettlementStepKind.Sell => await client.GetOrderAsync(MarketOf(step, run), step.ExternalId, step.ClientId, linked.Token) is { } order
                ? FromOrder(order, unknownIsAccepted: true) : null,
            SettlementStepKind.Withdraw => await client.GetWithdrawalAsync(step.ExternalId, step.ClientId, step.Asset, linked.Token) is { } withdrawal
                ? FromWithdrawalStatus(withdrawal) : null,
            _ => await client.GetTransferAsync(step.ExternalId, step.ClientId, step.Asset, linked.Token) is { } transfer
                ? FromTransfer(transfer, unknownIsAccepted: true) : null
        };
    }

    private static SpotMarket MarketOf(SettlementStepData step, SettlementRunData run) => new()
    {
        Symbol = step.Market ?? throw new InvalidOperationException("A sale step has no market."),
        Base = step.Asset,
        Quote = run.TargetAsset ?? throw new InvalidOperationException("A sale run has no target asset.")
    };

    // ---- Answers -------------------------------------------------------------------------------

    /// <summary>What the move to <c>Sending</c> came to.</summary>
    private enum Move { Sending, LeaseLost, Wait, Again, Cancelled }

    /// <summary>What an answer, of a call or of a lookup, makes of a step.</summary>
    internal sealed record Answer
    {
        public required SettlementStepState State { get; init; }
        public string? ExternalId { get; init; }
        public string? RawStatus { get; init; }
        public decimal? Sold { get; init; }
        public decimal? Received { get; init; }
        public decimal? Fee { get; init; }
        public string? FeeAsset { get; init; }
        public string? TxId { get; init; }
        public string? Error { get; init; }
        /// <summary>The exchange refused the key for a request that moves money.</summary>
        public bool KeyRefused { get; init; }
        public bool RateLimited { get; init; }
        public Exception? Exception { get; init; }

        public static Answer Unknown(string why) => new() { State = SettlementStepState.Unknown, Error = why };
    }

    /// <summary>
    /// True for the answer of a lookup by the exchange's own id that says the exchange's list does not show
    /// the request (<see cref="ExchangeLookup.NotListed"/>). An adapter gives such an answer in place of
    /// "no such request", because the id says that the exchange once took it. For a request that is followed
    /// it means "keep asking"; for one a person settled as not sent it is not the request turning up.
    /// </summary>
    internal static bool SaysNotListed(Answer answer) =>
        answer is { State: SettlementStepState.Unknown or SettlementStepState.Accepted, RawStatus: ExchangeLookup.NotListed };

    internal static Answer FromOrder(SpotOrderResult order, bool unknownIsAccepted) => new()
    {
        State = order.State switch
        {
            SpotOrderState.Done => SettlementStepState.Done,
            SpotOrderState.Failed => SettlementStepState.Failed,
            _ => SettlementStepState.Accepted
        },
        ExternalId = order.OrderId,
        RawStatus = order.RawStatus,
        Sold = order.Sold,
        Received = order.Received,
        Fee = order.Fee,
        FeeAsset = order.FeeAsset
    };

    internal static Answer FromWithdrawal(WithdrawalResult result) => new()
    {
        State = SettlementStepState.Accepted,
        ExternalId = result.WithdrawalId
    };

    internal static Answer FromWithdrawalStatus(WithdrawalStatus status) => new()
    {
        State = status.State switch
        {
            WithdrawalState.Completed => SettlementStepState.Done,
            WithdrawalState.Failed => SettlementStepState.Failed,
            WithdrawalState.Pending => SettlementStepState.Accepted,
            // Listed in a state nobody can read: it settles nothing.
            _ => SettlementStepState.Unknown
        },
        ExternalId = status.WithdrawalId,
        RawStatus = status.RawStatus,
        Fee = status.Fee,
        Received = status.State == WithdrawalState.Completed ? status.Amount : null,
        TxId = status.TxId
    };

    /// <param name="unknownIsAccepted">
    /// Ignored for a transfer: <see cref="WalletTransferState.Unknown"/> settles nothing, as a call's answer
    /// and as a lookup's.
    /// </param>
    internal static Answer FromTransfer(WalletTransferResult result, bool unknownIsAccepted) => new()
    {
        State = result.State switch
        {
            WalletTransferState.Done => SettlementStepState.Done,
            WalletTransferState.Failed => SettlementStepState.Failed,
            WalletTransferState.Pending => SettlementStepState.Accepted,
            _ => SettlementStepState.Unknown
        },
        ExternalId = result.TransferId,
        RawStatus = result.State.ToString(),
        Error = result.State == WalletTransferState.Unknown ? "The exchange can't tell whether the transfer happened." : null
    };

    /// <summary>
    /// Only a refusal proves that nothing happened; everything else that is not a returned result leaves
    /// the outcome open.
    /// </summary>
    internal static Answer FromException(Exception exception)
    {
        var api = exception as ExchangeApiException;
        if (ExchangeApiException.IsRefusal(exception))
            return new Answer
            {
                State = SettlementStepState.Refused,
                Error = ErrorText.Redact(api!.ExchangeMessage, null),
                RawStatus = api.Code,
                KeyRefused = api.IsAuthenticationError,
                RateLimited = api.IsRateLimited
            };
        return new Answer
        {
            State = SettlementStepState.Unknown,
            // Told as every other error is: an exchange's own words as they are, and of anything else only
            // its kind. What a framework's exception says can name the request it failed on, and this text is
            // stored with the step and shown on its page.
            Error = ErrorText.Describe(exception),
            RateLimited = api?.IsRateLimited == true,
            Exception = exception
        };
    }
}
