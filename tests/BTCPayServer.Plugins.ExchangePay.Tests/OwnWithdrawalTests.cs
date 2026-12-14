using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using ExchangePay.Core.Reservations;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// A withdrawal this plugin sent is never a payment: a deposit that carries its transaction id is stored
/// and left for a person, even while an invoice waits for exactly such a deposit.
/// </summary>
public sealed class OwnWithdrawalTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";

    [Fact]
    public async Task A_deposit_is_credited_when_no_withdrawal_of_this_plugin_has_its_transaction_id()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        // Withdrawals with other ids, and a sale: only a withdrawal's transaction id means anything here.
        await SaveAsync(Step("0xffff0001"), Payout("0xffff0002"), Step("0xabcdef01", SettlementStepKind.Sell));
        host.Advance(TimeSpan.FromSeconds(15));

        var summary = await host.Deposits.ProcessAsync(await host.AccountRowAsync(account.Id), ["USDT"],
            [host.Deposit("d-1", 25m, txId: "0xabcdef01")], host.Now);

        Assert.Equal(1, summary.Attributed);
        Assert.Equal("inv-1", (await host.DepositAsync("d-1")).InvoiceId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_deposit_with_the_transaction_id_of_a_withdrawal_this_plugin_sent_is_left_for_a_person(bool transferOfSettlement)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        // The exchange that sent it and the exchange that received it write the id in different cases.
        await SaveAsync(transferOfSettlement ? Step("0xABCDEF01") : Payout("0xABCDEF01"));
        host.Advance(TimeSpan.FromSeconds(15));
        var record = host.Deposit("d-1", 25m, txId: "0xabcdef01");
        var row = await host.AccountRowAsync(account.Id);

        var summary = await host.Deposits.ProcessAsync(row, ["USDT"], [record], host.Now);

        Assert.Equal(1, summary.NewDeposits);
        Assert.Equal(0, summary.Attributed);
        var deposit = await host.DepositAsync("d-1");
        Assert.Null(deposit.InvoiceId);
        Assert.Equal(AttributionKind.Unmatched, deposit.Attribution);
        Assert.Equal(DepositService.OwnWithdrawalReason, deposit.Reason);
        Assert.Empty(host.Payments.Added);

        // The next read finds the same and leaves it alone again.
        host.Advance(TimeSpan.FromSeconds(15));
        summary = await host.Deposits.ProcessAsync(row, ["USDT"], [record], host.Now);

        Assert.Equal(0, summary.Attributed);
        deposit = await host.DepositAsync("d-1");
        Assert.Null(deposit.InvoiceId);
        Assert.Equal(DepositService.OwnWithdrawalReason, deposit.Reason);
        Assert.Empty(host.Payments.Added);
    }

    // ---- Rows as later steps of settlement and payouts write them -----------------------------------

    private async Task SaveAsync(params object[] rows)
    {
        await using var db = database.CreateContext();
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private static SettlementStepData Step(string txId, SettlementStepKind kind = SettlementStepKind.Withdraw)
    {
        var id = Guid.NewGuid().ToString("N");
        return new SettlementStepData
        {
            Id = "step-" + id, RunId = "run-" + id, Seq = 1, Kind = kind, ClientId = "client-" + id, Asset = "USDT", Amount = 25m,
            State = SettlementStepState.Done, TxId = txId, CreatedAt = TestHost.Start, UpdatedAt = TestHost.Start
        };
    }

    /// <summary>A payout paid from an account of another store: the rule holds for the whole server.</summary>
    private static PayoutWithdrawalData Payout(string txId)
    {
        var id = Guid.NewGuid().ToString("N");
        return new PayoutWithdrawalData
        {
            Id = "payout-" + id, PayoutId = "btcpay-" + id, StoreId = "store-b", AccountId = "account-of-store-b", AccountKey = "okx:9",
            HoldKey = "okx:9", Asset = "USDT", NetworkId = "tron", Chain = "TRX", Address = "T-payee", PayoutAmount = 25m,
            RequestAmount = 25m, ConfirmedFee = 1m, FeeMode = PayoutFeeMode.OnTop, ClientId = "client-" + id,
            State = PayoutWithdrawalState.Completed, TxId = txId, StartedBy = "user-1", CreatedAt = TestHost.Start,
            UpdatedAt = TestHost.Start, FinishedAt = TestHost.Start
        };
    }
}
