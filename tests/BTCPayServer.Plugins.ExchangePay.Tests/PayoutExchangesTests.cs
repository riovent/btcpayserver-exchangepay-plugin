using System.Net;
using BTCPayServer.Client.Models;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Payouts;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges;
using ExchangePay.Core.Exchanges.Okx;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The payout path for every exchange the plugin knows: which of them pay at all, and that the ones that
/// do go the whole way the same, each by its own way of taking the fee. The exchanges are pretend ones;
/// what the real adapters put on the wire has its own tests.
/// </summary>
public sealed partial class PayoutWithdrawalTests
{
    private const string TonAddress = "UQBvW8Z5huBkMJYdnfAEM5JqTNkuWX3diqYENkWsIL0XggGG";

    /// <summary>The exchanges that pay payouts, and how each takes the fee of a withdrawal.</summary>
    private static readonly IReadOnlyDictionary<string, PayoutFeeMode> Paying = new Dictionary<string, PayoutFeeMode>
    {
        ["okx"] = PayoutFeeMode.OnTop,
        ["whitebit"] = PayoutFeeMode.FromAmount
    };

    public static TheoryData<string> EveryExchange() => new(ExchangeRegistry.All.Select(d => d.Id));

    public static TheoryData<string> PayingExchanges() => new(Paying.Keys);

    private static void PaysOverTon(FakeExchange fake) =>
        fake.Offer("USDT", "ton", "TON", withdrawFee: 0.5m, withdrawMin: 1m, withdrawPrecision: 2, memoRequired: true);

    private static async Task<PayoutStartResult> StartToAsync(Setup setup, string payoutId, decimal amount, string destination, decimal fee = 1m)
    {
        setup.Gateway.Put(Store, payoutId, "USDT", amount, destination);
        return await setup.Payouts.StartAsync(Seen(setup, payoutId, amount, fee) with { Destination = destination });
    }

    private static PayoutOffers OffersOf(Setup setup) => setup.Host.Get<PayoutOffers>();

    // ---- Which exchanges pay ---------------------------------------------------------------------

    [Fact]
    public void The_exchanges_taken_as_paying_here_are_the_ones_whose_fee_mode_is_known()
    {
        var known = ExchangeRegistry.All.Where(d => d.WithdrawFeeMode != WithdrawFeeMode.Unknown).Select(d => d.Id).Order().ToArray();
        Assert.Equal(Paying.Keys.Order().ToArray(), known);
        Assert.All(Paying, p => Assert.Equal(p.Value, PayoutPlanner.FeeModeOf(p.Key)));
        // Eleven exchanges: a twelfth has to be put on one side or the other.
        Assert.Equal(11, ExchangeRegistry.All.Count);
    }

    [Theory]
    [MemberData(nameof(EveryExchange))]
    public async Task An_exchange_pays_payouts_only_where_it_is_known_how_it_takes_the_fee(string exchange)
    {
        var setup = await SetupAsync(exchange);
        var poolId = await AddPoolAsync(setup, 100m);
        var name = ExchangeRegistry.Find(exchange)!.DisplayName;
        await OffersOf(setup).RefreshAsync();

        var started = await StartAsync(setup, "p1", 25m);

        if (!Paying.TryGetValue(exchange, out var mode))
        {
            // The account withdraws, the key may, the switch is on: the exchange is the only thing in the way.
            Assert.False(OffersOf(setup).IsOffered(Store, "USDT"));
            Assert.Equal((PayoutStartOutcome.Refused, string.Format(PayoutPlanner.FeeModeUnknownText, name)), (started.Outcome, started.Refusal));
            await PassAsync(setup);
            Assert.Empty(await RowsAsync());
            Assert.Empty(setup.Money.Calls);
            Assert.Empty(setup.Gateway.Marks);
            Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
            Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
            return;
        }

        Assert.True(OffersOf(setup).IsOffered(Store, "USDT"));
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        var asked = mode == PayoutFeeMode.OnTop ? 25m : 26m;
        Assert.Equal((mode, asked, 26m), (started.Plan!.FeeMode, started.Plan.RequestAmount, started.Plan.PoolAmount));

        await PassAsync(setup);

        var request = Assert.Single(Withdrawals(setup));
        Assert.Equal(("USDT", asked, "TRX", TronAddress, (string?)null), (request.Asset, request.Amount, request.Chain, request.Address, request.Memo));
        var row = await RowAsync(started.RowId!);
        Assert.Equal((PayoutWithdrawalState.Accepted, request.Id, request.ClientId), (row.State, row.ExternalId, row.ClientId));

        setup.Money.Change(row.ClientId, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "tx-" + exchange; r.Fee = 1m; });
        await AgeAsync(TimeSpan.FromMinutes(1));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Completed, "tx-" + exchange, (decimal?)1m), (row.State, row.TxId, row.Fee));
        Assert.Null(PayoutWithdrawals.Difference(row, name));
        Assert.Equal((74m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        var payout = setup.Gateway["p1"];
        Assert.Equal((PayoutState.Completed, row.Id), (payout.State, PayoutProof.RowIdOf(payout.Proof)));
        Assert.Single(setup.Money.Calls);
        Assert.Empty(setup.Money.Violations);
        Assert.Null(await HolderAsync(setup));
        await BooksAreRightAsync(setup);
    }

    // ---- The whole way, at each paying exchange --------------------------------------------------

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task The_address_the_memo_and_the_network_reach_the_exchange_as_the_payout_names_them(string exchange)
    {
        var setup = await SetupAsync(exchange, configure: PaysOverTon);
        var destination = $"ton:{TonAddress}?memo=778899";

        var started = await StartToAsync(setup, "p1", 12.5m, destination, fee: 0.5m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(("ton", "TON", TonAddress, "778899"), (row.NetworkId, row.Chain, row.Address, row.Memo));

        await PassAsync(setup);

        var request = Assert.Single(Withdrawals(setup));
        var asked = Paying[exchange] == PayoutFeeMode.OnTop ? 12.5m : 13m;
        Assert.Equal((asked, "TON", TonAddress, "778899", row.ClientId), (request.Amount, request.Chain, request.Address, request.Memo, request.ClientId));
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(row.Id)).State);
        Assert.Empty(setup.Money.Violations);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task A_refusal_of_the_exchange_gives_everything_back_at_each_paying_exchange(string exchange)
    {
        var setup = await SetupAsync(exchange);
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.Refused with { Error = FakeMoneyDesk.Refusal(HttpStatusCode.BadRequest, "58350", "Insufficient balance.") });

        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Refused, row.State);
        Assert.Contains("Insufficient balance.", row.Error);
        Assert.NotNull(row.FinishedAt);
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Null(setup.Gateway["p1"].Proof);
        Assert.Null(await HolderAsync(setup));
        // A refusal for the balance says nothing against the key.
        await using (var db = database.CreateContext())
            Assert.Null((await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == setup.Account.Id)).MoneyKeyRefusedAt);
        await BooksAreRightAsync(setup);

        // It can be sent again, as a new withdrawal with a new client id.
        var again = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m));
        Assert.Equal(PayoutStartOutcome.Started, again.Outcome);
        await PassAsync(setup);
        Assert.Equal(2, setup.Money.Calls.Count);
        Assert.Equal(2, setup.Money.Calls.Distinct().Count());
        Assert.Empty(setup.Money.Violations);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task A_lost_answer_is_found_by_its_client_id_and_the_request_is_sent_once_at_each_paying_exchange(string exchange)
    {
        var setup = await SetupAsync(exchange);
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.Lost);

        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal((PayoutWithdrawalState.Unknown, (string?)null), (row.State, row.ExternalId));
        Assert.Equal(AccountLimits.PayoutHolder(row.Id), await HolderAsync(setup));
        Assert.Equal(26m, (await PoolAsync(poolId)).Reserved);
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);

        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);
        Assert.NotNull(row.ExternalId);
        Assert.Null(await HolderAsync(setup));

        setup.Money.Change(row.ClientId, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "tx-found"; r.Fee = 1m; });
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);

        Assert.Equal(PayoutWithdrawalState.Completed, (await RowAsync(row.Id)).State);
        Assert.Equal(PayoutState.Completed, setup.Gateway["p1"].State);
        Assert.Equal((74m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Single(setup.Money.Calls);
        Assert.Empty(setup.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task A_request_no_lookup_finds_is_never_sent_again_and_waits_for_a_person_at_each_paying_exchange(string exchange)
    {
        var setup = await SetupAsync(exchange);
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.NotHappened);
        await PassAsync(setup);

        for (var i = 0; i < 6; i++)
        {
            await AgeAsync(TimeSpan.FromMinutes(6));
            await PassAsync(setup);
        }

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Unknown, row.State);
        Assert.Null(row.FinishedAt);
        Assert.Equal(MoneyRequests.UnknownNeedsPersonText, PayoutWithdrawals.NeedsDecision(row, setup.Host.Now));
        Assert.Equal((74m, 26m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.InProgress, setup.Gateway["p1"].State);
        Assert.Equal(AccountLimits.PayoutHolder(row.Id), await HolderAsync(setup));
        Assert.Single(setup.Money.Calls);

        // A person looked at the exchange and says that it did not happen: everything is given back.
        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.NotSent, (await RowAsync(row.Id)).State);
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Null(await HolderAsync(setup));
        Assert.Single(setup.Money.Calls);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task A_withdrawal_that_fails_at_the_exchange_gives_everything_back_at_each_paying_exchange(string exchange)
    {
        var setup = await SetupAsync(exchange);
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);

        setup.Money.Change(row.ClientId, r => r.WithdrawalState = WithdrawalState.Failed);
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.Failed, row.State);
        Assert.NotNull(row.FinishedAt);
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Null(setup.Gateway["p1"].Proof);
        await using (var db = database.CreateContext())
            Assert.Empty(await db.SettlementEntries.AsNoTracking().Where(e => e.PayoutWithdrawalId == row.Id).ToListAsync());
        Assert.Single(setup.Money.Calls);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task What_the_exchange_changed_between_the_press_and_the_request_takes_the_withdrawal_back(string exchange)
    {
        var name = ExchangeRegistry.Find(exchange)!.DisplayName;

        // The network no longer takes withdrawals.
        var setup = await SetupAsync(exchange);
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        setup.Account.Exchange.ClearNetworks();
        setup.Account.Exchange.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2, withdrawEnabled: false);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, row.State);
        Assert.StartsWith($"{name} does not send USDT on", row.Error);
        Assert.Empty(setup.Money.Calls);
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Null(await HolderAsync(setup));
        await BooksAreRightAsync(setup);

        // The exchange no longer names a flat fee for the network.
        setup = await SetupAsync(exchange);
        started = await StartAsync(setup, "p2", 25m);
        setup.Account.Exchange.ClearNetworks();
        setup.Account.Exchange.Offer("USDT", "tron", "TRX", withdrawFee: null, withdrawMin: 5m, withdrawPrecision: 2);
        await PassAsync(setup);
        row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, row.State);
        Assert.StartsWith(string.Format(PayoutPlanner.NoFlatFeeText, name, "USDT", "Tron (TRC20)")[..20], row.Error);
        Assert.Empty(setup.Money.Calls);

        // The minimum rose above the amount.
        setup = await SetupAsync(exchange);
        started = await StartAsync(setup, "p3", 25m);
        setup.Account.Exchange.ClearNetworks();
        setup.Account.Exchange.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 30m, withdrawPrecision: 2);
        await PassAsync(setup);
        row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, row.State);
        Assert.StartsWith($"{name} sends at least", row.Error);
        Assert.Empty(setup.Money.Calls);

        // The balance went elsewhere.
        setup = await SetupAsync(exchange);
        started = await StartAsync(setup, "p4", 25m);
        setup.Money.SetBalance("USDT", 3m);
        await PassAsync(setup);
        row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, row.State);
        Assert.NotNull(row.Error);
        Assert.Empty(setup.Money.Calls);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p4"].State);
    }

    [Fact]
    public async Task With_the_fee_out_of_the_amount_the_amount_and_the_fee_together_must_fit_the_decimals()
    {
        // 25 fits two decimals, and 25 + 0.125 does not: the exchange would cut what it is asked for.
        var setup = await SetupAsync("whitebit", configure: fake =>
        {
            fake.ClearNetworks();
            fake.Offer("USDT", "tron", "TRX", withdrawFee: 0.125m, withdrawMin: 5m, withdrawPrecision: 2);
        });
        var refused = await StartAsync(setup, "p1", 25m, fee: 0.125m);
        Assert.Equal((PayoutStartOutcome.Refused, string.Format(PayoutPlanner.TooManyDecimalsText, "WhiteBIT", "USDT", "Tron (TRC20)", 2)),
            (refused.Outcome, refused.Refusal));
        await PassAsync(setup);
        Assert.Empty(setup.Money.Calls);

        // With the fee on top the fee is not part of what is asked for: 25 is asked, and 25.125 leaves.
        var onTop = await SetupAsync("okx", configure: fake =>
        {
            fake.ClearNetworks();
            fake.Offer("USDT", "tron", "TRX", withdrawFee: 0.125m, withdrawMin: 5m, withdrawPrecision: 2);
        });
        var started = await StartAsync(onTop, "p1", 25m, fee: 0.125m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        Assert.Equal((PayoutFeeMode.OnTop, 25m, 25.125m, 0.125m),
            (started.Plan!.FeeMode, started.Plan.RequestAmount, started.Plan.Total, started.Plan.Fee));
        await PassAsync(onTop);
        Assert.Equal(25m, Assert.Single(Withdrawals(onTop)).Amount);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task The_minimum_of_the_exchange_is_held_against_the_amount_of_the_payout(string exchange)
    {
        var setup = await SetupAsync(exchange);
        var name = ExchangeRegistry.Find(exchange)!.DisplayName;

        Assert.StartsWith($"{name} sends at least", (await StartAsync(setup, "below", 4.99m)).Refusal);
        Assert.Equal(PayoutStartOutcome.Started, (await StartAsync(setup, "exact", 5m)).Outcome);
        await PassAsync(setup);
        Assert.Equal(Paying[exchange] == PayoutFeeMode.OnTop ? 5m : 6m, Assert.Single(Withdrawals(setup)).Amount);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task The_most_the_exchange_sends_in_one_withdrawal_is_held_against_the_amount_the_request_names(string exchange)
    {
        var setup = await SetupAsync(exchange, configure: fake =>
        {
            fake.ClearNetworks();
            fake.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2, withdrawMax: 50m);
        });
        var name = ExchangeRegistry.Find(exchange)!.DisplayName;
        // With the fee on top the request names the payout; with the fee out of the amount it names both.
        var most = Paying[exchange] == PayoutFeeMode.OnTop ? 50m : 49m;

        var above = await StartAsync(setup, "above", most + 0.01m);
        Assert.Equal((PayoutStartOutcome.Refused, string.Format(PayoutPlanner.AboveMaximumText, name, "50", "USDT", "Tron (TRC20)", "50.01")),
            (above.Outcome, above.Refusal));
        await PassAsync(setup);
        Assert.Empty(setup.Money.Calls);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["above"].State);

        Assert.Equal(PayoutStartOutcome.Started, (await StartAsync(setup, "exact", most)).Outcome);
        await PassAsync(setup);
        Assert.Equal(50m, Assert.Single(Withdrawals(setup)).Amount);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    [MemberData(nameof(PayingExchanges))]
    public async Task A_limit_that_fell_below_a_payout_that_waits_takes_the_payout_back_before_anything_is_asked(string exchange)
    {
        var setup = await SetupAsync(exchange);
        var name = ExchangeRegistry.Find(exchange)!.DisplayName;
        var started = await StartAsync(setup, "p1", 25m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);

        setup.Account.Exchange.ClearNetworks();
        setup.Account.Exchange.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2, withdrawMax: 20m);
        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, row.State);
        Assert.StartsWith($"{name} sends at most 20 USDT in one withdrawal on", row.Error);
        Assert.Empty(setup.Money.Calls);
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        await BooksAreRightAsync(setup);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_limit_that_is_not_a_positive_figure_refuses_no_payout(int limit)
    {
        var setup = await SetupAsync(configure: fake =>
        {
            fake.ClearNetworks();
            fake.Offer("USDT", "tron", "TRX", withdrawFee: 1m, withdrawMin: 5m, withdrawPrecision: 2, withdrawMax: limit);
        });
        Assert.Equal(PayoutStartOutcome.Started, (await StartAsync(setup, "p1", 400m)).Outcome);
        await PassAsync(setup);
        Assert.Equal(400m, Assert.Single(Withdrawals(setup)).Amount);
    }

    // ---- The site of the account -----------------------------------------------------------------

    [Fact]
    public async Task An_account_whose_site_does_not_withdraw_is_refused_before_anything_is_written()
    {
        // What was stored when the account was saved says that it withdraws; the client of today does not.
        var setup = await SetupAsync();
        setup.Account.Exchange.SupportsWithdrawal = false;

        var refused = await StartAsync(setup, "p1", 25m);

        Assert.Equal((PayoutStartOutcome.Refused, SettlementForwarding.CannotWithdrawText), (refused.Outcome, refused.Refusal));
        Assert.Empty(await RowsAsync());
        Assert.Empty(setup.Gateway.Marks);
        Assert.Equal(0, setup.Money.BalanceCalls);

        // Saved as an account that cannot withdraw, it is refused by what is stored.
        var stored = await SetupAsync(configure: fake => fake.SupportsWithdrawal = false);
        refused = await StartAsync(stored, "p1", 25m);
        Assert.Equal((PayoutStartOutcome.Refused, SettlementForwarding.CannotWithdrawText), (refused.Outcome, refused.Refusal));
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task A_queued_withdrawal_is_taken_back_when_the_site_of_its_account_no_longer_withdraws()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        var started = await StartAsync(setup, "p1", 25m);
        setup.Account.Exchange.SupportsWithdrawal = false;

        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal((PayoutWithdrawalState.TakenBack, SettlementForwarding.CannotWithdrawText), (row.State, row.Error));
        Assert.Null(row.RequestedAt);
        Assert.Empty(setup.Money.Calls);
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Null(await HolderAsync(setup));
        await BooksAreRightAsync(setup);
    }

    // ---- An address and a memo the exchange's API cannot name without doubt ----------------------

    [Theory]
    [InlineData("ton:" + TonAddress + "?memo=12:34")]
    [InlineData("ton:0:6f5bc67986e06430961d9df00433926a4cd92e597ddd8aa6043645ac20bd1782?memo=778899")]
    public async Task OKX_is_not_asked_for_a_withdrawal_whose_address_and_memo_it_could_divide_elsewhere(string destination)
    {
        var setup = await SetupAsync("okx", configure: PaysOverTon);

        var refused = await StartToAsync(setup, "p1", 12.5m, destination, fee: 0.5m);

        Assert.Equal((PayoutStartOutcome.Refused, OkxClient.DividedDestinationText), (refused.Outcome, refused.Refusal));
        Assert.Empty(await RowsAsync());
        Assert.Empty(setup.Gateway.Marks);
        Assert.Empty(setup.Money.Calls);
    }

    [Fact]
    public async Task An_address_with_a_colon_and_no_memo_is_sent_by_OKX_as_it_is()
    {
        var setup = await SetupAsync("okx", configure: PaysOverTon);
        const string raw = "0:6f5bc67986e06430961d9df00433926a4cd92e597ddd8aa6043645ac20bd1782";

        var started = await StartToAsync(setup, "p1", 12.5m, "ton:" + raw, fee: 0.5m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        await PassAsync(setup);

        var request = Assert.Single(Withdrawals(setup));
        Assert.Equal((raw, (string?)null), (request.Address, request.Memo));
    }

    [Fact]
    public async Task An_exchange_that_takes_the_memo_apart_from_the_address_is_sent_a_colon_as_it_is()
    {
        var setup = await SetupAsync("whitebit", configure: PaysOverTon);

        var started = await StartToAsync(setup, "p1", 12.5m, $"ton:{TonAddress}?memo=12:34", fee: 0.5m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        await PassAsync(setup);

        var request = Assert.Single(Withdrawals(setup));
        Assert.Equal((TonAddress, "12:34", 13m), (request.Address, request.Memo, request.Amount));
    }

    [Fact]
    public async Task A_queued_withdrawal_OKX_could_divide_elsewhere_is_taken_back_and_never_asked_for()
    {
        // A row as an earlier version could have written it.
        var setup = await SetupAsync("okx", configure: PaysOverTon);
        var started = await StartToAsync(setup, "p1", 12.5m, $"ton:{TonAddress}?memo=778899", fee: 0.5m);
        Assert.Equal(PayoutStartOutcome.Started, started.Outcome);
        await database.ExecuteAsync($"UPDATE \"{S}\".\"PayoutWithdrawals\" SET \"Memo\" = '77:8899' WHERE \"Id\" = '{started.RowId}'");

        await PassAsync(setup);

        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.TakenBack, row.State);
        Assert.Empty(setup.Money.Calls);
        Assert.Null(await HolderAsync(setup));
    }

    // ---- What BTCPay's page offers ---------------------------------------------------------------

    [Fact]
    public async Task A_key_the_exchange_refused_keeps_the_payout_method_on_BTCPays_page_and_send_says_why()
    {
        var setup = await SetupAsync();
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"MoneyKeyRefusedAt\" = now() WHERE \"Id\" = '{setup.Account.Id}'");

        await OffersOf(setup).RefreshAsync();

        // Without the method the payouts that await payment could not even be seen on BTCPay's page.
        Assert.True(OffersOf(setup).IsOffered(Store, "USDT"));
        var refused = await StartAsync(setup, "p1", 25m);
        Assert.Equal((PayoutStartOutcome.Refused, SettlementForwarding.KeyRefusedText), (refused.Outcome, refused.Refusal));
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task The_payout_method_stays_offered_while_a_withdrawal_of_the_store_is_on_its_way()
    {
        var setup = await SetupAsync();
        var started = await StartAsync(setup, "p1", 25m);
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Accepted, row.State);

        // The store's only paying account is switched off: no payout can be sent any more.
        await database.ExecuteAsync($"UPDATE \"{S}\".\"Accounts\" SET \"Enabled\" = false WHERE \"Id\" = '{setup.Account.Id}'");
        await OffersOf(setup).RefreshAsync();
        Assert.True(OffersOf(setup).IsOffered(Store, "USDT"));
        Assert.False(OffersOf(setup).IsOffered(Store, "USDC"));
        Assert.False(OffersOf(setup).IsOffered("another-store", "USDT"));

        // Once the withdrawal has ended there is nothing left of the method to show.
        setup.Money.Change(row.ClientId, r => { r.WithdrawalState = WithdrawalState.Completed; r.TxId = "tx"; r.Fee = 1m; });
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Completed, (await RowAsync(row.Id)).State);
        await OffersOf(setup).RefreshAsync();
        Assert.False(OffersOf(setup).IsOffered(Store, "USDT"));
    }

    // ---- At the same moment ----------------------------------------------------------------------

    [Fact]
    public async Task Two_presses_on_send_at_the_same_moment_write_one_withdrawal()
    {
        var setup = await SetupAsync();
        setup.Gateway.Put(Store, "p1", "USDT", 25m, Destination);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => setup.Payouts.StartAsync(Seen(setup, "p1", 25m)))));

        Assert.Single(results, r => r.Outcome == PayoutStartOutcome.Started);
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(PayoutWithdrawalState.Queued, row.State);
        await PassAsync(setup);
        Assert.Single(setup.Money.Calls);
        Assert.Empty(setup.Money.Violations);
        await BooksAreRightAsync(setup);
    }

    [Fact]
    public async Task Two_processes_that_work_at_the_same_moment_send_a_withdrawal_once()
    {
        var setup = await SetupAsync();
        var poolId = await AddPoolAsync(setup, 100m);
        for (var i = 1; i <= 3; i++)
            Assert.Equal(PayoutStartOutcome.Started, (await StartAsync(setup, "p" + i, 10m)).Outcome);
        var second = setup.Host.Fork();
        await SyncAsync(setup.Host);

        for (var pass = 0; pass < 4; pass++)
        {
            await Task.WhenAll(Task.Run(() => setup.Worker.PassAsync()), Task.Run(() => second.Get<SettlementWorker>().PassAsync()));
            await AgeAsync(TimeSpan.FromMinutes(2));
        }

        Assert.Equal(3, setup.Money.Calls.Count);
        Assert.Equal(3, setup.Money.Calls.Distinct().Count());
        Assert.Empty(setup.Money.Violations);
        Assert.All(await RowsAsync(), r => Assert.Equal(PayoutWithdrawalState.Accepted, r.State));
        Assert.Equal((67m, 33m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));
        await BooksAreRightAsync(setup);
    }

    // ---- A lookup by the exchange's own id that says "not listed" --------------------------------

    [Fact]
    public async Task A_withdrawal_settled_as_not_sent_that_the_exchange_answers_not_listed_for_has_not_turned_up()
    {
        var setup = await SetupAsync();
        setup.Money.NamesUnlistedById = true;
        var poolId = await AddPoolAsync(setup, 100m);
        // The answer was lost, a lookup found the withdrawal in a state that says nothing, and then the
        // exchange stopped listing it: the row knows the exchange's id.
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.Lost with { WithdrawalState = WithdrawalState.Unknown });
        await PassAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.Equal(PayoutWithdrawalState.Unknown, row.State);
        Assert.NotNull(row.ExternalId);
        setup.Money.Change(row.ClientId, r => r.NeverListed = true);
        await AgeAsync(TimeSpan.FromMinutes(6));
        await PassAsync(setup);
        row = await RowAsync(row.Id);
        var decided = await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: true);
        Assert.True(decided.Written, decided.Refusal);
        Assert.Equal(PayoutWithdrawalState.NotSent, (await RowAsync(row.Id)).State);

        // The last lookup, shortly before the lookups end, asks by the exchange's id, and the exchange
        // answers "not listed".
        var lookups = setup.Money.LookupCalls;
        await AgeAsync(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(45));
        await PassAsync(setup);

        Assert.Equal(lookups + 1, setup.Money.LookupCalls);
        row = await RowAsync(row.Id);
        Assert.Equal(PayoutWithdrawalState.NotSent, row.State);
        Assert.Empty(await LatePausesAsync(setup));
        Assert.Equal(PayoutState.AwaitingPayment, setup.Gateway["p1"].State);
        Assert.Equal((100m, 0m), ((await PoolAsync(poolId)).Available, (await PoolAsync(poolId)).Reserved));

        // The payout is sent again, and nothing of the first withdrawal stands in its way.
        var again = await setup.Payouts.StartAsync(Seen(setup, "p1", 25m, looked: true));
        Assert.Equal(PayoutStartOutcome.Started, again.Outcome);
        await PassAsync(setup);
        Assert.Equal(PayoutWithdrawalState.Accepted, (await RowAsync(again.RowId!)).State);
        Assert.Empty(await LatePausesAsync(setup));
        Assert.Equal(2, setup.Money.Calls.Count);
    }

    [Fact]
    public async Task A_withdrawal_settled_as_not_sent_that_the_exchange_lists_again_by_its_id_has_turned_up()
    {
        var setup = await SetupAsync();
        setup.Money.NamesUnlistedById = true;
        var started = await StartAsync(setup, "p1", 25m);
        setup.Money.Next(MoneyScript.Lost with { WithdrawalState = WithdrawalState.Unknown });
        await PassAsync(setup);
        await AgeAsync(TimeSpan.FromMinutes(2));
        await PassAsync(setup);
        var row = await RowAsync(started.RowId!);
        Assert.NotNull(row.ExternalId);
        setup.Money.Change(row.ClientId, r => r.NeverListed = true);
        await AgeAsync(TimeSpan.FromMinutes(6));
        await PassAsync(setup);
        row = await RowAsync(row.Id);
        Assert.True((await setup.Payouts.DidNotHappenAsync(Store, User, row.Id, row.UpdatedAt, balanceLowerSeen: true)).Written);

        setup.Money.Change(row.ClientId, r => { r.NeverListed = false; r.WithdrawalState = WithdrawalState.Pending; });
        await AgeAsync(TimeSpan.FromHours(22) + TimeSpan.FromMinutes(45));
        await PassAsync(setup);

        row = await RowAsync(row.Id);
        Assert.Equal((PayoutWithdrawalState.Accepted, PayoutLateResults.TurnedUpText), (row.State, row.Error));
        Assert.Single(await LatePausesAsync(setup));
    }
}
