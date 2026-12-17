using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// What a person reads when the withdrawal an exchange lists under an id says something else than the
/// request the id was given for, and whose withdrawal it is when it carries the client id of another
/// request of this server.
/// </summary>
public sealed class ListedWithdrawalCheckTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-listed";
    private const string Tron = "TJRyWwFs9wTFGZg3JbrVriFbNfCug5tDeC";
    private const string OtherTron = "TXLAQ63Xg1NAzckPwKHvzw7CSEmLMEqcdj";
    private const string Ripple = "rEb8TK3gBgk5auZkwc6sHnwrGVJH8DuaLh";

    private static WithdrawalStatus Listed(string? asset = null, string? address = null, string? memo = null, string? clientId = null) => new()
    {
        WithdrawalId = "wd-1", State = WithdrawalState.Completed, Asset = asset, Address = address, Memo = memo, ClientId = clientId
    };

    // ---- the sentence ----

    [Fact]
    public void An_entry_that_fits_the_request_or_says_nothing_is_no_difference()
    {
        Assert.Null(ListedWithdrawalCheck.Describe(null, "USDT", Tron, null, "req-1"));
        Assert.Null(ListedWithdrawalCheck.Describe(Listed(), "USDT", Tron, null, "req-1"));
        Assert.Null(ListedWithdrawalCheck.Describe(Listed("usdt", "tron:" + Tron, null, "req-1"), "USDT", Tron, null, "req-1"));
    }

    [Fact]
    public void Each_difference_is_told_with_what_the_exchange_lists_and_what_the_request_says()
    {
        var clientId = ListedWithdrawalCheck.Describe(Listed("USDT", Tron, null, "another-tool-7"), "USDT", Tron, null, "req-1");
        Assert.Equal(WithdrawalMismatch.ClientId, clientId!.Kind);
        Assert.Equal("The exchange lists this withdrawal under the id another-tool-7 of the request that made it. This request's id is req-1.", clientId.Text);

        var asset = ListedWithdrawalCheck.Describe(Listed("USDC", Tron), "USDT", Tron, null, "req-1");
        Assert.Equal(WithdrawalMismatch.Asset, asset!.Kind);
        Assert.Equal("The exchange lists this id for a withdrawal of USDC. This request is for USDT.", asset.Text);

        var address = ListedWithdrawalCheck.Describe(Listed("USDT", OtherTron), "USDT", Tron, null, "req-1");
        Assert.Equal(WithdrawalMismatch.Address, address!.Kind);
        Assert.Equal($"The exchange lists this withdrawal as sent to {OtherTron}. This request is for {Tron}.", address.Text);
    }

    [Fact]
    public void A_memo_is_told_as_the_entry_carries_it()
    {
        var other = ListedWithdrawalCheck.Describe(Listed("XRP", Ripple, "78"), "XRP", Ripple, "77", "req-1");
        Assert.Equal(WithdrawalMismatch.Memo, other!.Kind);
        Assert.Equal("The exchange lists this withdrawal with the memo 78. This request's memo is 77.", other.Text);

        var unasked = ListedWithdrawalCheck.Describe(Listed("XRP", Ripple, "78"), "XRP", Ripple, null, "req-1");
        Assert.Equal("The exchange lists this withdrawal with the memo 78. This request has no memo.", unasked!.Text);

        // An entry without a memo of its own that writes one behind the address is shown as it is written.
        var behind = ListedWithdrawalCheck.Describe(Listed("XRP", Ripple + "?memo=99999"), "XRP", Ripple, "12345", "req-1");
        Assert.Equal(WithdrawalMismatch.Memo, behind!.Kind);
        Assert.Equal($"The exchange lists this withdrawal as sent to {Ripple}?memo=99999. This request is for {Ripple} with the memo 12345.", behind.Text);

        var behindUnasked = ListedWithdrawalCheck.Describe(Listed("XRP", Ripple + "?memo=99999"), "XRP", Ripple, " ", "req-1");
        Assert.Equal($"The exchange lists this withdrawal as sent to {Ripple}?memo=99999. This request is for {Ripple} without a memo.", behindUnasked!.Text);
    }

    [Fact]
    public void What_an_exchange_lists_is_shown_without_what_could_mislead_a_reader()
    {
        // Control characters, characters that turn the direction of the text and line breaks are left out;
        // a space stays one space, so that an address with a memo behind it reads as two words.
        var listed = Listed("USDT", "TXLA\u0000Q63\u202E  later\r\n\tpart\u200B");
        var shown = ListedWithdrawalCheck.Describe(listed, "USDT", Tron, null, "req-1");
        Assert.Equal($"The exchange lists this withdrawal as sent to TXLAQ63 later part. This request is for {Tron}.", shown!.Text);

        // And no more than fits a sentence.
        var endless = ListedWithdrawalCheck.Describe(Listed(new string('A', 5000), Tron), "USDT", Tron, null, "req-1");
        Assert.Equal($"The exchange lists this id for a withdrawal of {new string('A', ListedWithdrawalCheck.ShownLength)}. This request is for USDT.", endless!.Text);
        var words = ListedWithdrawalCheck.Describe(Listed("USDT", string.Join(' ', Enumerable.Repeat("TXLA", 200))), "USDT", Tron, null, "req-1");
        Assert.Equal(ListedWithdrawalCheck.ShownLength, words!.Text.Length - $"The exchange lists this withdrawal as sent to . This request is for {Tron}.".Length);
    }

    // ---- whose withdrawal it is ----

    [Fact]
    public async Task A_withdrawal_under_the_client_id_of_another_request_of_this_server_is_that_request_s()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await using (var save = database.CreateContext())
        {
            save.AddRange(
                Run(account, "run-1"), Step("step-1", "run-1"),
                Run(account, "run-2", r => r.StoreId = "store-of-another"), Step("step-2", "run-2"),
                Payout(account, "payout-1"),
                Payout(account, "payout-2", w => w.StoreId = "store-of-another"));
            await save.SaveChangesAsync();
        }

        await using var db = database.CreateContext();
        Task<string?> Ask(string? listed, string? payout = null, string? run = null) =>
            ListedWithdrawalCheck.MadeByOtherAsync(db, Store, "client-own", listed, payout, run, CancellationToken.None);

        // An entry without a client id, one with the request's own, and one this server never gave out.
        Assert.Null(await Ask(null));
        Assert.Null(await Ask(""));
        Assert.Null(await Ask("   "));
        Assert.Null(await Ask("client-own"));
        Assert.Null(await Ask(" client-own "));
        Assert.Null(await Ask("another-tool-7"));
        // A client id is compared as it is: another case is another id.
        Assert.Null(await Ask("CLIENT-PAYOUT-1"));

        // Another payout's request, another request of the same payout, and another store's.
        Assert.Equal("The exchange lists this withdrawal as made by the request of payout btcpay-payout-1, not by this request.", await Ask("client-payout-1"));
        Assert.Equal("The exchange lists this withdrawal as made by the request of payout btcpay-payout-1, not by this request.",
            await Ask(" client-payout-1 ", payout: "btcpay-another", run: "run-1"));
        Assert.Equal("The exchange lists this withdrawal as made by another request of this payout, not by this request.",
            await Ask("client-payout-1", payout: "btcpay-payout-1"));
        Assert.Equal("The exchange lists this withdrawal as made by a request another store made with this exchange account, not by this request.",
            await Ask("client-payout-2", payout: "btcpay-payout-2"));

        // A step of another run, another step of the same run, and another store's run.
        Assert.Equal("The exchange lists this withdrawal as made by a request of run run-1, not by this request.", await Ask("client-step-1"));
        Assert.Equal("The exchange lists this withdrawal as made by a request of run run-1, not by this request.",
            await Ask("client-step-1", payout: "btcpay-payout-1", run: "run-9"));
        Assert.Equal("The exchange lists this withdrawal as made by another request of this run, not by this request.", await Ask("client-step-1", run: "run-1"));
        Assert.Equal("The exchange lists this withdrawal as made by a request another store made with this exchange account, not by this request.",
            await Ask("client-step-2", run: "run-2"));
    }

    private static SettlementRunData Run(TestAccount account, string id, Action<SettlementRunData>? change = null)
    {
        var run = new SettlementRunData
        {
            Id = id, StoreId = account.View.StoreId, AccountId = account.Id, AccountKey = account.AccountKey, HoldKey = account.AccountKey,
            Kind = SettlementRunKind.Forward, Asset = "USDT", PoolId = "pool-of-" + id, Amount = 10m, ReservedAmount = 0m,
            State = SettlementRunState.Done, CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start, FinishedAt = TestHost.Start
        };
        change?.Invoke(run);
        return run;
    }

    private static SettlementStepData Step(string id, string runId) => new()
    {
        Id = id, RunId = runId, Seq = 1, Kind = SettlementStepKind.Withdraw, ClientId = "client-" + id, Asset = "USDT", Amount = 10m,
        State = SettlementStepState.NotSent, CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start
    };

    private static PayoutWithdrawalData Payout(TestAccount account, string id, Action<PayoutWithdrawalData>? change = null)
    {
        var row = new PayoutWithdrawalData
        {
            Id = id, PayoutId = "btcpay-" + id, StoreId = account.View.StoreId, AccountId = account.Id, AccountKey = account.AccountKey,
            HoldKey = account.AccountKey, Asset = "USDT", NetworkId = "tron", Chain = "TRX", Address = Tron, PayoutAmount = 10m,
            RequestAmount = 10m, ConfirmedFee = 1m, FeeMode = PayoutFeeMode.OnTop, ClientId = "client-" + id,
            State = PayoutWithdrawalState.NotSent, StartedBy = "user-1", CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start, FinishedAt = TestHost.Start
        };
        change?.Invoke(row);
        return row;
    }
}
