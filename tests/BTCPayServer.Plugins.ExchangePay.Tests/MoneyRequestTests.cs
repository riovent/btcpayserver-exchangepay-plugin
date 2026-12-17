using System.Net;
using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The engine of the requests that move money:
/// a request is sent at most once, only a refusal, a result, a lookup or two lookups that prove it
/// absent settle it, and the hold, the leases, the two clocks, the back-off and the mark of a refused key
/// stop what must not leave. Time passes by moving the rows' times back, never by waiting.
/// </summary>
public sealed partial class MoneyRequestTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-money";
    private const string S = ExchangePayConstants.DatabaseSchema;

    private sealed class Booking : ISettlementBooking
    {
        private readonly List<(string StepId, SettlementStepState State, decimal? Sold)> _booked = [];

        public IReadOnlyList<(string StepId, SettlementStepState State, decimal? Sold)> Booked
        {
            get { lock (_booked) return _booked.ToArray(); }
        }

        public Task BookAsync(ExchangePayDbContext db, SettlementRunData run, SettlementStepData step, CancellationToken cancellationToken)
        {
            lock (_booked)
                _booked.Add((step.Id, step.State, step.Sold));
            return Task.CompletedTask;
        }
    }

    private sealed record Setup(TestHost Host, TestAccount Account, MoneyRequests Engine, Booking Booking, SteppedDatabase Stepped,
        string RunId, string HoldKey)
    {
        public FakeMoneyDesk Money => Account.Exchange.Money;
    }

    private async Task<Setup> SetupAsync(decimal btc = 1m)
    {
        var stepped = new SteppedDatabase(database);
        var host = await TestHost.CreateAsync(database,
            configure: services => services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(stepped));
        await SyncAsync(host);
        var account = await host.AddAccountAsync(Store);
        account.Exchange.Money.Database = database;
        account.Exchange.Money.SetBalance("BTC", btc);
        var hold = AccountService.HoldKey(account.View.Exchange, account.View.AccountUid, account.AccountKey);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayTrade\" = true, \"MayWithdraw\" = true");
        await using (var db = database.CreateContext())
        {
            var settings = new ExchangePayStoreSettings();
            settings.Settlement.Enabled = true;
            settings.Settlement.Convert = true;
            settings.Settlement.Forward = true;
            settings.Settlement.MainAccountId = "main-account";
            db.StoreSettings.Add(new StoreSettingsData { StoreId = Store, Settings = settings.ToJson() });
            db.SettlementPools.Add(new SettlementPoolData
            {
                Id = "pool-1", StoreId = Store, AccountKey = account.AccountKey, Asset = "BTC", Available = 0m, Reserved = 1m, UpdatedAt = host.Now
            });
            db.SettlementRuns.Add(new SettlementRunData
            {
                Id = "run-1", StoreId = Store, AccountId = account.Id, AccountKey = account.AccountKey, HoldKey = hold,
                Kind = SettlementRunKind.Convert, Asset = "BTC", TargetAsset = "USDT", PoolId = "pool-1", Amount = 1m,
                ReservedAmount = 1m, State = SettlementRunState.Running, CreatedAt = host.Now, UpdatedAt = host.Now
            });
            await db.SaveChangesAsync();
        }
        var engine = host.Get<MoneyRequests>();
        Assert.True(await engine.TakeRunAsync("run-1"));
        Assert.True(await engine.TakeHoldAsync("run-1"));
        return new Setup(host, account, engine, new Booking(), stepped, "run-1", hold);
    }

    /// <summary>The test's clock reads what the database's reads, as on a server whose clock is right.</summary>
    private async Task SyncAsync(TestHost host) => host.Time.Now = await DbNowAsync();

    private async Task<DateTimeOffset> DbNowAsync() =>
        new(DateTime.SpecifyKind(await database.ScalarAsync<DateTime>("SELECT now()"), DateTimeKind.Utc));

    private static SettlementStepData Sale(decimal amount = 0.5m, int seq = 1) =>
        new() { Seq = seq, Kind = SettlementStepKind.Sell, Asset = "BTC", Amount = amount, Market = "BTCUSDT" };

    private static SettlementStepData Withdrawal(decimal amount = 0.5m, int seq = 1) =>
        new() { Seq = seq, Kind = SettlementStepKind.Withdraw, Asset = "BTC", Amount = amount, Chain = "BTC", NetworkId = "bitcoin", Address = "bc1q-main" };

    private static SettlementStepData Transfer(SettlementStepKind kind, decimal amount = 0.5m, int seq = 1) =>
        new()
        {
            Seq = seq, Kind = kind, Asset = "BTC", Amount = amount,
            FromWallet = kind == SettlementStepKind.TransferToTrading ? WalletKind.Funding : WalletKind.Trading,
            ToWallet = kind == SettlementStepKind.TransferToTrading ? WalletKind.Trading : WalletKind.Funding
        };

    private async Task<SettlementStepData> AddAsync(Setup setup, SettlementStepData draft) =>
        await setup.Engine.AddStepAsync(setup.RunId, draft) ?? throw new InvalidOperationException("The step was not added.");

    private async Task<StepProgress> SendAsync(Setup setup, string stepId)
    {
        await SyncAsync(setup.Host);
        return await setup.Engine.SendAsync(stepId, setup.Booking);
    }

    private async Task<StepProgress> FollowAsync(Setup setup, string stepId, bool due = true)
    {
        if (due)
            await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"NextLookupAt\" = now() WHERE \"Id\" = '{stepId}' AND \"NextLookupAt\" IS NOT NULL");
        await SyncAsync(setup.Host);
        return await setup.Engine.FollowAsync(stepId, setup.Booking);
    }

    /// <summary>Lets time pass for a step: every time it holds moves back.</summary>
    private Task PassAsync(string stepId, TimeSpan by) =>
        database.ExecuteAsync(
            $"UPDATE \"{S}\".\"SettlementSteps\" SET \"RequestedAt\" = \"RequestedAt\" - interval '{by.TotalSeconds} seconds', " +
            $"\"BalanceBeforeAt\" = \"BalanceBeforeAt\" - interval '{by.TotalSeconds} seconds', " +
            $"\"LookupUntil\" = \"LookupUntil\" - interval '{by.TotalSeconds} seconds', \"AbsentSeenAt\" = \"AbsentSeenAt\" - interval '{by.TotalSeconds} seconds', " +
            $"\"LastLookupAt\" = \"LastLookupAt\" - interval '{by.TotalSeconds} seconds' WHERE \"Id\" = '{stepId}'; " +
            // What was credited to the account by now was credited that much longer ago as well.
            $"UPDATE \"{S}\".\"Deposits\" SET \"CreditedSeenAt\" = \"CreditedSeenAt\" - interval '{by.TotalSeconds} seconds'");

    private async Task<SettlementStepData> StepAsync(string stepId)
    {
        await using var db = database.CreateContext();
        return await db.SettlementSteps.AsNoTracking().SingleAsync(s => s.Id == stepId);
    }

    private async Task<AccountData> AccountAsync(string accountId)
    {
        await using var db = database.CreateContext();
        return await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == accountId);
    }

    private async Task<ExchangeAccountLimitData> LimitsAsync(string holdKey)
    {
        await using var db = database.CreateContext();
        return await db.ExchangeAccountLimits.AsNoTracking().SingleAsync(l => l.HoldKey == holdKey);
    }

    private async Task<List<SettlementPauseData>> PausesAsync()
    {
        await using var db = database.CreateContext();
        return await db.SettlementPauses.AsNoTracking().Where(p => p.LiftedAt == null).ToListAsync();
    }

    private static Task<StepProgress> MakeUnknownAsync(Setup setup, string stepId, MoneyScript script)
    {
        setup.Money.Next(script);
        return setup.Engine.SendAsync(stepId, setup.Booking);
    }

    // ---- Client ids ----------------------------------------------------------------

    [Fact]
    public void A_client_id_names_its_installation_and_is_never_the_same_twice()
    {
        var installation = new string('k', InstallationId.Length);
        var ids = Enumerable.Range(0, 2000).Select(_ => ClientIds.New(installation)).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(ids, id =>
        {
            Assert.Equal(32, id.Length);
            Assert.StartsWith("epkkkkkkkk", id);
            Assert.True(ClientIds.IsValid(id));
            Assert.All(id, c => Assert.Contains(c, "abcdefghijklmnopqrstuvwxyz234567"));
        });
        Assert.Throws<ArgumentException>(() => ClientIds.New("not-an-installation"));
        Assert.False(ClientIds.IsValid("ep" + new string('1', 30)));
    }

    [Fact]
    public async Task A_step_is_written_as_planned_with_a_client_id_of_this_installation()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        var installation = await InstallationId.GetOrCreateAsync(database.Factory, CancellationToken.None);
        var stored = await StepAsync(step.Id);
        Assert.Equal(SettlementStepState.Planned, stored.State);
        Assert.StartsWith("ep" + installation[..8], stored.ClientId);
        Assert.Null(stored.RequestedAt);
        Assert.NotEqual(stored.ClientId, (await AddAsync(setup, Sale(seq: 2))).ClientId);

        // Another process may not add steps to a run it does not hold.
        Assert.Null(await setup.Host.Fork().Get<MoneyRequests>().AddStepAsync(setup.RunId, Sale(seq: 3)));
    }

    // ---- Sending and answers ---------------------------------------------

    [Fact]
    public async Task An_answered_sale_ends_done_and_is_booked_once_and_was_committed_as_sending_before_it_left()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale(0.4m));
        var before = await DbNowAsync();

        var progress = await SendAsync(setup, step.Id);

        Assert.Equal(SettlementStepState.Done, progress.State);
        var stored = await StepAsync(step.Id);
        Assert.Equal(0.4m, stored.Sold);
        Assert.Equal(0.8m, stored.Received);
        Assert.Equal(1m, stored.BalanceBefore);
        Assert.NotNull(stored.RequestedAt);
        // The time of that balance is the database's, taken before the exchange was asked for it.
        Assert.InRange(stored.BalanceBeforeAt!.Value, before, stored.RequestedAt!.Value);
        Assert.Equal(stored.RequestedAt + MoneyRequests.LookupSpan, stored.LookupUntil);
        Assert.Equal([(step.Id, SettlementStepState.Done, (decimal?)0.4m)], setup.Booking.Booked);
        Assert.Single(setup.Money.Calls);
        Assert.Empty(setup.Money.Violations);
        // A sale keeps the hold: the run goes on with it.
        Assert.Equal(AccountLimits.RunHolder(setup.RunId), (await LimitsAsync(setup.HoldKey)).HeldBy);
        Assert.Contains(setup.Host.Logs.Of<MoneyRequests>(), l => l.Everything.Contains(stored.ExternalId!));
    }

    [Fact]
    public async Task A_sale_whose_answer_is_lost_is_looked_up_found_and_booked_once_and_never_sent_again()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());

        Assert.Equal(SettlementStepState.Unknown, (await MakeUnknownAsync(setup, step.Id, MoneyScript.Lost with { ListedAfterLookups = 1 })).State);
        Assert.Empty(setup.Booking.Booked);
        Assert.Equal(SettlementStepState.Unknown, (await FollowAsync(setup, step.Id)).State);
        // Asked again, a step that is not planned is not sent again.
        Assert.Equal(SettlementStepState.Unknown, (await SendAsync(setup, step.Id)).State);
        Assert.Equal(SettlementStepState.Done, (await FollowAsync(setup, step.Id)).State);
        Assert.Equal(SettlementStepState.Done, (await FollowAsync(setup, step.Id)).State);

        Assert.Single(setup.Booking.Booked);
        Assert.Single(setup.Money.Calls);
        Assert.Empty(setup.Money.Violations);
    }

    [Fact]
    public async Task A_sale_that_stays_open_is_polled_and_its_end_is_booked()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        var progress = await MakeUnknownAsync(setup, step.Id, new MoneyScript { SaleState = SpotOrderState.Pending, Sold = 0m });
        Assert.Equal(SettlementStepState.Accepted, progress.State);
        Assert.Null(progress.NeedsPerson);
        var clientId = (await StepAsync(step.Id)).ClientId;

        Assert.Equal(SettlementStepState.Accepted, (await FollowAsync(setup, step.Id)).State);
        await PassAsync(step.Id, TimeSpan.FromMinutes(31));
        Assert.Equal(MoneyRequests.SaleOpenText, (await FollowAsync(setup, step.Id)).NeedsPerson);

        setup.Money.Change(clientId, r => { r.SaleState = SpotOrderState.Failed; r.Sold = 0.2m; r.Received = 0.4m; });
        Assert.Equal(SettlementStepState.Failed, (await FollowAsync(setup, step.Id)).State);
        // Failed, but something was sold: that part is booked.
        Assert.Equal([(step.Id, SettlementStepState.Failed, (decimal?)0.2m)], setup.Booking.Booked);
    }

    [Fact]
    public async Task A_withdrawal_gives_the_hold_up_once_the_exchange_takes_it_and_ends_with_its_transaction()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Withdrawal());
        Assert.Equal(SettlementStepState.Accepted, (await SendAsync(setup, step.Id)).State);
        Assert.Null((await LimitsAsync(setup.HoldKey)).HeldBy);
        var clientId = (await StepAsync(step.Id)).ClientId;

        setup.Money.Change(clientId, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "tx-1"; r.Fee = 0.0001m; });
        Assert.Equal(SettlementStepState.Done, (await FollowAsync(setup, step.Id)).State);
        var stored = await StepAsync(step.Id);
        Assert.Equal("tx-1", stored.TxId);
        Assert.Equal(0.0001m, stored.Fee);
        Assert.Single(setup.Booking.Booked);
    }

    /// <param name="named">The exchange answers "not listed" by its own id, as most do, and not nothing.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_withdrawal_the_exchange_no_longer_lists_needs_a_person_after_an_hour_and_is_never_called_not_sent(bool named)
    {
        var setup = await SetupAsync();
        setup.Money.NamesUnlistedById = named;
        var step = await AddAsync(setup, Withdrawal());
        await SendAsync(setup, step.Id);
        var clientId = (await StepAsync(step.Id)).ClientId;
        setup.Money.Change(clientId, r => r.NeverListed = true);

        Assert.Equal(SettlementStepState.Accepted, (await FollowAsync(setup, step.Id)).State);
        Assert.NotNull((await StepAsync(step.Id)).AbsentSeenAt);
        await PassAsync(step.Id, TimeSpan.FromMinutes(61));
        var first = (await StepAsync(step.Id)).AbsentSeenAt;
        var progress = await FollowAsync(setup, step.Id);
        Assert.Equal(SettlementStepState.Accepted, progress.State);
        Assert.Equal(MoneyRequests.WithdrawalNotListedText, progress.NeedsPerson);
        // The hour counts from the first lookup that did not show it, not from the last.
        Assert.Equal(first, (await StepAsync(step.Id)).AbsentSeenAt);

        // Listed again, it is followed as before.
        setup.Money.Change(clientId, r => r.NeverListed = false);
        progress = await FollowAsync(setup, step.Id);
        Assert.Null(progress.NeedsPerson);
        Assert.Null((await StepAsync(step.Id)).AbsentSeenAt);
    }

    [Fact]
    public async Task A_transfer_the_exchange_cannot_tell_about_stays_unknown()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Transfer(SettlementStepKind.TransferToTrading));
        var progress = await MakeUnknownAsync(setup, step.Id, new MoneyScript { TransferState = WalletTransferState.Unknown });
        Assert.Equal(SettlementStepState.Unknown, progress.State);
        Assert.Equal(SettlementStepState.Unknown, (await FollowAsync(setup, step.Id)).State);
        Assert.Empty(setup.Booking.Booked);
    }

    [Fact]
    public async Task A_refused_request_ends_refused_and_nothing_else_happens()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        Assert.Equal(SettlementStepState.Refused, (await MakeUnknownAsync(setup, step.Id, MoneyScript.Refused)).State);
        Assert.Empty(setup.Booking.Booked);
        Assert.Equal(1m, setup.Money.Balance("BTC"));
        Assert.Equal(SettlementStepState.Refused, (await FollowAsync(setup, step.Id)).State);
        Assert.Equal(0, setup.Money.LookupCalls);
    }

    // ---- What is kept of an error ------------------------------------------------------

    private const string NamesTheRequest = "POST https://exchange.invalid/api/v3/order?apiKey=key-4f1c9a77&signature=5f2b8d1c9e failed";

    public static TheoryData<Exception, string> ErrorsThatLeaveTheOutcomeOpen() => new()
    {
        // Of what a framework throws only its kind is told: its words can name the request it failed on.
        { new HttpRequestException(NamesTheRequest), "The exchange could not be reached." },
        { new TaskCanceledException(NamesTheRequest), "The exchange did not answer in time." },
        { new InvalidOperationException(NamesTheRequest), "Unexpected error (InvalidOperationException)." },
        { new IOException(NamesTheRequest), "Unexpected error (IOException)." },
        { new System.Text.Json.JsonException(NamesTheRequest), "Unexpected error (JsonException)." },
        // What an exchange said is told as it said it, with its code and the status of its answer.
        {
            new ExchangeApiException(ExchangeKind.Binance, HttpStatusCode.BadGateway, "-1001", "Internal error; unable to process your request.", outcomeUnknown: true),
            "Binance: Internal error; unable to process your request. (code -1001) [HTTP 502]"
        }
    };

    [Theory]
    [MemberData(nameof(ErrorsThatLeaveTheOutcomeOpen))]
    public async Task Of_an_error_that_leaves_the_outcome_open_the_step_keeps_what_every_other_place_keeps(Exception thrown, string kept)
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());

        var progress = await MakeUnknownAsync(setup, step.Id, MoneyScript.NotHappened with { Error = thrown });

        Assert.Equal(SettlementStepState.Unknown, progress.State);
        var stored = await StepAsync(step.Id);
        Assert.Equal(kept, stored.Error);
        Assert.DoesNotContain("exchange.invalid", stored.Error);
        Assert.DoesNotContain("5f2b8d1c9e", stored.Error);
    }

    [Fact]
    public void An_error_becomes_the_same_answer_for_a_step_and_for_a_payout()
    {
        // Both senders go through this one place.
        var open = MoneyRequests.FromException(new InvalidOperationException(NamesTheRequest));
        Assert.Equal((SettlementStepState.Unknown, "Unexpected error (InvalidOperationException)."), (open.State, open.Error));

        // A refusal keeps the exchange's own words, on one line and no longer than any other error text.
        var refused = MoneyRequests.FromException(new ExchangeApiException(ExchangeKind.Okx, HttpStatusCode.BadRequest, "51008",
            "Order failed.\r\nInsufficient balance. " + new string('x', 2 * ErrorText.MaxLength)));
        Assert.Equal(SettlementStepState.Refused, refused.State);
        Assert.StartsWith("Order failed. Insufficient balance. xxx", refused.Error);
        Assert.Equal(ErrorText.MaxLength + 3, refused.Error!.Length);
        Assert.Equal("51008", refused.RawStatus);
    }

    // ---- The proof of absence ------------------------------------------------------

    [Fact]
    public async Task Two_lookups_five_minutes_apart_that_do_not_find_a_request_prove_it_was_not_sent()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        Assert.Equal(SettlementStepState.Unknown, (await MakeUnknownAsync(setup, step.Id, MoneyScript.NotHappened)).State);

        // Too early: a null this soon after the request proves nothing.
        Assert.Equal(SettlementStepState.Unknown, (await FollowAsync(setup, step.Id)).State);
        Assert.Null((await StepAsync(step.Id)).AbsentSeenAt);

        await PassAsync(step.Id, TimeSpan.FromMinutes(5));
        var progress = await FollowAsync(setup, step.Id);
        Assert.Equal(SettlementStepState.Unknown, progress.State);
        Assert.Equal(MoneyRequests.UnknownNeedsPersonText, progress.NeedsPerson);
        Assert.NotNull((await StepAsync(step.Id)).AbsentSeenAt);

        // A second null less than five minutes after the first proves nothing either.
        Assert.Equal(SettlementStepState.Unknown, (await FollowAsync(setup, step.Id)).State);

        await PassAsync(step.Id, TimeSpan.FromMinutes(5));
        Assert.Equal(SettlementStepState.NotSent, (await FollowAsync(setup, step.Id)).State);
        var stored = await StepAsync(step.Id);
        Assert.Equal(MoneyRequests.ProvenAbsentText, stored.Error);
        // One last lookup is planned shortly before its lookups end.
        Assert.Equal(stored.LookupUntil - MoneyRequests.LastLateLookupBefore, stored.NextLookupAt);
        Assert.Single(setup.Money.Calls);
        Assert.Empty(setup.Booking.Booked);
    }

    [Fact]
    public async Task A_balance_lower_than_before_the_request_keeps_it_unknown_for_a_person()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        await MakeUnknownAsync(setup, step.Id, MoneyScript.NotHappened);
        await PassAsync(step.Id, TimeSpan.FromMinutes(5));
        await FollowAsync(setup, step.Id);
        setup.Money.SetBalance("BTC", 0.9m);
        await PassAsync(step.Id, TimeSpan.FromMinutes(5));

        var progress = await FollowAsync(setup, step.Id);
        Assert.Equal(SettlementStepState.Unknown, progress.State);
        Assert.Equal(MoneyRequests.BalanceObjectsText, progress.NeedsPerson);

        // The balance comes back: later nulls still prove nothing, a person decides.
        setup.Money.SetBalance("BTC", 1m);
        await PassAsync(step.Id, TimeSpan.FromMinutes(10));
        Assert.Equal(SettlementStepState.Unknown, (await FollowAsync(setup, step.Id)).State);
    }

    [Fact]
    public async Task A_lookup_that_throws_settles_nothing()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        await MakeUnknownAsync(setup, step.Id, MoneyScript.NotHappened);
        await PassAsync(step.Id, TimeSpan.FromMinutes(5));
        await FollowAsync(setup, step.Id);
        var firstNull = (await StepAsync(step.Id)).AbsentSeenAt;
        await PassAsync(step.Id, TimeSpan.FromMinutes(5));

        setup.Money.LookupError = new HttpRequestException("The exchange is down.");
        Assert.Equal(SettlementStepState.Unknown, (await FollowAsync(setup, step.Id)).State);
        Assert.Equal(SettlementStepState.Unknown, (await FollowAsync(setup, step.Id)).State);
        Assert.NotNull(firstNull);

        setup.Money.LookupError = null;
        Assert.Equal(SettlementStepState.NotSent, (await FollowAsync(setup, step.Id)).State);
    }

    [Fact]
    public async Task Nulls_about_a_request_sent_before_the_key_changed_prove_nothing()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        await MakeUnknownAsync(setup, step.Id, MoneyScript.NotHappened);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"KeyChangedAt\" = now()");
        await PassAsync(step.Id, TimeSpan.FromMinutes(5));
        await FollowAsync(setup, step.Id);
        await PassAsync(step.Id, TimeSpan.FromMinutes(5));
        Assert.Equal(SettlementStepState.Unknown, (await FollowAsync(setup, step.Id)).State);
        Assert.Null((await StepAsync(step.Id)).AbsentSeenAt);
    }

    [Fact]
    public async Task After_its_lookups_end_an_unknown_request_is_no_longer_looked_up_and_waits_for_a_person()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        await MakeUnknownAsync(setup, step.Id, MoneyScript.NotHappened);
        await PassAsync(step.Id, TimeSpan.FromHours(24));
        var calls = setup.Money.LookupCalls;
        var progress = await FollowAsync(setup, step.Id);
        Assert.Equal(MoneyRequests.LookupsEndedText, progress.NeedsPerson);
        Assert.Equal(calls, setup.Money.LookupCalls);
        Assert.Null((await StepAsync(step.Id)).NextLookupAt);
    }

    // ---- The send guard and the two clocks -------------------------------

    [Fact]
    public async Task A_request_that_did_not_leave_within_ten_seconds_by_the_databases_clock_goes_back_to_planned()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        setup.Stepped.BeforeNextQuery(t => t.Contains("now() - s.\"RequestedAt\""),
            () => database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"RequestedAt\" = \"RequestedAt\" - interval '11 seconds' WHERE \"Id\" = '{step.Id}'"));

        Assert.Equal(SettlementStepState.Planned, (await SendAsync(setup, step.Id)).State);
        Assert.Empty(setup.Money.Calls);
        var stored = await StepAsync(step.Id);
        Assert.Null(stored.RequestedAt);
        Assert.Null(stored.BalanceBefore);
        Assert.Null(stored.BalanceBeforeAt);

        // Planned again, it is sent the next time, under the same client id.
        Assert.Equal(SettlementStepState.Done, (await SendAsync(setup, step.Id)).State);
        Assert.Equal([$"sell {stored.ClientId}"], setup.Money.Calls);
    }

    [Fact]
    public async Task A_request_that_did_not_leave_within_ten_seconds_by_this_servers_clock_goes_back_to_planned()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        setup.Stepped.BeforeNextQuery(t => t.Contains("now() - s.\"RequestedAt\""),
            () => { setup.Host.Time.MonotonicAhead += TimeSpan.FromSeconds(11); return Task.CompletedTask; });

        Assert.Equal(SettlementStepState.Planned, (await SendAsync(setup, step.Id)).State);
        Assert.Empty(setup.Money.Calls);
    }

    [Fact]
    public async Task A_request_whose_run_was_taken_over_before_it_left_is_left_alone_and_not_sent()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        setup.Stepped.BeforeNextQuery(t => t.Contains("now() - s.\"RequestedAt\""),
            () => database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementRuns\" SET \"LeaseOwner\" = 'other-process'"));

        var progress = await SendAsync(setup, step.Id);
        Assert.True(progress.LeaseLost);
        Assert.Empty(setup.Money.Calls);
        Assert.Equal(SettlementStepState.Sending, (await StepAsync(step.Id)).State);
    }

    [Fact]
    public async Task With_the_clocks_apart_nothing_is_sent_and_nulls_prove_nothing_but_a_lookup_that_finds_still_books()
    {
        var setup = await SetupAsync();
        var waiting = await AddAsync(setup, Sale(0.1m, seq: 1));
        var lost = await AddAsync(setup, Sale(0.2m, seq: 2));
        var absent = await AddAsync(setup, Sale(0.3m, seq: 3));
        await MakeUnknownAsync(setup, lost.Id, MoneyScript.Lost);
        await MakeUnknownAsync(setup, absent.Id, MoneyScript.NotHappened);
        await PassAsync(absent.Id, TimeSpan.FromMinutes(5));

        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementSteps\" SET \"NextLookupAt\" = now()");
        setup.Host.Time.Now = await DbNowAsync() + TimeSpan.FromSeconds(31);
        Assert.Equal(SettlementStepState.Planned, (await setup.Engine.SendAsync(waiting.Id, setup.Booking)).State);
        Assert.Equal(SettlementStepState.Unknown, (await setup.Engine.FollowAsync(absent.Id, setup.Booking)).State);
        Assert.Null((await StepAsync(absent.Id)).AbsentSeenAt);
        setup.Host.Time.Now = await DbNowAsync() + TimeSpan.FromSeconds(31);
        Assert.Equal(SettlementStepState.Done, (await setup.Engine.FollowAsync(lost.Id, setup.Booking)).State);

        Assert.Equal(2, setup.Money.Calls.Count);
        Assert.Single(setup.Booking.Booked);
        Assert.Contains(setup.Host.Logs.Of<SettlementClock>(), l => l.Level == LogLevel.Error && l.Everything.Contains("differ by"));
    }

    // ---- Leases and the hold ---------------------------------------------------------

    [Fact]
    public async Task Another_process_can_take_neither_a_held_run_nor_its_hold_and_takes_the_run_once_the_lease_runs_out()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        var other = setup.Host.Fork().Get<MoneyRequests>();
        Assert.NotEqual(setup.Engine.LeaseOwner, other.LeaseOwner);

        Assert.False(await other.TakeRunAsync(setup.RunId));
        Assert.False(await other.TakeHoldAsync(setup.RunId));
        Assert.True((await other.SendAsync(step.Id, setup.Booking)).LeaseLost);
        Assert.True(await setup.Engine.RenewRunAsync(setup.RunId));

        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementRuns\" SET \"LeaseUntil\" = now() - interval '1 second'");
        Assert.True(await other.TakeRunAsync(setup.RunId));
        Assert.False(await setup.Engine.RenewRunAsync(setup.RunId));
        Assert.True((await setup.Engine.SendAsync(step.Id, setup.Booking)).LeaseLost);
        Assert.Empty(setup.Money.Calls);

        // The hold is the run's, not the process's: the new holder of the run sends under it.
        Assert.True(await other.TakeHoldAsync(setup.RunId));
        await SyncAsync(setup.Host);
        Assert.Equal(SettlementStepState.Done, (await other.SendAsync(step.Id, setup.Booking)).State);
        Assert.True(await other.ReleaseHoldAsync(setup.RunId));
        Assert.Null((await LimitsAsync(setup.HoldKey)).HeldBy);
    }

    [Fact]
    public async Task A_run_without_the_hold_of_its_account_sends_nothing()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        await database.ExecuteAsync($"UPDATE \"{S}\".\"ExchangeAccountLimits\" SET \"HeldBy\" = 'payout:p-1'");
        Assert.Equal(SettlementStepState.Planned, (await SendAsync(setup, step.Id)).State);
        Assert.Empty(setup.Money.Calls);
    }

    [Fact]
    public async Task A_step_found_in_sending_by_whoever_holds_the_run_becomes_unknown_and_is_never_sent()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        await database.ExecuteAsync(
            $"UPDATE \"{S}\".\"SettlementSteps\" SET \"State\" = 'Sending', \"RequestedAt\" = now(), \"LookupUntil\" = now() + interval '23 hours', \"BalanceBefore\" = 1");

        var progress = await FollowAsync(setup, step.Id, due: false);
        Assert.Equal(SettlementStepState.Unknown, progress.State);
        Assert.Empty(setup.Money.Calls);
        Assert.Equal(SettlementStepState.Unknown, (await SendAsync(setup, step.Id)).State);
        Assert.Empty(setup.Money.Calls);
    }

    // ---- Rate limits and a refused key ---------------------------------------------

    [Fact]
    public async Task An_exchange_that_asks_for_fewer_requests_gets_none_until_the_back_off_ends()
    {
        var setup = await SetupAsync();
        var first = await AddAsync(setup, Sale(0.1m, seq: 1));
        var second = await AddAsync(setup, Sale(0.1m, seq: 2));
        setup.Money.Next(MoneyScript.Refused with { Error = FakeMoneyDesk.Refusal(HttpStatusCode.TooManyRequests, "-1003", "Too many requests.") });
        Assert.Equal(SettlementStepState.Refused, (await SendAsync(setup, first.Id)).State);
        var limits = await LimitsAsync(setup.HoldKey);
        Assert.NotNull(limits.RateLimitedUntil);
        Assert.Equal(TimeSpan.FromMinutes(2), limits.Backoff);

        var progress = await SendAsync(setup, second.Id);
        Assert.Equal(SettlementStepState.Planned, progress.State);
        Assert.Equal(limits.RateLimitedUntil, progress.NextAt);
        Assert.Single(setup.Money.Calls);
        Assert.Equal(0, setup.Money.BalanceCalls - 1);

        await database.ExecuteAsync($"UPDATE \"{S}\".\"ExchangeAccountLimits\" SET \"RateLimitedUntil\" = now() - interval '1 second'");
        Assert.Equal(SettlementStepState.Done, (await SendAsync(setup, second.Id)).State);
        Assert.Equal(AccountLimits.FirstBackoff, (await LimitsAsync(setup.HoldKey)).Backoff);
    }

    [Fact]
    public async Task A_key_the_exchange_refuses_for_a_sale_stops_money_requests_until_it_passes_a_test()
    {
        var setup = await SetupAsync();
        var first = await AddAsync(setup, Sale(0.1m, seq: 1));
        var second = await AddAsync(setup, Sale(0.1m, seq: 2));
        var back = await AddAsync(setup, Transfer(SettlementStepKind.TransferToFunding, 0.1m, seq: 3));
        setup.Money.Next(MoneyScript.Refused with { Error = FakeMoneyDesk.Refusal(HttpStatusCode.Unauthorized, "-2015", "Invalid API-key.") });

        Assert.Equal(SettlementStepState.Refused, (await SendAsync(setup, first.Id)).State);
        var account = await AccountAsync(setup.Account.Id);
        Assert.NotNull(account.MoneyKeyRefusedAt);
        Assert.Null(account.AuthFailedAt);

        Assert.Equal(SettlementStepState.Cancelled, (await SendAsync(setup, second.Id)).State);
        // The transfer back to the funding wallet still goes.
        Assert.Equal(SettlementStepState.Done, (await SendAsync(setup, back.Id)).State);

        Assert.True((await setup.Host.Accounts.TestStoredKeyAsync(Store, setup.Account.Id)).Ok);
        Assert.Null((await AccountAsync(setup.Account.Id)).MoneyKeyRefusedAt);
    }

    // ---- What must hold before a request leaves --------------------

    [Fact]
    public async Task A_wallet_that_holds_less_than_the_step_cancels_it_and_pauses_the_account()
    {
        var setup = await SetupAsync(btc: 0.3m);
        var step = await AddAsync(setup, Sale(0.5m));
        var progress = await SendAsync(setup, step.Id);
        Assert.Equal(SettlementStepState.Cancelled, progress.State);
        Assert.Equal(MoneyRequests.BalanceLowerText, progress.Note);
        Assert.Empty(setup.Money.Calls);
        var pause = Assert.Single(await PausesAsync());
        Assert.Equal(SettlementPauseData.AccountScope(setup.Account.AccountKey), pause.Scope);
        Assert.Equal(SettlementPauseReason.BalanceLowerThanLedger, pause.Reason);
    }

    [Fact]
    public async Task A_transfer_back_that_finds_too_little_needs_a_person_and_pauses_nothing()
    {
        var setup = await SetupAsync(btc: 0.3m);
        var step = await AddAsync(setup, Transfer(SettlementStepKind.TransferToFunding, 0.5m));
        var progress = await SendAsync(setup, step.Id);
        Assert.Equal(SettlementStepState.Cancelled, progress.State);
        Assert.NotNull(progress.NeedsPerson);
        Assert.Empty(await PausesAsync());
    }

    [Fact]
    public async Task A_balance_that_cannot_be_read_keeps_the_step_planned()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        setup.Money.BalanceError = new HttpRequestException("down");
        var progress = await SendAsync(setup, step.Id);
        Assert.Equal(SettlementStepState.Planned, progress.State);
        Assert.NotNull(progress.NextAt);
        Assert.Empty(setup.Money.Calls);
    }

    [Fact]
    public async Task Settlement_switched_off_or_a_pause_cancels_a_sale_but_not_a_transfer_back()
    {
        var setup = await SetupAsync();
        var sale = await AddAsync(setup, Sale(0.1m, seq: 1));
        var back = await AddAsync(setup, Transfer(SettlementStepKind.TransferToFunding, 0.1m, seq: 2));
        await database.ExecuteAsync(
            $"INSERT INTO \"{S}\".\"SettlementPauses\" (\"Id\", \"Scope\", \"Reason\", \"Detail\", \"CreatedAt\") VALUES ('pause-1', 'store:{Store}', 'ByPerson', '', now())");

        Assert.Equal(SettlementStepState.Cancelled, (await SendAsync(setup, sale.Id)).State);
        Assert.Equal(SettlementStepState.Done, (await SendAsync(setup, back.Id)).State);
        Assert.Single(setup.Money.Calls);

        await database.ExecuteAsync($"DELETE FROM \"{S}\".\"SettlementPauses\"");
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayTrade\" = false");
        Assert.Equal(SettlementStepState.Cancelled, (await SendAsync(setup, (await AddAsync(setup, Sale(0.1m, seq: 3))).Id)).State);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"SettlementPools\" SET \"Shortfall\" = 1");
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MayTrade\" = true");
        Assert.Equal(SettlementStepState.Cancelled, (await SendAsync(setup, (await AddAsync(setup, Sale(0.1m, seq: 4))).Id)).State);
        Assert.Single(setup.Money.Calls);
    }

    // ---- Late results --------------------------------------------------------------

    [Fact]
    public async Task A_request_settled_as_not_sent_that_turns_up_later_is_booked_pauses_the_account_and_stops_the_next_request()
    {
        var setup = await SetupAsync();
        var old = await AddAsync(setup, Sale(0.2m, seq: 1));
        await MakeUnknownAsync(setup, old.Id, MoneyScript.Lost with { NeverListed = true });
        await PassAsync(old.Id, TimeSpan.FromMinutes(5));
        await FollowAsync(setup, old.Id);
        await PassAsync(old.Id, TimeSpan.FromMinutes(5));
        // The balance did not go down as far as the engine can see (another credit came in).
        setup.Money.SetBalance("BTC", 1m);
        Assert.Equal(SettlementStepState.NotSent, (await FollowAsync(setup, old.Id)).State);

        setup.Money.Change((await StepAsync(old.Id)).ClientId, r => r.NeverListed = false);
        // Looked up at most once in five minutes: the last lookup was the second null.
        await PassAsync(old.Id, MoneyRequests.LateLookupSpacing);
        var next = await AddAsync(setup, Sale(0.1m, seq: 2));
        var progress = await SendAsync(setup, next.Id);

        Assert.Equal(SettlementStepState.Cancelled, progress.State);
        Assert.Equal(MoneyRequests.LateResultText, progress.Note);
        Assert.Equal(SettlementStepState.Done, (await StepAsync(old.Id)).State);
        Assert.Equal([(old.Id, SettlementStepState.Done, (decimal?)0.2m)], setup.Booking.Booked);
        var pause = Assert.Single(await PausesAsync());
        Assert.Equal(SettlementPauseReason.LateResult, pause.Reason);
        Assert.Single(setup.Money.Calls);
    }

    [Fact]
    public async Task A_request_settled_as_not_sent_is_looked_up_before_the_next_one_at_most_once_in_five_minutes()
    {
        var setup = await SetupAsync();
        var old = await AddAsync(setup, Sale(0.2m, seq: 1));
        await MakeUnknownAsync(setup, old.Id, MoneyScript.NotHappened);
        await PassAsync(old.Id, TimeSpan.FromMinutes(5));
        await FollowAsync(setup, old.Id);
        await PassAsync(old.Id, TimeSpan.FromMinutes(5));
        Assert.Equal(SettlementStepState.NotSent, (await FollowAsync(setup, old.Id)).State);

        await PassAsync(old.Id, MoneyRequests.LateLookupSpacing);
        var lookups = setup.Money.LookupCalls;
        var first = await AddAsync(setup, Sale(0.1m, seq: 2));
        Assert.Equal(SettlementStepState.Done, (await SendAsync(setup, first.Id)).State);
        Assert.Equal(lookups + 1, setup.Money.LookupCalls);
        var second = await AddAsync(setup, Sale(0.1m, seq: 3));
        Assert.Equal(SettlementStepState.Done, (await SendAsync(setup, second.Id)).State);
        Assert.Equal(lookups + 1, setup.Money.LookupCalls);
    }

    // ---- The write that stores an answer fails --------------------------------------

    [Fact]
    public async Task When_the_answer_cannot_be_stored_the_log_keeps_the_exchanges_id_and_the_step_ends_unknown()
    {
        var setup = await SetupAsync();
        var step = await AddAsync(setup, Sale());
        await using (await database.RefuseUpdatesAsync("SettlementSteps", "NEW.\"State\" = 'Done'"))
        {
            var progress = await SendAsync(setup, step.Id);
            Assert.Equal(SettlementStepState.Unknown, progress.State);
        }
        var exchangeId = Assert.Single(setup.Money.Requests).Id;
        Assert.Contains(setup.Host.Logs.Of<MoneyRequests>(), l => l.Level == LogLevel.Information && l.Everything.Contains(exchangeId));
        Assert.Equal(exchangeId, (await StepAsync(step.Id)).ExternalId);
        Assert.Empty(setup.Booking.Booked);

        Assert.Equal(SettlementStepState.Done, (await FollowAsync(setup, step.Id)).State);
        Assert.Single(setup.Booking.Booked);
        Assert.Single(setup.Money.Calls);
    }

    // ---- The schedule of lookups ----------------------------------------

    [Fact]
    public void Lookups_and_polls_follow_their_schedule()
    {
        var requested = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        SettlementStepData Step(SettlementStepKind kind, SettlementStepState state) =>
            new() { Kind = kind, State = state, RequestedAt = requested, LookupUntil = requested + MoneyRequests.LookupSpan };

        var unknown = Step(SettlementStepKind.Sell, SettlementStepState.Unknown);
        Assert.Equal(requested + TimeSpan.FromSeconds(5), MoneyRequests.NextLookup(unknown, requested, 1));
        Assert.Equal(requested + TimeSpan.FromSeconds(30), MoneyRequests.NextLookup(unknown, requested, 4));
        Assert.Equal(requested + TimeSpan.FromMinutes(3), MoneyRequests.NextLookup(unknown, requested + TimeSpan.FromMinutes(2), 9));
        Assert.Equal(requested + TimeSpan.FromMinutes(21), MoneyRequests.NextLookup(unknown, requested + TimeSpan.FromMinutes(11), 20));
        Assert.Equal(requested + MoneyRequests.LookupSpan - TimeSpan.FromSeconds(30),
            MoneyRequests.NextLookup(unknown, requested + MoneyRequests.LookupSpan - TimeSpan.FromMinutes(5), 99));
        Assert.Null(MoneyRequests.NextLookup(unknown, requested + MoneyRequests.LookupSpan, 99));

        var withdrawal = Step(SettlementStepKind.Withdraw, SettlementStepState.Accepted);
        Assert.Equal(requested + TimeSpan.FromSeconds(30), MoneyRequests.NextLookup(withdrawal, requested, 1));
        Assert.Equal(requested + TimeSpan.FromMinutes(10), MoneyRequests.NextLookup(withdrawal, requested, 4));
        Assert.Equal(requested + TimeSpan.FromHours(26), MoneyRequests.NextLookup(withdrawal, requested + TimeSpan.FromHours(25), 50));

        var sale = Step(SettlementStepKind.Sell, SettlementStepState.Accepted);
        Assert.Equal(requested + TimeSpan.FromSeconds(1), MoneyRequests.NextLookup(sale, requested, 1));
        Assert.Equal(requested + TimeSpan.FromSeconds(10), MoneyRequests.NextLookup(sale, requested, 3));
        Assert.Equal(requested + TimeSpan.FromMinutes(41), MoneyRequests.NextLookup(sale, requested + TimeSpan.FromMinutes(31), 9));

        var transfer = Step(SettlementStepKind.TransferToTrading, SettlementStepState.Accepted);
        Assert.Equal(requested + TimeSpan.FromSeconds(5), MoneyRequests.NextLookup(transfer, requested, 3));
        Assert.Equal(requested + TimeSpan.FromSeconds(30), MoneyRequests.NextLookup(transfer, requested, 4));
    }
}
