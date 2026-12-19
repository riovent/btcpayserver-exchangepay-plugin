using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Presenters;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Catalog;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Okx;
using ExchangePay.Core.Sweeping;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// Forwarding: a receiving account's pool of the target asset goes to the
/// store's main account. Most scenarios here are of a store that confirms addresses: nothing goes to an
/// address a person has not confirmed; a confirmed address first takes only the proof; the proof's arrival
/// makes it proven; then ordinary transfers follow, one at a time. The scenarios of a store that uses an
/// address as it was read are in their own section. The pretend exchanges never reach a real one, and the
/// ledger's two rules hold after every scenario.
/// </summary>
public sealed partial class SettlementForwardingTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-forward";
    private const string User = "user-1";
    private const string S = ExchangePayConstants.DatabaseSchema;

    private sealed record Setup(TestHost Host, TestAccount Account, TestAccount Main)
    {
        public FakeMoneyDesk Money => Account.Exchange.Money;
        public SettlementWorker Worker => Host.Get<SettlementWorker>();
        public SettlementDecisions Decisions => Host.Get<SettlementDecisions>();
    }

    /// <summary>
    /// A store whose receiving account may withdraw USDT over two networks, and a main account that takes
    /// USDT over both. The settlement forwards and a person confirms addresses, unless
    /// <paramref name="change"/> says otherwise; nothing is in the pools yet.
    /// </summary>
    private async Task<Setup> SetupAsync(Action<SettlementSettings>? change = null, string exchange = "okx",
        Action<FakeExchange>? source = null, Action<FakeExchange>? main = null, string mainExchange = "binance")
    {
        await database.ExecuteAsync($"TRUNCATE \"{S}\".\"SettlementDestinations\", \"{S}\".\"SettlementRuns\" CASCADE");
        var host = await TestHost.CreateAsync(database);
        await SyncAsync(host);
        host.Stores.Put(new BTCPayServer.Data.StoreData { Id = Store });
        var account = await host.AddAccountAsync(Store, exchange, configure: fake =>
        {
            fake.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2);
            fake.Offer("USDT", "ethereum", "ETH", withdrawFee: 3m, withdrawMin: 10m, withdrawPrecision: 2);
            fake.SupportsWithdrawal = true;
            fake.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = true, IpRestricted = true };
            source?.Invoke(fake);
        });
        var mainAccount = await host.AddAccountAsync(Store, mainExchange, role: AccountRole.Main, configure: fake =>
        {
            fake.Offer("USDT", "tron", "TRX", minDeposit: 1m);
            fake.Offer("USDT", "ethereum", "ETH", minDeposit: 1m);
            fake.Permissions = new() { CanRead = true, CanTrade = false, CanWithdraw = false, IpRestricted = true };
            main?.Invoke(fake);
        });
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayWithdraw\" = true WHERE \"Id\" = '{account.Id}'");
        account.Exchange.Money.Database = database;
        var settings = new SettlementSettings
        {
            Enabled = true, Forward = true, MainAccountId = mainAccount.Id, TargetAsset = "USDT", ForwardMaxFeePercent = 50m,
            ForwardAddressConfirmation = AddressConfirmation.Manual
        };
        change?.Invoke(settings);
        Assert.Empty(await host.Get<SettlementLedger>().SaveSettingsAsync(Store, settings, User));
        host.Advance(TimeSpan.FromSeconds(1));
        return new Setup(host, account, mainAccount);
    }

    private static List<FakeMoneyRequest> Withdrawals(Setup setup) => setup.Money.Requests.Where(r => r.Kind == "withdraw").ToList();

    private Task<DateTimeOffset> DbNowAsync() =>
        database.ScalarAsync<DateTime>("SELECT now()").ContinueWith(t => new DateTimeOffset(DateTime.SpecifyKind(t.Result, DateTimeKind.Utc)));

    private async Task SyncAsync(TestHost host) =>
        host.Time.Now = new DateTimeOffset(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    private static async Task PaidAsync(Setup setup, string id, decimal amount)
    {
        var host = setup.Host;
        var invoiceId = "inv-" + id;
        host.OpenInvoice(Store, invoiceId);
        setup.Account.Exchange.Put(host.Deposit(id, amount));
        await host.Reader.ReadAsync(new HistoryRead(setup.Account.AccountKey, host.Now.AddHours(-1), host.Now, ["USDT"]));
        var row = await host.DepositAsync(id);
        var result = await host.DepositDecisions.AssignDepositAsync(Store, row.Id, invoiceId);
        Assert.True(result.Ok, result.Error);
        setup.Money.SetBalance("USDT", setup.Money.Balance("USDT") + amount);
    }

    private async Task PassAsync(Setup setup)
    {
        await SyncAsync(setup.Host);
        // The arrivals are read at most every two minutes; a test does not wait for them.
        setup.Host.Get<SettlementArrivals>().ReadAgain();
        await setup.Worker.PassAsync();
    }

    private async Task DueAsync() =>
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"PlanAfter\" = now() - interval '1 second' WHERE \"Available\" > 0");

    private async Task<SettlementPoolData> PoolAsync(Setup setup)
    {
        await using var db = database.CreateContext();
        return await db.SettlementPools.AsNoTracking().SingleAsync(p => p.StoreId == Store && p.AccountKey == setup.Account.AccountKey && p.Asset == "USDT");
    }

    private async Task<List<SettlementRunData>> RunsAsync()
    {
        await using var db = database.CreateContext();
        return await db.SettlementRuns.AsNoTracking().OrderBy(r => r.CreatedAt).ToListAsync();
    }

    private async Task<SettlementRunData> RunAsync(string id)
    {
        await using var db = database.CreateContext();
        return await db.SettlementRuns.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    private async Task<List<SettlementStepData>> StepsAsync(string runId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementSteps.AsNoTracking().Where(s => s.RunId == runId).OrderBy(s => s.Seq).ToListAsync();
    }

    /// <summary>The store's destinations over a network: every network a transfer may take is read, tron is the cheapest.</summary>
    private async Task<List<SettlementDestinationData>> DestinationsAsync(string network = "tron")
    {
        await using var db = database.CreateContext();
        return await db.SettlementDestinations.AsNoTracking().Where(d => d.StoreId == Store && d.NetworkId == network).OrderBy(d => d.ReadAt).ToListAsync();
    }

    private async Task<List<SettlementEntryData>> EntriesAsync(string poolId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementEntries.AsNoTracking().Where(e => e.PoolId == poolId).OrderBy(e => e.Id).ToListAsync();
    }

    private async Task<List<DecisionData>> DecisionsAsync(string action)
    {
        await using var db = database.CreateContext();
        return await db.Decisions.AsNoTracking().Where(d => d.StoreId == Store && d.Action == action).ToListAsync();
    }

    /// <summary>The ledger's two rules, and no finished run that still holds a reservation.</summary>
    private async Task AssertInvariantsAsync()
    {
        await using var db = database.CreateContext();
        foreach (var pool in await db.SettlementPools.AsNoTracking().ToListAsync())
        {
            var sum = await db.SettlementEntries.Where(e => e.PoolId == pool.Id).SumAsync(e => e.Amount);
            Assert.Equal(sum, pool.Available + pool.Reserved - pool.Shortfall);
            Assert.True(pool.Available >= 0 && pool.Reserved >= 0 && pool.Shortfall >= 0);
        }
        Assert.Empty(await db.SettlementRuns.Where(r => r.FinishedAt != null && r.ReservedAmount != 0m).ToListAsync());
    }

    /// <summary>The withdrawal the exchange took is now done, with a transaction id and a fee.</summary>
    private static void Done(Setup setup, SettlementStepData step, string txId, decimal fee) =>
        setup.Money.Change(step.ClientId!, r =>
        {
            r.WithdrawalState = WithdrawalState.Completed;
            r.TxId = txId;
            r.Fee = fee;
        });

    private async Task FollowAsync(Setup setup, SettlementStepData step)
    {
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"NextLookupAt\" = now() - interval '1 second' WHERE \"Id\" = '{step.Id}'");
        await PassAsync(setup);
    }

    private static DepositRecord Arrival(string id, decimal amount, DateTimeOffset at, string? txId = null, string? address = null,
        DepositState state = DepositState.Settled) => new()
    {
        DepositId = id,
        Asset = "USDT",
        NetworkId = "tron",
        Chain = "TRX",
        Amount = amount,
        State = state,
        RawStatus = state.ToString(),
        TxId = txId,
        Address = address,
        Timestamp = at
    };

    /// <summary>The first destination is read and confirmed, its proof sent, taken, done and arrived: the destination is proven.</summary>
    private async Task<SettlementDestinationData> ProvenAsync(Setup setup)
    {
        await PaidAsync(setup, "dep-proof", 100m);
        await PassAsync(setup);
        var read = Assert.Single(await DestinationsAsync());
        Assert.True((await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id)).Written);
        await PassAsync(setup);
        var proof = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(proof.Id));
        Done(setup, step, "tx-proof", 1m);
        await FollowAsync(setup, step);
        setup.Main.Exchange.Put(Arrival("arr-proof", 5m, setup.Host.Now, txId: "tx-proof"));
        await PassAsync(setup);
        return (await DestinationsAsync()).Single(d => d.Id == read.Id);
    }

    // ---- Nothing to an unconfirmed address -----------------------------------------------------

    [Fact]
    public async Task Nothing_is_sent_to_an_address_that_was_only_read_and_the_pool_says_it_waits_for_confirmation()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 100m);

        await PassAsync(setup);

        Assert.Empty(await RunsAsync());
        var destination = Assert.Single(await DestinationsAsync());
        Assert.Equal((DestinationState.Read, "tron", setup.Main.AccountKey), (SettlementForwarding.StateOf(destination), destination.NetworkId, destination.MainAccountKey));
        Assert.Equal("addr-" + setup.Main.Exchange.Uid!.ToLowerInvariant() + "-usdt-trx", destination.Address);
        var pool = await PoolAsync(setup);
        Assert.Equal(100m, pool.Available);
        Assert.Contains("The main account's address of USDT on tron was read", pool.PlanNote);
        Assert.Empty(Withdrawals(setup));

        // Planned again, the address is still only read: still nothing.
        await DueAsync();
        await PassAsync(setup);
        Assert.Empty(await RunsAsync());
        Assert.Contains("The address on tron (fee 1) waits for you to confirm it.", (await PoolAsync(setup)).PlanNote);
        Assert.Single(await DestinationsAsync());
        await AssertInvariantsAsync();
    }

    // ---- The proof, then ordinary transfers ----------------------------------------------------

    [Fact]
    public async Task A_confirmed_address_takes_only_the_proof_and_its_arrival_makes_it_proven_then_the_rest_follows()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var read = Assert.Single(await DestinationsAsync());

        var confirmed = await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id);
        Assert.True(confirmed.Written, confirmed.Refusal);
        var destination = Assert.Single(await DestinationsAsync());
        // The default proof: the larger of the withdrawal minimum (5) and the main account's deposit minimum plus the fee (2).
        Assert.Equal((DestinationState.Confirmed, 5m, User), (SettlementForwarding.StateOf(destination), destination.ProofAmount, destination.ConfirmedBy));
        Assert.Single(await DecisionsAsync(SettlementDecisions.ConfirmDestinationAction));

        await PassAsync(setup);
        var proof = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunKind.Forward, true, 5m, read.Id), (proof.Kind, proof.IsProof, proof.Amount, proof.DestinationId));
        var step = Assert.Single(await StepsAsync(proof.Id));
        Assert.Equal((SettlementStepKind.Withdraw, read.Address, 5m, 1m), (step.Kind, step.Address, step.Amount, step.PlannedFee));
        Assert.Equal(proof.Id, (await DestinationsAsync()).Single().ProofRunId);
        var pool = await PoolAsync(setup);
        Assert.Equal((94m, 6m), (pool.Available, pool.Reserved));
        Assert.Equal(SettlementStepState.Accepted, step.State);
        Assert.Equal(ArrivalState.Waiting, (await RunAsync(proof.Id)).ArrivalState);

        // While the proof is on its way nothing else goes.
        await DueAsync();
        await PassAsync(setup);
        Assert.Single(await RunsAsync());

        Done(setup, step, "tx-proof", 1m);
        await FollowAsync(setup, step);
        var ended = await RunAsync(proof.Id);
        Assert.Equal((SettlementRunState.Done, 0m, ArrivalState.Waiting), (ended.State, ended.ReservedAmount, ended.ArrivalState));
        pool = await PoolAsync(setup);
        Assert.Equal((94m, 0m), (pool.Available, pool.Reserved));

        // Not arrived yet: still not proven, and nothing else is planned.
        await DueAsync();
        await PassAsync(setup);
        Assert.Single(await RunsAsync());
        Assert.Equal(DestinationState.Confirmed, SettlementForwarding.StateOf((await DestinationsAsync()).Single()));

        // The deposit at the main account carries the withdrawal's transaction id.
        setup.Main.Exchange.Put(Arrival("arr-1", 5m, setup.Host.Now, txId: "tx-proof"));
        await PassAsync(setup);
        var arrived = await RunAsync(proof.Id);
        Assert.Equal((ArrivalState.Arrived, "arr-1", 5m), (arrived.ArrivalState, arrived.ArrivalDepositId, arrived.ArrivedAmount));
        destination = (await DestinationsAsync()).Single();
        Assert.Equal(DestinationState.Proven, SettlementForwarding.StateOf(destination));

        // The pool was planned again on the arrival: the rest goes over the cheapest network.
        await PassAsync(setup);
        var runs = await RunsAsync();
        Assert.Equal(2, runs.Count);
        var rest = runs[1];
        Assert.False(rest.IsProof);
        Assert.Equal(93m, rest.Amount);
        Assert.Equal(94m, rest.ReservedAmount);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_transfer_that_waits_for_a_person_over_its_pending_withdrawal_goes_on_when_the_exchange_reports_it_done()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        Assert.True((await setup.Decisions.ConfirmDestinationAsync(Store, User, Assert.Single(await DestinationsAsync()).Id)).Written);
        await PassAsync(setup);
        var proof = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(proof.Id));
        Assert.Equal(SettlementStepState.Accepted, step.State);

        // A day later the exchange still lists the withdrawal as pending: the run asks for a person.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"RequestedAt\" = \"RequestedAt\" - interval '25 hours' WHERE \"Id\" = '{step.Id}'");
        await FollowAsync(setup, step);
        Assert.Equal((SettlementRunState.NeedsPerson, MoneyRequests.WithdrawalPendingText), ((await RunAsync(proof.Id)).State, (await RunAsync(proof.Id)).Reason));

        // Then the exchange reports it done. Nobody has to decide anything: the run ends by itself.
        Done(setup, step, "tx-proof", 1m);
        await FollowAsync(setup, step);
        await PassAsync(setup);
        var ended = await RunAsync(proof.Id);
        Assert.Equal((SettlementRunState.Done, 0m, ArrivalState.Waiting), (ended.State, ended.ReservedAmount, ended.ArrivalState));
        Assert.Empty(await DecisionsAsync(SettlementDecisions.StepHappenedAction));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_proof_amount_given_by_the_person_is_kept_and_one_below_zero_is_refused()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var read = Assert.Single(await DestinationsAsync());

        Assert.Equal(SettlementDecisions.ProofAmountText, (await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id, -1m)).Refusal);
        Assert.True((await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id, 7m)).Written);
        Assert.Equal(7m, (await DestinationsAsync()).Single().ProofAmount);
        // Confirmed once: a second confirmation is refused.
        Assert.Equal(SettlementDecisions.DestinationNotReadText, (await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id)).Refusal);

        await PassAsync(setup);
        var proof = Assert.Single(await RunsAsync());
        Assert.Equal((true, 7m, 8m), (proof.IsProof, proof.Amount, proof.ReservedAmount));
        await AssertInvariantsAsync();
    }

    // ---- Addresses that must not take money ----------------------------------------------------

    [Fact]
    public async Task An_address_a_receiving_account_was_given_cannot_be_confirmed_and_is_suspended()
    {
        string? shared = null;
        var setup = await SetupAsync(main: fake => fake.AddressFor = (asset, chain) => new DepositAddress { Asset = asset, Address = shared ?? "main-own", Chain = chain, NetworkId = "tron" });
        await PaidAsync(setup, "dep-1", 100m);
        // The receiving account was given this address for payments.
        shared = "shared-address";
        await PassAsync(setup);
        var read = Assert.Single(await DestinationsAsync());
        await database.ExecuteAsync(
            $"INSERT INTO \"{S}\".\"AddressCache\" (\"AccountId\", \"Asset\", \"Chain\", \"NetworkId\", \"Address\", \"Memo\", \"FetchedAt\") " +
            $"VALUES ('{setup.Account.Id}', 'USDT', 'TRX', 'tron', 'shared-address', NULL, now())");

        var refused = await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id);

        Assert.Equal(SettlementForwarding.ReceiverAddressText, refused.Refusal);
        var suspended = Assert.Single(await DestinationsAsync());
        Assert.Equal((DestinationState.Suspended, SettlementForwarding.ReceiverAddressText), (SettlementForwarding.StateOf(suspended), suspended.SuspendedReason));
        await PassAsync(setup);
        Assert.Empty(await RunsAsync());
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task An_address_the_exchange_changed_suspends_the_destination_and_a_person_replaces_it()
    {
        var address = "first-address";
        var setup = await SetupAsync(main: fake => fake.AddressFor = (asset, chain) => new DepositAddress { Asset = asset, Address = address, Chain = chain, NetworkId = "tron" });
        var proven = await ProvenAsync(setup);
        Assert.Equal(DestinationState.Proven, SettlementForwarding.StateOf(proven));
        // The address was read more than an hour ago; the exchange now gives another one.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementDestinations\" SET \"ReadAt\" = now() - interval '2 hours'");
        address = "second-address";
        var before = (await RunsAsync()).Count;

        await DueAsync();
        await PassAsync(setup);

        Assert.Equal(before, (await RunsAsync()).Count);
        var suspended = (await DestinationsAsync()).Single(d => d.Id == proven.Id);
        Assert.Equal((DestinationState.Suspended, SettlementForwarding.AddressChangedText), (SettlementForwarding.StateOf(suspended), suspended.SuspendedReason));

        var replaced = await setup.Decisions.ReplaceDestinationAsync(Store, User, suspended.Id);
        Assert.True(replaced.Written, replaced.Refusal);
        var all = await DestinationsAsync();
        Assert.Equal(DestinationState.Replaced, SettlementForwarding.StateOf(all.Single(d => d.Id == proven.Id)));
        var fresh = all.Single(d => d.Id != proven.Id);
        Assert.Equal((DestinationState.Read, "second-address"), (SettlementForwarding.StateOf(fresh), fresh.Address));
        // A destination that is fine cannot be replaced.
        Assert.Equal(SettlementDecisions.NotReplaceableText, (await setup.Decisions.ReplaceDestinationAsync(Store, User, fresh.Id)).Refusal);
        await AssertInvariantsAsync();
    }

    // ---- Routes and limits ---------------------------------------------------------------------

    [Fact]
    public async Task The_networks_of_the_account_decide_the_route_in_their_order()
    {
        var setup = await SetupAsync();
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"ForwardNetworks\" = '[\"ethereum\"]' WHERE \"Id\" = '{setup.Account.Id}'");
        await PaidAsync(setup, "dep-1", 100m);

        await PassAsync(setup);

        Assert.Empty(await DestinationsAsync());
        var read = Assert.Single(await DestinationsAsync("ethereum"));
        Assert.Equal("ethereum", read.NetworkId);
    }

    [Fact]
    public async Task A_fee_that_rose_before_sending_ends_the_transfer_without_sending()
    {
        var setup = await SetupAsync();
        await ProvenAsync(setup);
        var withdrawals = Withdrawals(setup).Count;
        // The next transfer is planned with the fee of 1 and waits for a person to approve it.
        var settings = (await setup.Host.Settings.GetAsync(Store)).Settlement;
        settings.ForwardApproval = ForwardApproval.Manual;
        Assert.Empty(await setup.Host.Get<SettlementLedger>().SaveSettingsAsync(Store, settings, User));
        await DueAsync();
        await PassAsync(setup);
        var waiting = (await RunsAsync()).Single(r => !r.IsProof);
        Assert.Equal((SettlementRunState.AwaitingApproval, 93m, 94m), (waiting.State, waiting.Amount, waiting.ReservedAmount));
        // Approved an hour later, when the exchange asks 2: the networks are read again before sending.
        Assert.True((await setup.Decisions.ApproveForwardAsync(Store, User, waiting.Id, waiting.UpdatedAt)).Written);
        setup.Account.Exchange.ClearNetworks()
            .Offer("USDT", "tron", "TRX", withdrawFee: 2m, withdrawMin: 5m, withdrawPrecision: 2)
            .Offer("USDT", "ethereum", "ETH", withdrawFee: 3m, withdrawMin: 10m, withdrawPrecision: 2);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"CatalogueAt\" = now() - interval '1 hour' WHERE \"Id\" = '{setup.Account.Id}'");

        await PassAsync(setup);

        Assert.Equal(withdrawals, Withdrawals(setup).Count);
        var ended = await RunAsync(waiting.Id);
        Assert.NotEqual(SettlementRunState.Done, ended.State);
        Assert.Equal(0m, ended.ReservedAmount);
        await AssertInvariantsAsync();
    }

    // ---- Approval ------------------------------------------------------------------------------

    [Fact]
    public async Task With_manual_approval_a_transfer_waits_and_a_person_approves_or_declines_it()
    {
        var setup = await SetupAsync(s => s.ForwardApproval = ForwardApproval.Manual);
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var read = Assert.Single(await DestinationsAsync());
        Assert.True((await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id)).Written);

        await PassAsync(setup);
        var waiting = Assert.Single(await RunsAsync());
        Assert.Equal(SettlementRunState.AwaitingApproval, waiting.State);
        Assert.Empty(Withdrawals(setup));

        var declined = await setup.Decisions.DeclineForwardAsync(Store, User, waiting.Id, waiting.UpdatedAt);
        Assert.True(declined.Written, declined.Refusal);
        var cancelled = await RunAsync(waiting.Id);
        Assert.Equal((SettlementRunState.Cancelled, SettlementDecisions.DeclinedText, 0m), (cancelled.State, cancelled.Reason, cancelled.ReservedAmount));
        var pool = await PoolAsync(setup);
        Assert.Equal((100m, 0m), (pool.Available, pool.Reserved));
        Assert.Null((await DestinationsAsync()).Single().ProofRunId);
        // A stale or second answer is refused.
        Assert.False((await setup.Decisions.ApproveForwardAsync(Store, User, waiting.Id, waiting.UpdatedAt)).Written);

        await DueAsync();
        await PassAsync(setup);
        var again = (await RunsAsync()).Single(r => r.FinishedAt == null);
        Assert.Equal(SettlementRunState.AwaitingApproval, again.State);
        var approved = await setup.Decisions.ApproveForwardAsync(Store, User, again.Id, again.UpdatedAt);
        Assert.True(approved.Written, approved.Refusal);
        Assert.Equal(User, (await RunAsync(again.Id)).ApprovedBy);
        await PassAsync(setup);
        Assert.Single(Withdrawals(setup));
        await AssertInvariantsAsync();
    }

    // ---- Entries by fee mode -------------------------------------------------------------------

    [Theory]
    [InlineData("okx", 0.5, 93, 0.5, -93, -0.5)]    // On top, the fee lower than planned: the rest of the planned fee returns.
    [InlineData("okx", 1.5, 93, 0, -93, -1)]        // On top, the fee higher than planned and nothing left to take: what was planned is booked.
    [InlineData("whitebit", 1, 94, 1, -94, 0)]      // From the amount: the fee was in the amount, the planned fee returns.
    public async Task A_done_transfer_is_booked_by_how_its_exchange_takes_the_fee(string exchange, decimal fee, decimal amount, decimal credited,
        decimal forwardOut, decimal feeEntry)
    {
        var setup = await SetupAsync(exchange: exchange);
        await ProvenAsync(setup);
        await PassAsync(setup);
        var transfer = (await RunsAsync()).Single(r => !r.IsProof);
        Assert.Equal(amount, transfer.Amount);
        var step = Assert.Single(await StepsAsync(transfer.Id));

        Done(setup, step, "tx-2", fee);
        await FollowAsync(setup, step);

        var pool = await PoolAsync(setup);
        var entries = (await EntriesAsync(pool.Id)).Where(e => e.StepId == step.Id).ToList();
        Assert.Equal(forwardOut, entries.Single(e => e.Kind == SettlementEntryKind.ForwardOut).Amount);
        Assert.Equal(feeEntry, entries.Where(e => e.Kind == SettlementEntryKind.WithdrawFee).Sum(e => e.Amount));
        Assert.Equal(credited, pool.Available);
        Assert.Equal(SettlementRunState.Done, (await RunAsync(transfer.Id)).State);
        await AssertInvariantsAsync();
    }

    // ---- Arrivals ------------------------------------------------------------------------------

    [Fact]
    public async Task Without_a_transaction_id_one_deposit_of_the_amount_matches_and_two_match_nothing()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        Assert.True((await setup.Decisions.ConfirmDestinationAsync(Store, User, (await DestinationsAsync()).Single().Id)).Written);
        await PassAsync(setup);
        var proof = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(proof.Id));
        Done(setup, step, "", 1m);
        await FollowAsync(setup, step);

        // Two deposits of the same amount: neither is taken.
        setup.Main.Exchange.Put(Arrival("arr-a", 5m, setup.Host.Now));
        setup.Main.Exchange.Put(Arrival("arr-b", 5m, setup.Host.Now));
        await PassAsync(setup);
        Assert.Equal(ArrivalState.Waiting, (await RunAsync(proof.Id)).ArrivalState);

        // A person says it arrived.
        var run = await RunAsync(proof.Id);
        var confirmed = await setup.Decisions.ConfirmArrivalAsync(Store, User, proof.Id, run.UpdatedAt);
        Assert.True(confirmed.Written, confirmed.Refusal);
        run = await RunAsync(proof.Id);
        Assert.Equal((ArrivalState.Arrived, (string?)null), (run.ArrivalState, run.ArrivalDepositId));
        Assert.Equal(DestinationState.Proven, SettlementForwarding.StateOf((await DestinationsAsync()).Single()));
        Assert.Equal(SettlementDecisions.RunChangedText, (await setup.Decisions.ConfirmArrivalAsync(Store, User, proof.Id, run.UpdatedAt.AddSeconds(-1))).Refusal);
        await AssertInvariantsAsync();
    }

    [Fact]
    public void A_deposit_matches_by_its_transaction_id_or_alone_by_amount_and_time_and_never_twice()
    {
        var at = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var run = new SettlementRunData { Id = "r", Amount = 10m, ExpectedArrival = 10m };
        var step = new SettlementStepData { Id = "s", TxId = "tx-1", PlannedFee = 1m, RequestedAt = at };
        var destination = new SettlementDestinationData { Id = "d", NetworkId = "tron", Address = "addr", Asset = "USDT" };

        Assert.Equal("b", SettlementArrivals.Find(run, step, destination, [Arrival("a", 10m, at), Arrival("b", 9m, at, txId: "TX-1")], [])!.DepositId);
        Assert.Null(SettlementArrivals.Find(run, step, destination, [Arrival("b", 10m, at, txId: "tx-1")], ["b"]));
        var noTx = new SettlementStepData { Id = "s", PlannedFee = 1m, RequestedAt = at };
        Assert.Equal("a", SettlementArrivals.Find(run, noTx, destination, [Arrival("a", 10m, at.AddMinutes(5)), Arrival("c", 10m, at.AddHours(-1))], [])!.DepositId);
        Assert.Null(SettlementArrivals.Find(run, noTx, destination, [Arrival("a", 10m, at), Arrival("b", 10m, at)], []));
        Assert.Null(SettlementArrivals.Find(run, noTx, destination, [Arrival("a", 10m, at, address: "elsewhere")], []));
        Assert.Null(SettlementArrivals.Find(run, noTx, destination, [Arrival("a", 10m, at, state: DepositState.Failed)], []));
        var unknownFee = new SettlementRunData { Id = "r", Amount = 10m };
        Assert.Equal("a", SettlementArrivals.Find(unknownFee, noTx, destination, [Arrival("a", 9.5m, at)], [])!.DepositId);
        Assert.Null(SettlementArrivals.Find(unknownFee, noTx, destination, [Arrival("a", 8m, at)], []));
    }

    [Fact]
    public async Task A_transfer_not_arrived_after_a_day_is_overdue_and_its_destination_may_be_replaced()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var read = (await DestinationsAsync()).Single();
        Assert.True((await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id)).Written);
        await PassAsync(setup);
        var proof = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(proof.Id));
        Done(setup, step, "tx-late", 1m);
        await FollowAsync(setup, step);
        Assert.Equal(SettlementDecisions.NotReplaceableText, (await setup.Decisions.ReplaceDestinationAsync(Store, User, read.Id)).Refusal);

        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"RequestedAt\" = now() - interval '25 hours', \"AnsweredAt\" = now() - interval '25 hours'");
        await PassAsync(setup);

        Assert.Equal(ArrivalState.Overdue, (await RunAsync(proof.Id)).ArrivalState);
        Assert.True((await setup.Decisions.ReplaceDestinationAsync(Store, User, read.Id)).Written);
        await AssertInvariantsAsync();
    }

    [Fact]
    public void The_arrival_reads_back_off_slower_and_stops_after_two_weeks()
    {
        var requested = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromMinutes(2), SettlementArrivals.ReadEvery(requested, requested, requested.AddMinutes(10)));
        Assert.Equal(TimeSpan.FromMinutes(15), SettlementArrivals.ReadEvery(requested, requested, requested.AddHours(3)));
        Assert.Equal(TimeSpan.FromHours(1), SettlementArrivals.ReadEvery(requested, requested, requested.AddDays(3)));
        Assert.Null(SettlementArrivals.ReadEvery(requested, requested, requested.AddDays(15)));
    }

    // ---- The amount that left, given by a person ------------------------------------------------

    [Fact]
    public async Task A_person_gives_how_much_left_for_a_withdrawal_taken_a_day_ago_and_the_rest_returns()
    {
        var setup = await SetupAsync();
        await ProvenAsync(setup);
        await PassAsync(setup);
        var transfer = (await RunsAsync()).Single(r => !r.IsProof);
        var step = Assert.Single(await StepsAsync(transfer.Id));
        Assert.Equal(SettlementStepState.Accepted, step.State);
        Assert.False((await setup.Decisions.WithdrawalLeftAsync(Store, User, step.Id, step.UpdatedAt, 50m)).Written);

        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"RequestedAt\" = now() - interval '25 hours' WHERE \"Id\" = '{step.Id}'");
        step = Assert.Single(await StepsAsync(transfer.Id));
        Assert.Equal(string.Format(System.Globalization.CultureInfo.InvariantCulture, SettlementDecisions.LeftText, "94"),
            (await setup.Decisions.WithdrawalLeftAsync(Store, User, step.Id, step.UpdatedAt, 95m)).Refusal);

        var given = await setup.Decisions.WithdrawalLeftAsync(Store, User, step.Id, step.UpdatedAt, 50m);
        Assert.True(given.Written, given.Refusal);
        await PassAsync(setup);

        var pool = await PoolAsync(setup);
        var entries = (await EntriesAsync(pool.Id)).Where(e => e.StepId == step.Id).ToList();
        Assert.Equal(-50m, entries.Single(e => e.Kind == SettlementEntryKind.ForwardOut).Amount);
        Assert.Equal(44m, pool.Available);
        Assert.Equal(SettlementRunState.Done, (await RunAsync(transfer.Id)).State);
        // The run's page gives the figure that was booked, not the amount the run was planned with.
        var sentence = (await RunPageAsync(setup, transfer.Id)).Model.Run.Sentence;
        Assert.StartsWith("50 USDT left the account, the fee included.", sentence);
        Assert.DoesNotContain("Sent", sentence);
        await AssertInvariantsAsync();
    }

    // ---- Who may forward -----------------------------------------------------------------------

    [Fact]
    public async Task An_account_that_may_not_withdraw_keeps_its_pool_and_says_why()
    {
        var setup = await SetupAsync();
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayWithdraw\" = false WHERE \"Id\" = '{setup.Account.Id}'");
        await PaidAsync(setup, "dep-1", 100m);

        await PassAsync(setup);

        Assert.Empty(await RunsAsync());
        Assert.Empty(await DestinationsAsync());
        Assert.Contains(SettlementForwarding.MayNotWithdrawText, (await PoolAsync(setup)).PlanNote);
        await AssertInvariantsAsync();
    }

    // ---- The pages -----------------------------------------------------

    private static UIExchangePaySettlementController Controller(Setup setup) =>
        Pages.Arm(new UIExchangePaySettlementController(setup.Host.Get<SettlementOverview>(), setup.Decisions,
            setup.Host.Get<SettlementLedger>(), new PlainLocalizer()), Store);

    private static async Task<(SettlementPageViewModel Model, RenderedView Page)> PageAsync(Setup setup)
    {
        var controller = Controller(setup);
        var result = await controller.Settlement();
        return (Pages.Model<SettlementPageViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Settlement), result));
    }

    private static async Task<(SettlementRunViewModel Model, RenderedView Page)> RunPageAsync(Setup setup, string runId)
    {
        var controller = Controller(setup);
        var result = await controller.Run(runId);
        return (Pages.Model<SettlementRunViewModel>(result),
            await ViewRenderer.Default.RenderAsync(controller, nameof(UIExchangePaySettlementController.Run), result));
    }

    [Fact]
    public async Task The_page_shows_a_read_address_and_a_person_confirms_it_and_says_the_proof_arrived()
    {
        var setup = await SetupAsync();
        var (before, empty) = await PageAsync(setup);
        Assert.True(before.Forward);
        Assert.Equal(setup.Main.View.Label, before.MainAccountLabel);
        Assert.True(empty.Has("#ForwardOn"));
        Assert.True(empty.Has("#NoDestinations"));

        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var read = Assert.Single(await DestinationsAsync());

        var (model, page) = await PageAsync(setup);
        var row = Assert.Single(model.Destinations, d => d.Id == read.Id);
        Assert.Equal(DestinationState.Read, row.State);
        Assert.True(row.CanConfirm);
        Assert.False(row.CanReplace);
        Assert.NotNull(row.ProofAmount);
        Assert.Contains(model.NeedsYou, n => n.Kind == NeedsYouKind.Destination && n.DestinationId == read.Id);
        Assert.True(page.Has($"#Destination-{read.Id}"));
        Assert.True(page.Has($"#Confirm-{read.Id}"));
        Assert.False(string.IsNullOrEmpty(page.Attribute($"#Proof-{read.Id}", "value")));
        Assert.Contains(read.Address, page.TextOf($"#Destination-{read.Id}"));
        Assert.Empty(page.DeadEnds);

        // An amount that cannot be read changes nothing.
        var refused = Controller(setup);
        Pages.Redirect(await refused.ConfirmDestination(read.Id, "a little", null), "Settlement");
        Assert.Null((await DestinationsAsync()).Single().ConfirmedAt);

        var controller = Controller(setup);
        Pages.Redirect(await controller.ConfirmDestination(read.Id, null, "checked on the website"), "Settlement");
        var confirmed = (await DestinationsAsync()).Single();
        Assert.Equal(DestinationState.Confirmed, SettlementForwarding.StateOf(confirmed));
        Assert.Equal(Pages.UserId, confirmed.ConfirmedBy);

        await PassAsync(setup);
        var proof = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(proof.Id));
        Done(setup, step, "tx-proof", 1m);
        await FollowAsync(setup, step);

        var (run, runPage) = await RunPageAsync(setup, proof.Id);
        Assert.True(run.IsProof);
        Assert.Equal(setup.Main.View.Label, run.MainAccountLabel);
        Assert.Equal(confirmed.Address, run.Address);
        Assert.True(run.Run.CanConfirmArrival);
        Assert.NotNull(run.Run.ArrivalSentence);
        Assert.True(runPage.Has("#Arrived"));
        Assert.True(runPage.Has("#ArrivalSentence"));
        Assert.Empty(runPage.DeadEnds);

        var answer = Controller(setup);
        var current = await RunAsync(proof.Id);
        Pages.Redirect(await answer.ConfirmArrival(proof.Id, current.UpdatedAt.UtcTicks, "run", null), "Run");
        Assert.Equal(DestinationState.Proven, SettlementForwarding.StateOf((await DestinationsAsync()).Single()));
        var (after, afterPage) = await PageAsync(setup);
        Assert.False(Assert.Single(after.Destinations, d => d.Id == read.Id).CanConfirm);
        Assert.DoesNotContain(after.NeedsYou, n => n.Kind == NeedsYouKind.Destination && n.DestinationId == read.Id);
        Assert.False(afterPage.Has($"#Confirm-{read.Id}"));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task An_overdue_arrival_needs_you_however_many_runs_ended_since_and_no_longer_once_its_address_is_replaced()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var read = (await DestinationsAsync()).Single();
        Assert.True((await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id)).Written);
        await PassAsync(setup);
        var proof = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(proof.Id));
        Done(setup, step, "tx-late", 1m);
        await FollowAsync(setup, step);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"RequestedAt\" = now() - interval '25 hours', \"AnsweredAt\" = now() - interval '25 hours'");
        await PassAsync(setup);
        proof = await RunAsync(proof.Id);
        Assert.Equal(ArrivalState.Overdue, proof.ArrivalState);
        Assert.NotNull(proof.FinishedAt);

        bool Asked(SettlementPageViewModel page) => page.NeedsYou.Any(n => n.Kind == NeedsYouKind.Arrival && n.RunId == proof.Id);
        Assert.True(Asked((await PageAsync(setup)).Model));

        // More runs ended after it than a page of the history shows: it is still asked about, from its own
        // line among the transfers whose arrival is awaited, which no page of the history takes away.
        const string made = "made for this test";
        await using (var db = database.CreateContext())
        {
            for (var i = 1; i <= SettlementOverview.HistoryLength + 1; i++)
            {
                var at = proof.FinishedAt!.Value.AddMinutes(i);
                db.SettlementRuns.Add(new SettlementRunData
                {
                    Id = Guid.NewGuid().ToString("N"), StoreId = proof.StoreId, AccountId = proof.AccountId, AccountKey = proof.AccountKey,
                    HoldKey = proof.HoldKey, Kind = SettlementRunKind.Convert, Asset = proof.Asset, TargetAsset = "USDC", PoolId = proof.PoolId,
                    Amount = 1m, State = SettlementRunState.Cancelled, Reason = made, CreatedAt = at, UpdatedAt = at, FinishedAt = at
                });
            }
            await db.SaveChangesAsync();
        }
        var (crowded, crowdedPage) = await PageAsync(setup);
        Assert.Equal(SettlementOverview.HistoryLength, crowded.History.Count);
        Assert.True(crowded.Pager!.HasNext);
        Assert.DoesNotContain(crowded.History, r => r.Id == proof.Id);
        Assert.True(Assert.Single(crowded.AwaitedRuns).CanConfirmArrival);
        Assert.Equal(proof.Id, crowded.AwaitedRuns[0].Id);
        Assert.True(Asked(crowded));
        Assert.Empty(crowdedPage.DeadEnds);

        // The address is replaced: the transfer no longer needs a person, and its page still says what was not seen.
        Assert.True((await setup.Decisions.ReplaceDestinationAsync(Store, User, read.Id)).Written);
        var (replaced, _) = await PageAsync(setup);
        Assert.False(Asked(replaced));
        Assert.Empty(replaced.AwaitedRuns);
        Assert.DoesNotContain(replaced.History, r => r.Id == proof.Id);
        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"SettlementRuns\" WHERE \"Reason\" = '{made}'");
        (replaced, _) = await PageAsync(setup);
        Assert.False(Asked(replaced));
        Assert.True(Assert.Single(replaced.History, r => r.Id == proof.Id).CanConfirmArrival);
        var (run, runPage) = await RunPageAsync(setup, proof.Id);
        Assert.True(run.Run.CanConfirmArrival);
        Assert.NotNull(run.Run.ArrivalSentence);
        Assert.True(runPage.Has("#Arrived"));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task With_manual_approval_the_page_asks_and_the_answer_is_taken_from_it()
    {
        var setup = await SetupAsync(s => s.ForwardApproval = ForwardApproval.Manual);
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var read = Assert.Single(await DestinationsAsync());
        Assert.True((await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id)).Written);
        await PassAsync(setup);
        var waiting = Assert.Single(await RunsAsync());
        Assert.Equal(SettlementRunState.AwaitingApproval, waiting.State);

        var (model, page) = await PageAsync(setup);
        var ask = Assert.Single(model.NeedsYou, n => n.Kind == NeedsYouKind.Approval);
        Assert.Equal(waiting.Id, ask.RunId);
        Assert.Contains("Waits for your approval", ask.Sentence);
        Assert.Contains(setup.Main.View.Label, ask.Sentence);
        Assert.True(page.Has($"#Approve-{waiting.Id}"));
        Assert.True(page.Has($"#Decline-{waiting.Id}"));

        var (run, runPage) = await RunPageAsync(setup, waiting.Id);
        Assert.True(run.Run.CanApprove);
        Assert.True(runPage.Has("#Approve"));
        Assert.Contains(setup.Main.View.Label, runPage.Text);

        // The answer of a page that is out of date is refused.
        var stale = Controller(setup);
        Pages.Redirect(await stale.ApproveForward(waiting.Id, ask.RunSeen - 1, null, null), "Settlement");
        Assert.Null((await RunAsync(waiting.Id)).ApprovedBy);

        var controller = Controller(setup);
        Pages.Redirect(await controller.ApproveForward(waiting.Id, ask.RunSeen, "run", null), "Run");
        Assert.Equal("The transfer is approved.", Pages.StatusText(controller));
        Assert.Equal(Pages.UserId, (await RunAsync(waiting.Id)).ApprovedBy);
        await PassAsync(setup);
        Assert.Single(Withdrawals(setup));
        Assert.DoesNotContain((await PageAsync(setup)).Model.NeedsYou, n => n.Kind == NeedsYouKind.Approval);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task Approving_a_transfer_that_can_no_longer_be_sent_is_answered_with_why_it_was_cancelled_and_not_with_approved()
    {
        var setup = await SetupAsync(s => s.ForwardApproval = ForwardApproval.Manual);
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var read = Assert.Single(await DestinationsAsync());
        Assert.True((await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id)).Written);
        await PassAsync(setup);
        var waiting = Assert.Single(await RunsAsync());
        Assert.Equal(SettlementRunState.AwaitingApproval, waiting.State);
        // While the transfer waited, the account it would leave was switched off.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"Enabled\" = false WHERE \"Id\" = '{waiting.AccountId}'");
        var why = "The transfer could not be approved and was cancelled: " + SettlementForwarding.AccountOffText;

        var controller = Controller(setup);
        Pages.Redirect(await controller.ApproveForward(waiting.Id, waiting.UpdatedAt.UtcTicks, "run", null), "Run");

        // Nothing will be sent. A person who reads "approved" would wait for a transfer that is not coming.
        Assert.Equal(why, Pages.StatusText(controller));
        Assert.True(controller.TempData.ContainsKey(WellKnownTempData.ErrorMessage));
        Assert.False(controller.TempData.ContainsKey(WellKnownTempData.SuccessMessage));
        var cancelled = await RunAsync(waiting.Id);
        Assert.Equal((SettlementRunState.Cancelled, why, 0m), (cancelled.State, cancelled.Reason, cancelled.ReservedAmount));
        Assert.Null(cancelled.ApprovedBy);
        Assert.Empty(Withdrawals(setup));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task The_decision_that_cancelled_a_transfer_in_place_of_approving_it_says_so_itself()
    {
        var setup = await SetupAsync(s => s.ForwardApproval = ForwardApproval.Manual);
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var read = Assert.Single(await DestinationsAsync());
        Assert.True((await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id)).Written);
        await PassAsync(setup);
        var waiting = Assert.Single(await RunsAsync());
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"Enabled\" = false WHERE \"Id\" = '{waiting.AccountId}'");

        var approved = await setup.Decisions.ApproveForwardAsync(Store, User, waiting.Id, waiting.UpdatedAt);

        // Written, because a person decided and the run changed; and the outcome carries what the run's page says.
        Assert.True(approved.Written, approved.Refusal);
        Assert.Equal("The transfer could not be approved and was cancelled: " + SettlementForwarding.AccountOffText, approved.Cancelled);
        Assert.Equal(approved.Cancelled, (await RunAsync(waiting.Id)).Reason);
        // A second press finds a transfer that waits for nothing: refused, and nothing is called cancelled twice.
        var again = await setup.Decisions.ApproveForwardAsync(Store, User, waiting.Id, (await RunAsync(waiting.Id)).UpdatedAt);
        Assert.Equal((false, (string?)null), (again.Written, again.Cancelled));
    }

    [Fact]
    public async Task A_check_before_sending_that_cannot_be_made_is_made_again_in_a_minute_and_not_at_every_pass()
    {
        var setup = await SetupAsync(s => s.ForwardApproval = ForwardApproval.Manual);
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var read = Assert.Single(await DestinationsAsync());
        Assert.True((await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id)).Written);
        await PassAsync(setup);
        var waiting = Assert.Single(await RunsAsync());
        Assert.Equal(SettlementRunState.AwaitingApproval, waiting.State);

        // The approval comes hours later: the address is read again before sending, and the main
        // account's exchange does not answer.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementDestinations\" SET \"ReadAt\" = now() - interval '2 hours'");
        setup.Main.Exchange.AddressError = new HttpRequestException("the exchange is down");
        Assert.True((await setup.Decisions.ApproveForwardAsync(Store, User, waiting.Id, waiting.UpdatedAt)).Written);
        for (var pass = 0; pass < 4; pass++)
            await PassAsync(setup);

        Assert.Empty(Withdrawals(setup));
        var step = Assert.Single(await StepsAsync(waiting.Id));
        Assert.Equal(SettlementStepState.Planned, step.State);
        Assert.True(step.NextLookupAt > await DbNowAsync() + TimeSpan.FromSeconds(30), "the step waits for about a minute");
        var balanceReads = setup.Money.BalanceCalls;
        for (var pass = 0; pass < 3; pass++)
            await PassAsync(setup);
        Assert.Equal(balanceReads, setup.Money.BalanceCalls);
        Assert.Equal(SettlementRunState.Running, (await RunAsync(waiting.Id)).State);

        // A minute later the exchange answers, and the transfer leaves.
        setup.Main.Exchange.AddressError = null;
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"NextLookupAt\" = now() - interval '1 second' WHERE \"Id\" = '{step.Id}'");
        await PassAsync(setup);
        Assert.Single(Withdrawals(setup));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_withdrawal_taken_a_day_ago_offers_on_its_page_to_say_how_much_left()
    {
        var setup = await SetupAsync();
        await ProvenAsync(setup);
        await PassAsync(setup);
        var transfer = (await RunsAsync()).Single(r => !r.IsProof);
        var step = Assert.Single(await StepsAsync(transfer.Id));

        var (fresh, freshPage) = await RunPageAsync(setup, transfer.Id);
        Assert.False(Assert.Single(fresh.Steps).CanSayLeft);
        Assert.False(freshPage.Has($"#Left-{step.Seq}"));

        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"RequestedAt\" = now() - interval '25 hours' WHERE \"Id\" = '{step.Id}'");
        await SyncAsync(setup.Host);
        var (late, latePage) = await RunPageAsync(setup, transfer.Id);
        var row = Assert.Single(late.Steps);
        Assert.True(row.CanSayLeft);
        Assert.Equal(94m, row.LeftMost);
        Assert.True(latePage.Has($"#Left-{step.Seq}"));
        Assert.Empty(latePage.DeadEnds);

        var unreadable = Controller(setup);
        Pages.Redirect(await unreadable.WithdrawalLeft(transfer.Id, step.Id, row.Seen, "half", false, null), "Run");
        Assert.Empty((await EntriesAsync((await PoolAsync(setup)).Id)).Where(e => e.StepId == step.Id && e.Kind == SettlementEntryKind.ForwardOut));

        var controller = Controller(setup);
        Pages.Redirect(await controller.WithdrawalLeft(transfer.Id, step.Id, row.Seen, "50", false, null), "Run");
        await PassAsync(setup);
        var entries = (await EntriesAsync((await PoolAsync(setup)).Id)).Where(e => e.StepId == step.Id).ToList();
        Assert.Equal(-50m, entries.Single(e => e.Kind == SettlementEntryKind.ForwardOut).Amount);
        Assert.Equal(SettlementRunState.Done, (await RunAsync(transfer.Id)).State);
        await AssertInvariantsAsync();
    }

    // ---- An address used as it was read ---------------------------------------------------------

    /// <summary>A store that uses the main account's addresses as they were read: no person confirms them.</summary>
    private Task<Setup> UnconfirmedAsync(Action<SettlementSettings>? change = null, Action<FakeExchange>? source = null, Action<FakeExchange>? main = null) =>
        SetupAsync(s =>
        {
            s.ForwardAddressConfirmation = AddressConfirmation.Automatic;
            change?.Invoke(s);
        }, source: source, main: main);

    private async Task SaveAsync(Setup setup, Action<SettlementSettings> change)
    {
        var settings = (await setup.Host.Settings.GetAsync(Store)).Settlement;
        change(settings);
        Assert.Empty(await setup.Host.Get<SettlementLedger>().SaveSettingsAsync(Store, settings, User));
    }

    [Fact]
    public async Task With_no_confirmation_the_whole_pool_goes_over_the_cheapest_network_at_once_and_only_its_address_is_read()
    {
        var setup = await UnconfirmedAsync();
        await PaidAsync(setup, "dep-1", 100m);

        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((SettlementRunKind.Forward, false, 99m, 100m), (run.Kind, run.IsProof, run.Amount, run.ReservedAmount));
        var destination = Assert.Single(await DestinationsAsync());
        Assert.Equal((DestinationState.Read, (decimal?)null, run.Id), (SettlementForwarding.StateOf(destination), destination.ProofAmount, run.Id));
        Assert.Equal(destination.Id, run.DestinationId);
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal((SettlementStepKind.Withdraw, destination.Address, "tron", 99m, 1m, SettlementStepState.Accepted),
            (step.Kind, step.Address, step.NetworkId, step.Amount, step.PlannedFee, step.State));
        Assert.Single(Withdrawals(setup));
        // The dearer network was not needed: its address was never asked for.
        Assert.Empty(await DestinationsAsync("ethereum"));
        Assert.All(setup.Main.Exchange.AddressRequests, r => Assert.Equal("TRX", r.Chain));

        // Nobody is asked to confirm anything.
        var (model, page) = await PageAsync(setup);
        Assert.False(model.ConfirmsAddresses);
        var row = Assert.Single(model.Destinations, d => d.Id == destination.Id);
        Assert.False(row.CanConfirm);
        Assert.Null(row.ProofAmount);
        Assert.DoesNotContain(model.NeedsYou, n => n.Kind == NeedsYouKind.Destination);
        Assert.False(page.Has($"#Confirm-{destination.Id}"));
        Assert.Empty(page.DeadEnds);

        // Its arrival at the main account is the proof that the address is right.
        Done(setup, step, "tx-1", 1m);
        await FollowAsync(setup, step);
        setup.Main.Exchange.Put(Arrival("arr-1", 99m, setup.Host.Now, txId: "tx-1"));
        await PassAsync(setup);
        Assert.Equal(ArrivalState.Arrived, (await RunAsync(run.Id)).ArrivalState);
        var proven = Assert.Single(await DestinationsAsync());
        Assert.Equal(DestinationState.Proven, SettlementForwarding.StateOf(proven));
        Assert.NotNull(proven.ConfirmedAt);
        Assert.Null(proven.ConfirmedBy);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task The_cheapest_network_is_judged_by_the_fees_the_exchange_reports_when_the_transfer_is_planned()
    {
        var setup = await UnconfirmedAsync();
        // Since the networks were last read, the exchange made tron dearer than ethereum.
        setup.Account.Exchange.ClearNetworks()
            .Offer("USDT", "tron", "TRX", withdrawFee: 5m, withdrawMin: 5m, withdrawPrecision: 2)
            .Offer("USDT", "ethereum", "ETH", withdrawFee: 2m, withdrawMin: 10m, withdrawPrecision: 2);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"CatalogueAt\" = now() - interval '1 hour' WHERE \"Id\" = '{setup.Account.Id}'");
        await PaidAsync(setup, "dep-1", 100m);

        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal(("ethereum", 98m, 2m), (step.NetworkId, step.Amount, step.PlannedFee));
        Assert.Empty(await DestinationsAsync());
        Assert.Single(await DestinationsAsync("ethereum"));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_network_chosen_on_the_account_is_used_though_another_is_cheaper()
    {
        var setup = await UnconfirmedAsync();
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"ForwardNetworks\" = '[\"ethereum\"]' WHERE \"Id\" = '{setup.Account.Id}'");
        await PaidAsync(setup, "dep-1", 100m);

        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal(("ethereum", 97m, 3m), (step.NetworkId, step.Amount, step.PlannedFee));
        Assert.Empty(await DestinationsAsync());
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task The_next_transfer_waits_until_the_last_was_seen_at_the_main_account_and_takes_no_dearer_network()
    {
        var setup = await UnconfirmedAsync();
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var first = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(first.Id));
        Done(setup, step, "tx-1", 1m);
        await FollowAsync(setup, step);
        Assert.Equal((SettlementRunState.Done, ArrivalState.Waiting), ((await RunAsync(first.Id)).State, (await RunAsync(first.Id)).ArrivalState));

        // More comes in while the first transfer has not been seen at the main account.
        await PaidAsync(setup, "dep-2", 50m);
        await DueAsync();
        await PassAsync(setup);

        Assert.Single(await RunsAsync());
        var pool = await PoolAsync(setup);
        Assert.Equal(50m, pool.Available);
        Assert.Contains("The next transfer over tron waits until the last one was seen at the main account.", pool.PlanNote);
        Assert.Empty(await DestinationsAsync("ethereum"));

        setup.Main.Exchange.Put(Arrival("arr-1", 99m, setup.Host.Now, txId: "tx-1"));
        await PassAsync(setup);
        await PassAsync(setup);
        var runs = await RunsAsync();
        Assert.Equal(2, runs.Count);
        Assert.Equal((false, 49m, first.DestinationId), (runs[1].IsProof, runs[1].Amount, runs[1].DestinationId));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_small_pool_goes_over_a_network_whose_fee_fits_the_largest_fee_share_and_waits_where_none_fits()
    {
        // The default share: a fee may be 1% of what is sent.
        var setup = await UnconfirmedAsync(s => s.ForwardMaxFeePercent = 1m,
            source: fake => fake.ClearNetworks()
                .Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 1m, withdrawPrecision: 2)
                .Offer("USDT", "bsc", "BSC", withdrawFee: 0.04m, withdrawMin: 1m, withdrawPrecision: 2),
            main: fake => fake.Offer("USDT", "bsc", "BSC", minDeposit: 0.01m));
        await PaidAsync(setup, "dep-1", 5m);

        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal(("bsc", 4.96m, 0.04m), (step.NetworkId, step.Amount, step.PlannedFee));
        Assert.Empty(await DestinationsAsync());
        await AssertInvariantsAsync();

        // Where the cheapest network asks 1, a pool of 5 waits and says why; nothing is read or sent.
        var dear = await UnconfirmedAsync(s => s.ForwardMaxFeePercent = 1m,
            source: fake => fake.ClearNetworks()
                .Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 1m, withdrawPrecision: 2)
                .Offer("USDT", "ethereum", "ETH", withdrawFee: 3m, withdrawMin: 1m, withdrawPrecision: 2));
        await PaidAsync(dear, "dep-2", 5m);
        await PassAsync(dear);
        Assert.Empty(await RunsAsync());
        Assert.Empty(await DestinationsAsync());
        Assert.Empty(Withdrawals(dear));
        // The sentence names the network, both amounts with their asset, and where the share is set.
        Assert.Equal("The network fee of 1 USDT on tron, the network with the lowest fee of the 2 both accounts have, " +
                     "is more than 1% of the 4 USDT that would be sent. " +
                     "The share is the \"Largest fee share\" in Settings.", (await PoolAsync(dear)).PlanNote);
        await AssertInvariantsAsync();
    }

    // ---- Only the network with the lowest fee ---------------------------------------------------

    private static readonly string[] FiveNetworks = ["tron", "bsc", "ethereum", "polygon", "arbitrum"];

    /// <summary>Every exchange as the receiving account, beside a main account at another exchange and at its own.</summary>
    public static TheoryData<string, string, int> EveryPairOfExchanges()
    {
        var ids = ExchangeRegistry.All.Select(e => e.Id).ToArray();
        var pairs = new TheoryData<string, string, int>();
        for (var i = 0; i < ids.Length; i++)
        {
            pairs.Add(ids[i], ids[(i + 1) % ids.Length], i % FiveNetworks.Length);
            pairs.Add(ids[i], ids[i], (i + 2) % FiveNetworks.Length);
        }
        return pairs;
    }

    [Theory]
    [MemberData(nameof(EveryPairOfExchanges))]
    public async Task On_every_exchange_a_transfer_goes_over_the_network_with_the_lowest_fee_and_no_other(string exchange, string mainExchange, int cheapest)
    {
        Assert.All(FiveNetworks, id => Assert.True(NetworkCatalog.IsKnown(id), id));
        var lowest = FiveNetworks[cheapest];
        var setup = await SetupAsync(s => s.ForwardAddressConfirmation = AddressConfirmation.Automatic, exchange, mainExchange: mainExchange,
            source: fake =>
            {
                fake.ClearNetworks();
                for (var i = 0; i < FiveNetworks.Length; i++)
                    fake.Offer("USDT", FiveNetworks[i], withdrawFee: i == cheapest ? 0.25m : 1m + i, withdrawMin: 1m, withdrawPrecision: 2);
            },
            main: fake =>
            {
                fake.ClearNetworks();
                foreach (var id in FiveNetworks)
                    fake.Offer("USDT", id, minDeposit: 0.01m);
            });
        await PaidAsync(setup, "dep-1", 100m);

        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal((SettlementStepKind.Withdraw, lowest, 99.75m, 0.25m), (step.Kind, step.NetworkId, step.Amount, step.PlannedFee));
        Assert.Equal(99.75m, Assert.Single(Withdrawals(setup)).Amount);
        // No other network's address was asked of the main account.
        Assert.All(setup.Main.Exchange.AddressRequests, r => Assert.Equal(lowest.ToUpperInvariant(), r.Chain));
        foreach (var id in FiveNetworks.Where(id => id != lowest))
            Assert.Empty(await DestinationsAsync(id));
        Assert.Single(await DestinationsAsync(lowest));
        await AssertInvariantsAsync();
    }

    [Fact]
    public void Whichever_network_has_the_lowest_fee_is_the_only_route_of_an_account_without_a_list()
    {
        static AssetNetwork Net(string id, decimal? fee) => new()
        {
            Asset = "USDT", Chain = id.ToUpperInvariant(), NetworkId = id, WithdrawFee = fee, WithdrawMin = 1m, WithdrawPrecision = 2,
            WithdrawEnabled = true, DepositEnabled = true
        };
        var all = NetworkCatalog.All.Select(n => n.Id).ToArray();
        Assert.True(all.Length > 10);
        var main = all.Select(id => Net(id, null)).ToArray();
        var none = new AccountData { ForwardNetworks = null };

        // Each network the catalogue knows is the cheapest in its turn, on the same exchange and across two.
        foreach (var same in new[] { false, true })
            for (var i = 0; i < all.Length; i++)
            {
                var source = all.Select((id, n) => Net(id, n == i ? 0.01m : 1m + n)).ToArray();
                var route = Assert.Single(SettlementForwarding.AllowedRoutes(none, SweepPlanner.Routes("USDT", source, main, same)));
                Assert.Equal((all[i], 0.01m), (route.Source.NetworkId, route.Fee));
            }

        // A network whose fee is not known, that does not allow withdrawals, or that the main account does not
        // take is never the one, however low its fee would be.
        var shared = SweepPlanner.Routes("USDT",
            [Net("tron", 1m), Net("bsc", null), Net("ethereum", 3m), Net("polygon", 0.1m) with { WithdrawEnabled = false }, Net("arbitrum", 0.2m)],
            [Net("tron", null), Net("bsc", null), Net("ethereum", null), Net("polygon", null)], false);
        Assert.Equal("tron", Assert.Single(SettlementForwarding.AllowedRoutes(none, shared)).Source.NetworkId);

        // Networks with the same lowest fee are all routes; an empty list is no list.
        var tie = SweepPlanner.Routes("USDT", [Net("tron", 1m), Net("bsc", 1m), Net("ethereum", 3m)], main, false);
        Assert.Equal(["bsc", "tron"], SettlementForwarding.AllowedRoutes(new AccountData { ForwardNetworks = "[]" }, tie).Select(r => r.Source.NetworkId));

        // A list on the account is used as it is, in its order, whatever the fees are.
        var listed = SettlementForwarding.AllowedRoutes(new AccountData { ForwardNetworks = "[\"ethereum\",\"tron\"]" }, tie);
        Assert.Equal(["ethereum", "tron"], listed.Select(r => r.Source.NetworkId));
    }

    [Fact]
    public async Task A_transfer_takes_no_more_than_the_exchange_sends_in_one_withdrawal_and_the_rest_goes_with_the_next()
    {
        var setup = await UnconfirmedAsync(source: fake => fake.ClearNetworks()
            .Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2, withdrawMax: 50m));
        await PaidAsync(setup, "dep-1", 120m);

        await PassAsync(setup);

        var first = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(first.Id));
        Assert.Equal(("tron", 50m, 1m), (step.NetworkId, step.Amount, step.PlannedFee));
        Assert.Equal(50m, Assert.Single(Withdrawals(setup)).Amount);
        var pool = await PoolAsync(setup);
        Assert.Equal((69m, 51m), (pool.Available, pool.Reserved));

        // The first is done and has arrived: the next takes the limit again, and what is left after it goes last.
        Done(setup, step, "tx-1", 1m);
        await FollowAsync(setup, step);
        setup.Main.Exchange.Put(Arrival("arr-1", 50m, setup.Host.Now, txId: "tx-1"));
        await PassAsync(setup);
        await DueAsync();
        await PassAsync(setup);
        var runs = await RunsAsync();
        Assert.Equal(2, runs.Count);
        var second = Assert.Single(await StepsAsync(runs[1].Id));
        Assert.Equal(50m, second.Amount);
        pool = await PoolAsync(setup);
        Assert.Equal((18m, 51m), (pool.Available, pool.Reserved));

        Done(setup, second, "tx-2", 1m);
        await FollowAsync(setup, second);
        setup.Main.Exchange.Put(Arrival("arr-2", 50m, setup.Host.Now, txId: "tx-2"));
        await PassAsync(setup);
        await DueAsync();
        await PassAsync(setup);
        runs = await RunsAsync();
        Assert.Equal(3, runs.Count);
        Assert.Equal(17m, Assert.Single(await StepsAsync(runs[2].Id)).Amount);
        Assert.Equal([50m, 50m, 17m], Withdrawals(setup).Select(w => w.Amount));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_proof_above_the_most_the_exchange_sends_in_one_withdrawal_is_not_sent_and_not_made_smaller()
    {
        var setup = await SetupAsync(source: fake => fake.ClearNetworks()
            .Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2, withdrawMax: 50m));
        await PaidAsync(setup, "dep-1", 200m);
        await PassAsync(setup);
        var read = Assert.Single(await DestinationsAsync());
        Assert.True((await setup.Decisions.ConfirmDestinationAsync(Store, User, read.Id, proofAmount: 80m)).Written);

        await PassAsync(setup);

        Assert.Empty(await RunsAsync());
        Assert.Empty(Withdrawals(setup));
        var pool = await PoolAsync(setup);
        Assert.Equal((200m, 0m), (pool.Available, pool.Reserved));
        Assert.Contains(string.Format(SettlementForwarding.ProofTooLargeText, "80", "USDT", "tron"), pool.PlanNote);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_transfer_the_network_with_the_lowest_fee_does_not_take_waits_and_never_goes_over_a_dearer_one()
    {
        // The cheapest network sends at least 50; the dearer one would take the 20 the pool holds.
        var setup = await UnconfirmedAsync(source: fake => fake.ClearNetworks()
            .Offer("USDT", "bsc", "BSC", withdrawFee: 0.1m, withdrawMin: 50m, withdrawPrecision: 2)
            .Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2),
            main: fake => fake.Offer("USDT", "bsc", "BSC"));
        await PaidAsync(setup, "dep-1", 20m);

        await PassAsync(setup);

        Assert.Empty(await RunsAsync());
        Assert.Empty(Withdrawals(setup));
        Assert.Empty(await DestinationsAsync());
        var exchange = ExchangeRegistry.Find(setup.Account.View.Exchange)!.DisplayName;
        Assert.Equal($"{exchange} sends at least 50 USDT on bsc, the network with the lowest fee of the 2 both accounts have; " +
                     "after the network fee, the pool could send 19.9 USDT. " + SettlementForwarding.OnlyLowestFeeText,
            (await PoolAsync(setup)).PlanNote);

        // More arrives: the same network takes it.
        await PaidAsync(setup, "dep-2", 40m);
        await PassAsync(setup);
        var step = Assert.Single(await StepsAsync(Assert.Single(await RunsAsync()).Id));
        Assert.Equal(("bsc", 59.9m, 0.1m), (step.NetworkId, step.Amount, step.PlannedFee));

        // With the dearer network chosen on the account, a transfer goes over it.
        var listed = await UnconfirmedAsync(source: fake => fake.ClearNetworks()
            .Offer("USDT", "bsc", "BSC", withdrawFee: 0.1m, withdrawMin: 50m, withdrawPrecision: 2)
            .Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2),
            main: fake => fake.Offer("USDT", "bsc", "BSC"));
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"ForwardNetworks\" = '[\"tron\"]' WHERE \"Id\" = '{listed.Account.Id}'");
        await PaidAsync(listed, "dep-3", 20m);
        await PassAsync(listed);
        step = Assert.Single(await StepsAsync(Assert.Single(await RunsAsync()).Id));
        Assert.Equal(("tron", 19m, 1m), (step.NetworkId, step.Amount, step.PlannedFee));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_pool_no_network_takes_says_why_once_and_not_once_a_network()
    {
        // What is left of a pool after a transfer: less than any network's fee.
        var setup = await UnconfirmedAsync(source: fake => fake.ClearNetworks()
            .Offer("USDT", "tron", "TRX", withdrawFee: 0.7m, withdrawMin: 1m, withdrawPrecision: 2)
            .Offer("USDT", "bsc", "BSC", withdrawFee: 0.01m, withdrawMin: 1m, withdrawPrecision: 2)
            .Offer("USDT", "ethereum", "ETH", withdrawFee: 2m, withdrawMin: 1m, withdrawPrecision: 2),
            main: fake => fake.Offer("USDT", "bsc", "BSC").Offer("USDT", "ethereum", "ETH"));
        await PaidAsync(setup, "dep-1", 0.01m);

        await PassAsync(setup);

        Assert.Empty(await RunsAsync());
        Assert.Empty(await DestinationsAsync());
        Assert.Equal("Too little to send: the pool holds 0.01 USDT, and the network fee is 0.01 USDT on bsc, " +
                     "the network with the lowest fee of the 3 both accounts have.",
            (await PoolAsync(setup)).PlanNote);
        await AssertInvariantsAsync();
    }

    [Fact]
    public void Each_reason_no_network_takes_an_amount_is_one_sentence_about_the_network_that_comes_closest()
    {
        static AssetNetwork Net(string id, decimal fee, decimal? min = null, decimal? minDeposit = null) => new()
        {
            Asset = "USDT", Chain = id.ToUpperInvariant(), NetworkId = id, WithdrawFee = fee, WithdrawMin = min, WithdrawPrecision = 2,
            WithdrawEnabled = true, DepositEnabled = true, MinDeposit = minDeposit
        };
        static SettlementForwarding.RefusedRoute Refused(SweepPolicy policy, decimal available, AssetNetwork source, AssetNetwork? destination = null)
        {
            var route = new SweepRoute(source, destination ?? source);
            var decision = SweepPlanner.Plan(policy, available, [route]);
            Assert.False(decision.ShouldSweep);
            return new SettlementForwarding.RefusedRoute(route, decision.Refusal, policy);
        }
        var policy = new SweepPolicy { MaxFeePercent = 1m };

        // A single network is named without a count.
        Assert.Equal(["Too little to send: the pool holds 0.5 USDT, and the network fee is 1 USDT on tron."],
            SettlementForwarding.RefusalNotes("Binance", "USDT", 0.5m, [Refused(policy, 0.5m, Net("tron", 1m))]));

        // The exchange's own minimum: the lowest among the networks, with what the pool could send.
        Assert.Equal(["Binance sends at least 10 USDT on bsc, the lowest of 2 networks; after the network fee, the pool could send 4.9 USDT."],
            SettlementForwarding.RefusalNotes("Binance", "USDT", 5m,
                [Refused(policy, 5m, Net("tron", 0.05m, min: 20m)), Refused(policy, 5m, Net("bsc", 0.1m, min: 10m))]));

        // The store's own smallest transfer.
        var own = policy with { MinAmount = 50m };
        Assert.Equal(["After the network fee, 4.99 USDT could be sent, less than the \"Smallest transfer\" set in Settings (50 USDT)."],
            SettlementForwarding.RefusalNotes("Binance", "USDT", 5m, [Refused(own, 5m, Net("tron", 1m)), Refused(own, 5m, Net("bsc", 0.01m))]));

        // What the main account credits.
        Assert.Equal(["The main account is credited with at least 10 USDT on tron; less would arrive."],
            SettlementForwarding.RefusalNotes("Binance", "USDT", 5m, [Refused(policy, 5m, Net("tron", 0.01m), Net("tron", 0m, minDeposit: 10m))]));

        // Networks that fail for different reasons get a sentence each; a network whose fee is the whole
        // pool is not named beside one that came closer.
        Assert.Equal(
            [
                "The network fee of 1 USDT on tron is more than 1% of the 4 USDT that would be sent. The share is the \"Largest fee share\" in Settings.",
                "Binance sends at least 10 USDT on bsc; after the network fee, the pool could send 4.99 USDT."
            ],
            SettlementForwarding.RefusalNotes("Binance", "USDT", 5m,
            [
                Refused(policy, 5m, Net("tron", 1m)), Refused(policy, 5m, Net("ethereum", 6m)), Refused(policy, 5m, Net("bsc", 0.01m, min: 10m))
            ]));
        Assert.Empty(SettlementForwarding.RefusalNotes("Binance", "USDT", 5m, []));
    }

    [Fact]
    public async Task Addresses_that_waited_for_a_person_are_used_once_the_store_no_longer_confirms_them()
    {
        var setup = await SetupAsync();
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        Assert.Empty(await RunsAsync());
        var read = Assert.Single(await DestinationsAsync());
        // Only the network with the lowest fee is a route, so no other network's address is read.
        Assert.Empty(await DestinationsAsync("ethereum"));
        Assert.Contains((await PageAsync(setup)).Model.NeedsYou, n => n.Kind == NeedsYouKind.Destination);

        await SaveAsync(setup, s => s.ForwardAddressConfirmation = AddressConfirmation.Automatic);
        await DueAsync();
        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((false, 99m, read.Id), (run.IsProof, run.Amount, run.DestinationId));
        Assert.Single(Withdrawals(setup));
        var (model, page) = await PageAsync(setup);
        Assert.DoesNotContain(model.NeedsYou, n => n.Kind == NeedsYouKind.Destination);
        Assert.All(model.Destinations, d => Assert.False(d.CanConfirm));
        Assert.Empty(page.DeadEnds);

        // Back to confirming: the transfer on its way stays, and the address that was only read waits again.
        await SaveAsync(setup, s => s.ForwardAddressConfirmation = AddressConfirmation.Manual);
        Assert.Contains((await PageAsync(setup)).Model.NeedsYou, n => n.Kind == NeedsYouKind.Destination);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task An_address_the_exchange_changed_is_read_again_and_the_next_transfer_goes_to_the_new_one()
    {
        var address = "first-address";
        var setup = await UnconfirmedAsync(main: fake => fake.AddressFor = (asset, chain) => new DepositAddress { Asset = asset, Address = address, Chain = chain, NetworkId = "tron" });
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var first = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(first.Id));
        Assert.Equal("first-address", step.Address);
        Done(setup, step, "tx-1", 1m);
        await FollowAsync(setup, step);
        setup.Main.Exchange.Put(Arrival("arr-1", 99m, setup.Host.Now, txId: "tx-1", address: "first-address"));
        await PassAsync(setup);
        Assert.Equal(ArrivalState.Arrived, (await RunAsync(first.Id)).ArrivalState);

        // The address was read more than an hour ago; the exchange now gives another one.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementDestinations\" SET \"ReadAt\" = now() - interval '2 hours'");
        address = "second-address";
        await PaidAsync(setup, "dep-2", 50m);
        await DueAsync();
        await PassAsync(setup);

        var all = await DestinationsAsync();
        Assert.Equal(2, all.Count);
        Assert.Equal(DestinationState.Replaced, SettlementForwarding.StateOf(all.Single(d => d.Id == first.DestinationId)));
        var fresh = all.Single(d => d.Id != first.DestinationId);
        Assert.Equal((DestinationState.Read, "second-address"), (SettlementForwarding.StateOf(fresh), fresh.Address));
        var second = (await RunsAsync()).Single(r => r.Id != first.Id);
        Assert.Equal((49m, fresh.Id), (second.Amount, second.DestinationId));
        Assert.Equal("second-address", Assert.Single(await StepsAsync(second.Id)).Address);
        Assert.Equal(2, Withdrawals(setup).Count);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task An_address_that_changed_before_sending_ends_the_transfer_and_the_pool_is_sent_to_the_new_one()
    {
        var address = "first-address";
        var setup = await UnconfirmedAsync(s => s.ForwardApproval = ForwardApproval.Manual,
            main: fake => fake.AddressFor = (asset, chain) => new DepositAddress { Asset = asset, Address = address, Chain = chain, NetworkId = "tron" });
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var waiting = Assert.Single(await RunsAsync());
        Assert.Equal(SettlementRunState.AwaitingApproval, waiting.State);
        Assert.Equal("first-address", Assert.Single(await DestinationsAsync()).Address);

        // Approved two hours later, when the exchange gives another address.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementDestinations\" SET \"ReadAt\" = now() - interval '2 hours'");
        address = "second-address";
        Assert.True((await setup.Decisions.ApproveForwardAsync(Store, User, waiting.Id, waiting.UpdatedAt)).Written);
        await PassAsync(setup);

        // Nothing left for the old address.
        Assert.Empty(Withdrawals(setup));
        var ended = await RunAsync(waiting.Id);
        Assert.NotNull(ended.FinishedAt);
        Assert.Equal(0m, ended.ReservedAmount);
        Assert.NotEqual(SettlementRunState.Done, ended.State);

        await DueAsync();
        await PassAsync(setup);
        var again = (await RunsAsync()).Single(r => r.FinishedAt == null);
        Assert.Equal(SettlementRunState.AwaitingApproval, again.State);
        var all = await DestinationsAsync();
        Assert.Equal(DestinationState.Replaced, SettlementForwarding.StateOf(all.Single(d => d.Id == waiting.DestinationId)));
        Assert.Equal("second-address", all.Single(d => d.Id == again.DestinationId).Address);
        Assert.True((await setup.Decisions.ApproveForwardAsync(Store, User, again.Id, again.UpdatedAt)).Written);
        await PassAsync(setup);
        Assert.Equal("second-address", Assert.Single(await StepsAsync(again.Id)).Address);
        Assert.Single(Withdrawals(setup));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task An_address_a_receiving_account_was_given_takes_nothing_where_no_person_confirms_either()
    {
        var setup = await UnconfirmedAsync(main: fake => fake.AddressFor = (asset, chain) => new DepositAddress { Asset = asset, Address = "shared-address", Chain = chain, NetworkId = "tron" });
        await database.ExecuteAsync(
            $"INSERT INTO \"{S}\".\"AddressCache\" (\"AccountId\", \"Asset\", \"Chain\", \"NetworkId\", \"Address\", \"Memo\", \"FetchedAt\") " +
            $"VALUES ('{setup.Account.Id}', 'USDT', 'TRX', 'tron', 'shared-address', NULL, now())");
        await PaidAsync(setup, "dep-1", 100m);

        await PassAsync(setup);

        Assert.Empty(await RunsAsync());
        Assert.Empty(Withdrawals(setup));
        var suspended = Assert.Single(await DestinationsAsync());
        Assert.Equal((DestinationState.Suspended, SettlementForwarding.ReceiverAddressText), (SettlementForwarding.StateOf(suspended), suspended.SuspendedReason));
        Assert.Equal(100m, (await PoolAsync(setup)).Available);
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_transfer_not_seen_after_a_day_stops_the_next_and_replacing_the_address_sends_it()
    {
        var setup = await UnconfirmedAsync();
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var first = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(first.Id));
        Done(setup, step, "tx-late", 1m);
        await FollowAsync(setup, step);
        await PaidAsync(setup, "dep-2", 50m);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"RequestedAt\" = now() - interval '25 hours', \"AnsweredAt\" = now() - interval '25 hours'");
        await DueAsync();
        await PassAsync(setup);

        Assert.Equal(ArrivalState.Overdue, (await RunAsync(first.Id)).ArrivalState);
        Assert.Single(await RunsAsync());
        Assert.Contains((await PageAsync(setup)).Model.NeedsYou, n => n.Kind == NeedsYouKind.Arrival && n.RunId == first.Id);

        // A person replaces the address: it is read again, and the pool is sent to it with no further step.
        Assert.True((await setup.Decisions.ReplaceDestinationAsync(Store, User, first.DestinationId!)).Written);
        await PassAsync(setup);
        var second = (await RunsAsync()).Single(r => r.Id != first.Id);
        Assert.Equal(49m, second.Amount);
        Assert.NotEqual(first.DestinationId, second.DestinationId);
        Assert.Equal(2, Withdrawals(setup).Count);
        await AssertInvariantsAsync();
    }

    [Fact]
    public void A_transfer_inside_one_exchange_matches_by_amount_and_time_though_the_two_sides_name_it_differently()
    {
        var at = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var run = new SettlementRunData { Id = "r", Amount = 10m };
        var step = new SettlementStepData { Id = "s", TxId = "Off-chain transfer 111", PlannedFee = 1m, RequestedAt = at };
        var destination = new SettlementDestinationData { Id = "d", NetworkId = "tron", Address = "addr", Asset = "USDT" };
        var inside = Arrival("a", 10m, at.AddMinutes(1), txId: "Off-chain transfer 222") with { IsInternal = true };

        Assert.Equal("a", SettlementArrivals.Find(run, step, destination, [inside], [])!.DepositId);
        // Two that fit are not told apart, one that was matched before is not matched again, and a deposit
        // from a chain keeps to its transaction id.
        Assert.Null(SettlementArrivals.Find(run, step, destination, [inside, inside with { DepositId = "b" }], []));
        Assert.Null(SettlementArrivals.Find(run, step, destination, [inside], ["a"]));
        Assert.Null(SettlementArrivals.Find(run, step, destination, [inside with { Address = "elsewhere" }], []));
        Assert.Null(SettlementArrivals.Find(run, step, destination, [Arrival("a", 10m, at.AddMinutes(1), txId: "0xabc")], []));
    }

    // ---- An address and a memo the sending exchange takes as one text ----------------------------

    private const string DividedText = OkxClient.DividedDestinationText;

    /// <summary>The main account's address on tron comes with a memo; its address on ethereum has none.</summary>
    private static void MemoOnTron(FakeExchange fake, string memo) =>
        fake.AddressFor = (asset, chain) => new DepositAddress
        {
            Asset = asset,
            Chain = chain,
            NetworkId = chain == "TRX" ? "tron" : "ethereum",
            Address = chain == "TRX" ? "TMainWithMemo" : "0xmainwithoutmemo",
            Memo = chain == "TRX" ? memo : null
        };

    private Task<Setup> FromAsync(string exchange, string memo, Action<SettlementSettings>? change = null) =>
        SetupAsync(s =>
        {
            s.ForwardAddressConfirmation = AddressConfirmation.Automatic;
            change?.Invoke(s);
        }, exchange: exchange, main: fake => MemoOnTron(fake, memo));

    [Fact]
    public async Task An_address_whose_memo_OKX_could_divide_elsewhere_takes_no_transfer_from_OKX_and_the_pool_says_why()
    {
        var setup = await FromAsync("okx", "77:88");
        await PaidAsync(setup, "dep-1", 100m);

        await PassAsync(setup);

        // Nothing was planned only to be cancelled, and nothing was asked of the exchange.
        Assert.Empty(await RunsAsync());
        Assert.Empty(Withdrawals(setup));
        var pool = await PoolAsync(setup);
        Assert.Equal((100m, 0m), (pool.Available, pool.Reserved));
        var why = string.Format(System.Globalization.CultureInfo.InvariantCulture, SettlementForwarding.NotNamedText, "tron", DividedText);
        Assert.Equal(why, pool.PlanNote);

        // However often the pool comes due, it stays at that one sentence.
        await DueAsync();
        await PassAsync(setup);
        await DueAsync();
        await PassAsync(setup);
        Assert.Empty(await RunsAsync());
        Assert.Empty(Withdrawals(setup));
        Assert.Equal(why, (await PoolAsync(setup)).PlanNote);

        // With another network allowed on the account the transfer takes that one, whose address has no memo.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"ForwardNetworks\" = '[\"tron\",\"ethereum\"]' WHERE \"Id\" = '{setup.Account.Id}'");
        await DueAsync();
        await PassAsync(setup);
        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal(("ethereum", "0xmainwithoutmemo", (string?)null, SettlementStepState.Accepted), (step.NetworkId, step.Address, step.Memo, step.State));
        var asked = Assert.Single(Withdrawals(setup));
        Assert.Equal(("0xmainwithoutmemo", (string?)null), (asked.Address, asked.Memo));
        // Why the cheaper network was passed over stays on the pool.
        Assert.Contains(why, (await PoolAsync(setup)).PlanNote);
        await AssertInvariantsAsync();
    }

    [Theory]
    // OKX joins the two with a colon: a memo without one leaves one place to divide the text at.
    [InlineData("okx", "778899")]
    // WhiteBIT takes the memo in a field of its own, whatever it holds.
    [InlineData("whitebit", "77:88")]
    [InlineData("whitebit", "778899")]
    public async Task A_memo_the_sending_exchange_can_name_goes_with_the_transfer_as_it_is(string exchange, string memo)
    {
        var setup = await FromAsync(exchange, memo);
        await PaidAsync(setup, "dep-1", 100m);

        await PassAsync(setup);

        var run = Assert.Single(await RunsAsync());
        var step = Assert.Single(await StepsAsync(run.Id));
        Assert.Equal(("tron", "TMainWithMemo", memo, SettlementStepState.Accepted), (step.NetworkId, step.Address, step.Memo, step.State));
        var asked = Assert.Single(Withdrawals(setup));
        Assert.Equal(("TMainWithMemo", memo, "TRX"), (asked.Address, asked.Memo, asked.Chain));
        await AssertInvariantsAsync();
    }

    [Fact]
    public async Task A_transfer_planned_to_an_address_OKX_could_divide_elsewhere_is_cancelled_before_anything_is_asked()
    {
        // A transfer that waits for approval was planned to an address that is fine; by the time it is
        // approved the row holds a memo OKX could divide elsewhere, as a transfer planned by an earlier
        // version to such an address would.
        var setup = await FromAsync("okx", "778899", s => s.ForwardApproval = ForwardApproval.Manual);
        await PaidAsync(setup, "dep-1", 100m);
        await PassAsync(setup);
        var waiting = Assert.Single(await RunsAsync());
        Assert.Equal(SettlementRunState.AwaitingApproval, waiting.State);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementDestinations\" SET \"Memo\" = '77:88' WHERE \"Id\" = '{waiting.DestinationId}'");

        var approved = await setup.Decisions.ApproveForwardAsync(Store, User, waiting.Id, waiting.UpdatedAt);
        Assert.True(approved.Written, approved.Refusal);
        // The approval itself found nothing wrong: it is the worker that cancels, before it asks anything.
        Assert.Null(approved.Cancelled);
        await PassAsync(setup);
        await PassAsync(setup);

        var cancelled = await RunAsync(waiting.Id);
        Assert.Equal((SettlementRunState.Cancelled, 0m), (cancelled.State, cancelled.ReservedAmount));
        Assert.Contains(DividedText, cancelled.Reason);
        Assert.Empty(await StepsAsync(waiting.Id));
        Assert.Empty(Withdrawals(setup));
        var pool = await PoolAsync(setup);
        Assert.Equal((100m, 0m), (pool.Available, pool.Reserved));
        await AssertInvariantsAsync();
    }

    // ---- A lookup by the exchange's own id that says "not listed" --------------------------------

    private async Task<List<SettlementPauseData>> PausesAsync()
    {
        await using var db = database.CreateContext();
        return await db.SettlementPauses.AsNoTracking().Where(p => p.LiftedAt == null).ToListAsync();
    }

    /// <summary>As if the time between two lookups of withdrawals by client id had passed.</summary>
    private Task WithdrawalLookupsMayGoAsync() =>
        database.ExecuteAsync($"UPDATE \"{S}\".\"ExchangeAccountLimits\" SET \"WithdrawalLookupNotBefore\" = NULL");

    [Fact]
    public async Task A_transfer_settled_as_not_sent_that_the_exchange_answers_not_listed_for_has_not_turned_up_and_one_it_lists_again_has()
    {
        var setup = await UnconfirmedAsync();
        setup.Money.NamesUnlistedById = true;
        await PaidAsync(setup, "dep-1", 100m);
        // The answer is lost, and a lookup finds the withdrawal in a state that says nothing: the step
        // learns the exchange's id. Then the exchange stops listing it.
        setup.Money.Next(MoneyScript.Lost with { WithdrawalState = WithdrawalState.Unknown });
        await PassAsync(setup);
        var first = Assert.Single(await RunsAsync());
        var old = Assert.Single(await StepsAsync(first.Id));
        await FollowAsync(setup, old);
        old = Assert.Single(await StepsAsync(first.Id));
        Assert.NotNull(old.ExternalId);
        setup.Money.Change(old.ClientId!, r => r.NeverListed = true);
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"SettlementSteps\" SET \"State\" = 'Unknown', \"RequestedAt\" = now() - interval '6 minutes' WHERE \"Id\" = '{old.Id}'");
        await FollowAsync(setup, old);
        old = Assert.Single(await StepsAsync(first.Id));
        Assert.Equal(SettlementStepState.Unknown, old.State);

        // A person looked at the exchange and settles it as not sent; the exchange gave the amount back.
        var decided = await setup.Decisions.StepDidNotHappenAsync(Store, User, old.Id, old.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        setup.Money.SetBalance("USDT", 100m);
        Assert.Equal(SettlementStepState.NotSent, (await StepsAsync(first.Id)).Single().State);

        // Before the next transfer leaves, the old one is looked up by the exchange's id, and the
        // exchange answers "not listed": it has not turned up, and the next transfer is sent.
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"SettlementSteps\" SET \"LastLookupAt\" = now() - interval '6 minutes' WHERE \"Id\" = '{old.Id}'");
        await WithdrawalLookupsMayGoAsync();
        var lookups = setup.Money.LookupCalls;
        await PassAsync(setup);
        Assert.NotNull((await RunAsync(first.Id)).FinishedAt);
        await DueAsync();
        await PassAsync(setup);
        await PassAsync(setup);

        Assert.True(setup.Money.LookupCalls > lookups);
        Assert.Empty(await PausesAsync());
        Assert.Equal(SettlementStepState.NotSent, (await StepsAsync(first.Id)).Single().State);
        var second = (await RunsAsync()).Single(r => r.Id != first.Id);
        var next = Assert.Single(await StepsAsync(second.Id));
        Assert.Equal(SettlementStepState.Accepted, next.State);
        Assert.Equal(2, Withdrawals(setup).Count);

        // Listed again under that id, it has turned up: it takes its result and the account is paused.
        setup.Money.Change(old.ClientId!, r =>
        {
            r.NeverListed = false;
            r.WithdrawalState = WithdrawalState.Completed;
            r.TxId = "tx-late";
            r.Fee = 1m;
        });
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"SettlementSteps\" SET \"NextLookupAt\" = now() - interval '1 second', \"LastLookupAt\" = now() - interval '6 minutes' WHERE \"Id\" = '{old.Id}'");
        await WithdrawalLookupsMayGoAsync();
        await PassAsync(setup);

        Assert.Equal(SettlementStepState.Done, (await StepsAsync(first.Id)).Single().State);
        var pause = Assert.Single(await PausesAsync());
        Assert.Equal((SettlementPauseData.AccountScope(setup.Account.AccountKey), SettlementPauseReason.LateResult), (pause.Scope, pause.Reason));
        Assert.Equal(2, Withdrawals(setup).Count);
    }
}
