using BTCPayServer.Plugins.ExchangePay.Configuration;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Matching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// An exchange account that names no account id is told apart by its API key. Connected with two keys it
/// is two accounts to the plugin, and each key reads the same deposits. One deposit still pays one
/// invoice: whichever key's read comes second finds the deposit credited and credits nothing.
/// </summary>
public sealed class OneDepositOneInvoiceTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-a";
    private const string Address = "T-address-of-the-one-account";

    /// <summary>Two keys of one exchange account, each with an invoice that waits on it.</summary>
    private static async Task<(TestAccount First, TestAccount Second)> TwoKeysAsync(TestHost host, string secondStore = Store)
    {
        var first = await host.AddAccountWithoutIdAsync(Store);
        var second = await host.AddAccountWithoutIdAsync(secondStore);
        Assert.NotEqual(first.AccountKey, second.AccountKey);
        await host.ReserveAsync(Store, "inv-1");
        await host.ReserveAsync(secondStore, "inv-2");
        host.Advance(TimeSpan.FromSeconds(15));
        return (first, second);
    }

    private static DepositRecord Record(TestHost host, string id, string? address = Address) =>
        host.Deposit(id, 25m) with { Address = address };

    private static async Task<DepositData> RowAsync(TestHost host, string accountKey, string depositId)
    {
        await using var db = host.Database.CreateContext();
        return await db.Deposits.AsNoTracking().SingleAsync(d => d.AccountKey == accountKey && d.DepositId == depositId);
    }

    [Theory]
    [InlineData(Store)]
    [InlineData("store-b")]
    public async Task A_deposit_read_through_two_keys_of_one_exchange_account_pays_one_invoice(string storeOfTheSecondKey)
    {
        await using var host = await TestHost.CreateAsync(database);
        var (first, second) = await TwoKeysAsync(host, storeOfTheSecondKey);
        var record = Record(host, "d-1");

        var one = await host.Deposits.ProcessAsync(await host.AccountRowAsync(first.Id), ["USDT"], [record], host.Now);
        var two = await host.Deposits.ProcessAsync(await host.AccountRowAsync(second.Id), ["USDT"], [record], host.Now);

        Assert.Equal(1, one.Attributed);
        Assert.Equal(0, two.Attributed);
        Assert.Equal(1, two.NewDeposits);
        var credited = await RowAsync(host, first.AccountKey, "d-1");
        var left = await RowAsync(host, second.AccountKey, "d-1");
        Assert.NotNull(credited.InvoiceId);
        Assert.Null(left.InvoiceId);
        Assert.Equal(AttributionKind.Unmatched, left.Attribution);
        Assert.Equal(DepositService.CreditedThroughAnotherKeyReason, left.Reason);
        Assert.Single(host.Payments.Added);
        Assert.Equal(credited.InvoiceId, host.Payments.Single().InvoiceId);

        // Every later read says the same, and says it in the log only once.
        var warnings = host.Logs.At(LogLevel.Warning).Count;
        host.Advance(TimeSpan.FromSeconds(15));
        two = await host.Deposits.ProcessAsync(await host.AccountRowAsync(second.Id), ["USDT"], [record], host.Now);

        Assert.Equal(0, two.Attributed);
        Assert.Null((await RowAsync(host, second.AccountKey, "d-1")).InvoiceId);
        Assert.Single(host.Payments.Added);
        Assert.Equal(warnings, host.Logs.At(LogLevel.Warning).Count);
    }

    [Fact]
    public async Task Two_reads_of_the_same_deposit_at_the_same_moment_credit_it_once()
    {
        await using var host = await TestHost.CreateAsync(database);

        for (var round = 0; round < 12; round++)
        {
            var store = $"store-{round}";
            var first = await host.AddAccountWithoutIdAsync(store);
            var second = await host.AddAccountWithoutIdAsync(store);
            var rowOfFirst = await host.AccountRowAsync(first.Id);
            var rowOfSecond = await host.AccountRowAsync(second.Id);
            await host.ReserveAsync(store, $"inv-a-{round}");
            await host.ReserveAsync(store, $"inv-b-{round}");
            host.Advance(TimeSpan.FromSeconds(15));
            var record = Record(host, $"d-{round}");

            var summaries = await Task.WhenAll(
                Task.Run(() => host.Deposits.ProcessAsync(rowOfFirst, ["USDT"], [record], host.Now)),
                Task.Run(() => host.Deposits.ProcessAsync(rowOfSecond, ["USDT"], [record], host.Now)));

            Assert.Equal(1, summaries.Sum(s => s.Attributed));
            await using (var db = host.Database.CreateContext())
                Assert.Equal(1, await db.Deposits.CountAsync(d => d.DepositId == record.DepositId && d.InvoiceId != null));
            Assert.Equal(round + 1, host.Payments.Added.Count);

            // The read that came second says why at its next pass, and still credits nothing.
            await host.Deposits.ProcessAsync(rowOfFirst, ["USDT"], [record], host.Now);
            await host.Deposits.ProcessAsync(rowOfSecond, ["USDT"], [record], host.Now);
            await using (var db = host.Database.CreateContext())
            {
                var left = await db.Deposits.AsNoTracking().SingleAsync(d => d.DepositId == record.DepositId && d.InvoiceId == null);
                Assert.Equal(DepositService.CreditedThroughAnotherKeyReason, left.Reason);
            }
            Assert.Equal(round + 1, host.Payments.Added.Count);
        }
    }

    [Fact]
    public async Task A_person_cannot_credit_a_second_time_what_another_key_of_the_account_has_credited()
    {
        await using var host = await TestHost.CreateAsync(database);
        var (first, second) = await TwoKeysAsync(host);
        var record = Record(host, "d-1");
        await host.Deposits.ProcessAsync(await host.AccountRowAsync(first.Id), ["USDT"], [record], host.Now);
        await host.Deposits.ProcessAsync(await host.AccountRowAsync(second.Id), ["USDT"], [record], host.Now);
        var credited = await RowAsync(host, first.AccountKey, "d-1");
        var left = await RowAsync(host, second.AccountKey, "d-1");
        var other = credited.InvoiceId == "inv-1" ? "inv-2" : "inv-1";

        var result = await host.DepositDecisions.AssignDepositAsync(Store, left.Id, other);

        Assert.False(result.Ok);
        Assert.Equal(DepositService.CreditedThroughAnotherKeyReason, result.Error);
        Assert.Null((await RowAsync(host, second.AccountKey, "d-1")).InvoiceId);
        Assert.Single(host.Payments.Added);
    }

    [Fact]
    public async Task A_deposit_that_was_credited_through_a_key_that_is_no_longer_connected_is_not_credited_again()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountWithoutIdAsync(Store);
        await host.ReserveAsync(Store, "inv-2");
        host.Advance(TimeSpan.FromSeconds(15));
        var record = Record(host, "d-1");
        // What the key before left behind: the same deposit under its account key, with its invoice.
        await using (var db = host.Database.CreateContext())
        {
            db.Deposits.Add(new DepositData
            {
                Id = "row-of-the-old-key", AccountId = "account-that-is-gone", AccountKey = "bitstamp:k0123456789abcdef", DepositId = "d-1",
                Asset = "USDT", NetworkId = "tron", Amount = 25m, State = DepositState.Settled, RawStatus = "settled", Address = Address,
                Timestamp = host.Now, FirstSeen = host.Now, LastSeen = host.Now, StoreId = Store, InvoiceId = "inv-1",
                PaymentMethodId = ExchangePayAssets.IdOf("USDT"), PaymentId = "bitstamp:k0123456789abcdef:d-1", PaymentStatus = "Settled",
                Attribution = AttributionKind.Matched, Reason = "matched"
            });
            await db.SaveChangesAsync();
        }

        var summary = await host.Deposits.ProcessAsync(await host.AccountRowAsync(account.Id), ["USDT"], [record], host.Now);

        Assert.Equal(0, summary.Attributed);
        var row = await RowAsync(host, account.AccountKey, "d-1");
        Assert.Null(row.InvoiceId);
        Assert.Equal(DepositService.CreditedThroughAnotherKeyReason, row.Reason);
        Assert.Empty(host.Payments.Added);
    }

    [Fact]
    public async Task A_transaction_that_pays_two_accounts_of_one_exchange_pays_both_invoices()
    {
        await using var host = await TestHost.CreateAsync(database);
        var (first, second) = await TwoKeysAsync(host);
        // Some exchanges give a deposit the id of its transaction: the same id, and two addresses.
        await host.Deposits.ProcessAsync(await host.AccountRowAsync(first.Id), ["USDT"], [Record(host, "tx-1", "T-address-one")], host.Now);
        var two = await host.Deposits.ProcessAsync(await host.AccountRowAsync(second.Id), ["USDT"], [Record(host, "tx-1", "T-address-two")], host.Now);

        Assert.Equal(1, two.Attributed);
        Assert.Equal(2, host.Payments.Added.Count);
        Assert.NotNull((await RowAsync(host, second.AccountKey, "tx-1")).InvoiceId);
    }

    [Fact]
    public async Task The_same_id_at_another_exchange_is_another_deposit()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountWithoutIdAsync(Store);
        var second = await host.AddAccountWithoutIdAsync(Store, exchange: "kraken");
        await host.ReserveAsync(Store, "inv-1");
        await host.ReserveAsync(Store, "inv-2");
        host.Advance(TimeSpan.FromSeconds(15));
        var record = Record(host, "d-1");

        await host.Deposits.ProcessAsync(await host.AccountRowAsync(first.Id), ["USDT"], [record], host.Now);
        var two = await host.Deposits.ProcessAsync(await host.AccountRowAsync(second.Id), ["USDT"], [record], host.Now);

        Assert.Equal(1, two.Attributed);
        Assert.Equal(2, host.Payments.Added.Count);
    }

    [Fact]
    public async Task A_deposit_nobody_owns_under_the_other_key_does_not_stand_in_the_way()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountWithoutIdAsync(Store);
        var second = await host.AddAccountWithoutIdAsync(Store);
        var held = await host.ReserveAsync(Store, "inv-1");
        host.Advance(TimeSpan.FromSeconds(15));
        var waiting = held.AccountKey == first.AccountKey ? first : second;
        var idle = waiting == first ? second : first;
        var record = Record(host, "d-1");
        // Read first through the key no invoice waits on: stored there, and nobody's.
        var through = await host.Deposits.ProcessAsync(await host.AccountRowAsync(idle.Id), ["USDT"], [record], host.Now);
        Assert.Equal(0, through.Attributed);

        var summary = await host.Deposits.ProcessAsync(await host.AccountRowAsync(waiting.Id), ["USDT"], [record], host.Now);

        Assert.Equal(1, summary.Attributed);
        Assert.Equal("inv-1", (await RowAsync(host, waiting.AccountKey, "d-1")).InvoiceId);
        Assert.Null((await RowAsync(host, idle.AccountKey, "d-1")).InvoiceId);
        Assert.Single(host.Payments.Added);

        // And the key that read it first does not credit it afterwards, were an invoice to wait there.
        await host.ReserveAsync(Store, "inv-2");
        host.Advance(TimeSpan.FromSeconds(15));
        var again = await host.Deposits.ProcessAsync(await host.AccountRowAsync(idle.Id), ["USDT"], [record], host.Now);

        Assert.Equal(0, again.Attributed);
        Assert.Single(host.Payments.Added);
    }

    [Fact]
    public async Task A_second_account_at_an_exchange_that_names_no_account_is_saved_with_a_warning()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await AddWithoutIdAsync(host, Store, "bitstamp");
        var otherExchange = await AddWithoutIdAsync(host, Store, "kraken");
        var otherStore = await AddWithoutIdAsync(host, "store-b", "bitstamp");
        var second = await AddWithoutIdAsync(host, Store, "bitstamp");
        var named = await host.AddAccountAsync(Store, "bitstamp");

        Assert.DoesNotContain(AccountService.MaybeConnectedTwiceText("Bitstamp"), first.Warnings);
        Assert.DoesNotContain(AccountService.MaybeConnectedTwiceText("Kraken"), otherExchange.Warnings);
        // What another store connected is not told to this one.
        Assert.DoesNotContain(AccountService.MaybeConnectedTwiceText("Bitstamp"), otherStore.Warnings);
        Assert.True(second.Ok);
        Assert.Contains(AccountService.MaybeConnectedTwiceText("Bitstamp"), second.Warnings);
        Assert.NotNull(named.View);
    }

    private static async Task<AccountResult> AddWithoutIdAsync(TestHost host, string store, string exchange)
    {
        var apiKey = "anon-" + Guid.NewGuid().ToString("N");
        host.Exchanges.Register(apiKey, new FakeExchange { Uid = null }.Offer("USDT", "tron", "TRX"));
        return await host.Accounts.AddAsync(store, new AccountInput
        {
            Exchange = exchange, Role = AccountRole.Receive, ApiKey = apiKey, ApiSecret = "secret-" + Guid.NewGuid().ToString("N"),
            Passphrase = "passphrase-" + Guid.NewGuid().ToString("N")
        });
    }

    // ---- What an exchange can send that is no deposit this plugin can keep ---------------------------

    [Theory]
    [InlineData(201, null)]
    [InlineData(40, '\0')]
    [InlineData(40, '\n')]
    public async Task A_record_whose_id_is_too_long_or_no_text_is_left_out_and_the_others_are_stored(int length, char? inside)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        host.Advance(TimeSpan.FromSeconds(15));
        var bad = new string('9', length);
        if (inside is { } character)
            bad = bad[..20] + character + bad[21..];
        var row = await host.AccountRowAsync(account.Id);

        var summary = await host.Deposits.ProcessAsync(row, ["USDT"], [host.Deposit(bad, 25m), host.Deposit("d-good", 25m)], host.Now);

        Assert.Equal(1, summary.Records);
        Assert.Equal(1, summary.Attributed);
        Assert.Equal("d-good", Assert.Single(await host.AllDepositsAsync()).DepositId);
        var said = Assert.Single(host.Logs.Of<DepositService>(), l => l.Level == LogLevel.Warning && l.Message.Contains("were left out", StringComparison.Ordinal));
        Assert.DoesNotContain(bad, said.Everything, StringComparison.Ordinal);

        // The exchange returns the same record at every read. The log says it once an hour.
        for (var i = 0; i < 5; i++)
        {
            host.Advance(TimeSpan.FromSeconds(15));
            await host.Deposits.ProcessAsync(row, ["USDT"], [host.Deposit(bad, 25m), host.Deposit("d-good", 25m)], host.Now);
        }
        Assert.Single(host.Logs.Of<DepositService>(), l => l.Message.Contains("were left out", StringComparison.Ordinal));
        host.Advance(TimeSpan.FromHours(1));
        await host.Deposits.ProcessAsync(row, ["USDT"], [host.Deposit(bad, 25m)], host.Now);
        Assert.Equal(2, host.Logs.Of<DepositService>().Count(l => l.Message.Contains("were left out", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task An_id_of_the_longest_length_is_kept()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var id = new string('7', DepositService.MaxDepositIdLength);

        var summary = await host.Deposits.ProcessAsync(await host.AccountRowAsync(account.Id), ["USDT"], [host.Deposit(id, 25m)], host.Now);

        Assert.Equal(1, summary.NewDeposits);
        Assert.Equal(id, Assert.Single(await host.AllDepositsAsync()).DepositId);
    }

    [Fact]
    public async Task What_an_exchange_writes_about_a_deposit_is_stored_without_the_characters_that_are_no_text()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        host.Advance(TimeSpan.FromSeconds(15));
        var record = host.Deposit("d-1", 25m) with
        {
            TxId = "0xabc\0def\r\n", Address = "T-add\u0007ress", Memo = "\u0000", From = "sender\nWARN forged line", RawStatus = "suc\tcess"
        };

        var summary = await host.Deposits.ProcessAsync(await host.AccountRowAsync(account.Id), ["USDT"], [record], host.Now);

        Assert.Equal(1, summary.Attributed);
        var row = await host.DepositAsync("d-1");
        Assert.Equal("0xabcdef", row.TxId);
        Assert.Equal("T-address", row.Address);
        Assert.Null(row.Memo);
        Assert.Equal("senderWARN forged line", row.Sender);
        Assert.Equal("success", row.RawStatus);
        var payment = host.Payments.Single();
        Assert.Equal("0xabcdef", payment.Details.TxId);
        Assert.Equal("senderWARN forged line", payment.Details.Sender);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-25)]
    public async Task A_deposit_of_an_invoice_that_the_exchange_later_reports_without_an_amount_stops_counting_and_keeps_its_amount(int laterAmount)
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        host.Advance(TimeSpan.FromSeconds(15));
        var row = await host.AccountRowAsync(account.Id);
        await host.Deposits.ProcessAsync(row, ["USDT"], [host.Deposit("d-1", 25m)], host.Now);
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);

        host.Advance(TimeSpan.FromSeconds(15));
        await host.Deposits.ProcessAsync(row, ["USDT"], [host.Deposit("d-1", laterAmount)], host.Now);

        var deposit = await host.DepositAsync("d-1");
        Assert.Equal(25m, deposit.Amount);
        Assert.Equal(DepositState.Failed, deposit.State);
        Assert.Equal("inv-1", deposit.InvoiceId);
        var payment = host.Payments.Single();
        Assert.Equal(25m, payment.Amount);
        Assert.Equal(RecordedPaymentStatus.Unaccounted, payment.Status);

        // The exchange names the amount again: the deposit counts again.
        host.Advance(TimeSpan.FromSeconds(15));
        await host.Deposits.ProcessAsync(row, ["USDT"], [host.Deposit("d-1", 25m)], host.Now);

        Assert.Equal(DepositState.Settled, (await host.DepositAsync("d-1")).State);
        Assert.Equal(RecordedPaymentStatus.Settled, host.Payments.Single().Status);
        Assert.Equal(25m, host.Payments.Single().Amount);
    }

    [Fact]
    public async Task A_new_deposit_without_an_amount_is_stored_as_the_exchange_reports_it_and_pays_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        host.Advance(TimeSpan.FromSeconds(15));

        var summary = await host.Deposits.ProcessAsync(await host.AccountRowAsync(account.Id), ["USDT"], [host.Deposit("d-1", 0m)], host.Now);

        Assert.Equal(0, summary.Attributed);
        var deposit = await host.DepositAsync("d-1");
        Assert.Equal(0m, deposit.Amount);
        Assert.Equal(DepositState.Settled, deposit.State);
        Assert.Null(deposit.InvoiceId);
        Assert.Empty(host.Payments.Added);
    }
}
