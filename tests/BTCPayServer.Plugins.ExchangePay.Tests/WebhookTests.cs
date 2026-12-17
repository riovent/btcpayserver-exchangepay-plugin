using System.Collections;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Client;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Hosting;
using BTCPayServer.Plugins.ExchangePay.Models;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core;
using ExchangePay.Core.Exchanges.WhiteBit;
using ExchangePay.Core.Push;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// The address an exchange calls about deposits: who is let in, what a call leads to (a read of that
/// account's history and nothing else), and what never happens (a payment from what a call says, a secret
/// in a log).
/// </summary>
public sealed class WebhookTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Store = "store-hooks";
    private const string Marker = "body-marker-7f3a";
    private static readonly string DepositCall =
        "{\"method\":\"deposit.processed\",\"params\":{\"address\":\"TAddr\",\"amount\":\"100\",\"ticker\":\"USDT\",\"note\":\"" + Marker + "\"},\"id\":\"1\"}";

    /// <summary>A WhiteBIT account with its webhook switched on: the address token and the secret calls are signed with.</summary>
    private sealed record Hook(TestAccount Account, string Token, string Secret)
    {
        public string Id => Account.Id;
        public int Reads => Account.Exchange.DepositQueries.Count;
    }

    private static async Task<Hook> HookAsync(TestHost host, string store = Store, string? uid = null)
    {
        var account = await host.AddAccountAsync(store, "whitebit", uid);
        var secret = "whsec-" + Guid.NewGuid().ToString("N");
        Assert.True((await host.Accounts.UpdateAsync(store, account.Id, new AccountUpdate { WebhookSecret = secret })).Ok);
        var token = await host.Accounts.GetWebhookTokenAsync(store, account.Id);
        Assert.False(string.IsNullOrEmpty(token));
        return new Hook(account, token, secret);
    }

    /// <summary>A call as WhiteBIT signs it: the payload header holds the JSON, the signature covers that header.</summary>
    private static WebhookRequest Signed(string secret, string json)
    {
        var payload = WhiteBitSigner.Payload(json);
        return new WebhookRequest("POST", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-TXC-PAYLOAD"] = payload,
            ["X-TXC-SIGNATURE"] = WhiteBitSigner.Sign(secret, payload),
            ["Content-Type"] = "application/json"
        }, json);
    }

    /// <summary>What identifies the stored rows and every change to them: PostgreSQL gives a changed row a new version.</summary>
    private async Task<string> RowVersionsAsync()
    {
        const string schema = ExchangePayConstants.DatabaseSchema;
        var parts = new List<string>();
        foreach (var table in new[] { "Accounts", "AccountCatalogues", "Reservations", "Deposits", "AddressCache", "StoreSettings" })
            parts.Add(table + "=" + await database.ScalarAsync<string>(
                $"SELECT coalesce(string_agg(xmin::text || '/' || ctid::text, ',' ORDER BY ctid), '') FROM \"{schema}\".\"{table}\""));
        return string.Join(";", parts);
    }

    private static async Task<ExchangeCredentials> CredentialsAsync(TestHost host, string accountId)
    {
        Assert.True(host.Secrets.TryUnprotectCredentials((await host.AccountRowAsync(accountId)).Credentials, out var credentials));
        return credentials;
    }

    // ---- The right token ----------------------------------------------------------------------------

    [Fact]
    public async Task A_call_with_the_right_token_makes_that_account_be_read_at_once_and_once_more_a_little_later()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        var other = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        await host.ReserveAsync(Store, "inv-2");
        Assert.Equal(0, await host.WatchAsync());
        var (reads, otherReads) = (hook.Reads, other.Exchange.DepositQueries.Count);

        var answer = await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(hook.Secret, DepositCall));

        Assert.Equal(new WebhookAnswer(200, null, null), answer);
        // The timer is not due for either account: only the call's account is read.
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(reads + 1, hook.Reads);
        Assert.Equal(0, await host.WatchAsync());
        // The history can lag the call, so it is read a second time.
        host.Advance(DepositFollowPolicy.FollowUpDelay - TimeSpan.FromSeconds(1));
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(reads + 2, hook.Reads);
        Assert.Equal(otherReads, other.Exchange.DepositQueries.Count);
    }

    [Fact]
    public async Task What_a_call_says_is_never_taken_for_a_payment()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        var before = await RowVersionsAsync();

        // The call is genuine and says 100 USDT arrived. The account's history knows no such deposit.
        var answer = await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(hook.Secret, DepositCall));

        Assert.Equal(200, answer.StatusCode);
        // Handling the call wrote nothing at all.
        Assert.Equal(before, await RowVersionsAsync());
        Assert.Equal(1, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Payments);
        Assert.Equal(0, host.Payments.AddCalls);

        // When the history does show a deposit, the payment is what the history says, not what the call said.
        hook.Account.Exchange.Put(host.Deposit("wb-1", 40m));
        await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(hook.Secret, DepositCall));
        Assert.Equal(1, await host.WatchAsync());
        var payment = host.Payments.Single();
        Assert.Equal(40m, payment.Amount);
        Assert.Equal("inv-1", payment.InvoiceId);
        Assert.Equal("wb-1", payment.Details.DepositId);
    }

    [Fact]
    public async Task A_call_signed_with_the_secret_of_the_api_key_is_accepted_too()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        var credentials = await CredentialsAsync(host, hook.Id);

        var answer = await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(credentials.ApiSecret, DepositCall));

        Assert.Equal(200, answer.StatusCode);
        Assert.Equal(1, await host.WatchAsync());
    }

    [Fact]
    public async Task A_call_about_something_else_is_answered_and_reads_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        var reads = hook.Reads;

        var answer = await host.Webhooks.HandleAsync(hook.Id, hook.Token,
            Signed(hook.Secret, "{\"method\":\"withdraw.successful\",\"params\":{\"ticker\":\"USDT\",\"amount\":\"5\"},\"id\":\"2\"}"));

        Assert.Equal(new WebhookAnswer(200, null, null), answer);
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(reads, hook.Reads);
    }

    [Fact]
    public async Task A_burst_of_calls_is_one_reason_to_read()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        var reads = hook.Reads;

        for (var i = 0; i < 40; i++)
            Assert.Equal(200, (await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(hook.Secret, DepositCall))).StatusCode);

        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(reads + 2, hook.Reads);
    }

    [Fact]
    public async Task A_call_for_an_account_no_invoice_waits_on_reads_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);

        var answer = await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(hook.Secret, DepositCall));

        Assert.Equal(200, answer.StatusCode);
        Assert.Equal(0, await host.WatchAsync());
        // And the call is not kept for later: an invoice that comes afterwards is read on its own schedule.
        await host.ReserveAsync(Store, "inv-1");
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(1, hook.Reads);
    }

    [Fact]
    public async Task A_call_for_an_account_whose_key_was_rejected_reads_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        await host.AccountMarks.MarkErrorAsync(hook.Id, "Invalid API-key.", true);
        var reads = hook.Reads;

        await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(hook.Secret, DepositCall));

        Assert.Equal(0, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(reads, hook.Reads);
    }

    // ---- Everybody else -----------------------------------------------------------------------------

    public static TheoryData<string> WrongTokens() =>
    [
        "",
        " ",
        "wrong",
        "{token}x",
        "{token-without-last}",
        "{token-upper}",
        " {token}",
        "{token}/",
        "{token}%00",
        "..",
        "null",
        new string('A', 43),
        new string('x', 5000),
        "\u0000\u0001￿",
        "токен"
    ];

    [Theory]
    [MemberData(nameof(WrongTokens))]
    public async Task A_wrong_or_malformed_token_is_refused_like_an_unknown_account(string given)
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        var token = given
            .Replace("{token-without-last}", hook.Token[..^1])
            .Replace("{token-upper}", hook.Token.ToUpperInvariant() == hook.Token ? hook.Token.ToLowerInvariant() : hook.Token.ToUpperInvariant())
            .Replace("{token}", hook.Token);
        Assert.NotEqual(hook.Token, token);
        var reads = hook.Reads;
        var before = await RowVersionsAsync();
        var unknown = await host.Webhooks.HandleAsync(Guid.NewGuid().ToString("N"), hook.Token, Signed(hook.Secret, DepositCall));

        // The call is signed correctly: only the address is wrong.
        var answer = await host.Webhooks.HandleAsync(hook.Id, token, Signed(hook.Secret, DepositCall));

        Assert.Equal(new WebhookAnswer(404, null, null), answer);
        Assert.Equal(unknown, answer);
        Assert.Equal(before, await RowVersionsAsync());
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(reads, hook.Reads);
        Assert.Empty(host.Logs.Of<WebhookService>());
    }

    public static TheoryData<string> WrongAccountIds() =>
    [
        "",
        " ",
        "unknown",
        "{id}x",
        "{id-upper}",
        "%",
        "' OR 1=1 --",
        new string('a', 64),
        new string('a', 65),
        new string('a', 100_000),
        "\u0000",
        "{id}\u0000",
        "\ud800",
        "a\u00e9b",
        "../{id}",
        "{id}\n"
    ];

    [Theory]
    [MemberData(nameof(WrongAccountIds))]
    public async Task An_unknown_or_malformed_account_is_refused_even_with_a_real_token(string given)
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        var accountId = given.Replace("{id-upper}", hook.Id.ToUpperInvariant()).Replace("{id}", hook.Id);
        Assert.NotEqual(hook.Id, accountId);
        var before = await RowVersionsAsync();

        var answer = await host.Webhooks.HandleAsync(accountId, hook.Token, Signed(hook.Secret, DepositCall));

        Assert.Equal(WebhookAnswer.NotFound, answer);
        Assert.Equal(new WebhookAnswer(404, null, null), answer);
        Assert.Equal(before, await RowVersionsAsync());
        Assert.Equal(0, await host.WatchAsync());
        Assert.Empty(host.Logs.Of<WebhookService>());
    }

    [Fact]
    public async Task The_token_of_another_account_opens_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var mine = await HookAsync(host);
        var theirs = await HookAsync(host, "store-other");
        await host.ReserveAsync(Store, "inv-1");
        await host.ReserveAsync("store-other", "inv-2");
        var (reads, theirReads) = (mine.Reads, theirs.Reads);

        // Somebody who has a webhook address of their own tries it on another account, with their own signature.
        var crossed = await host.Webhooks.HandleAsync(mine.Id, theirs.Token, Signed(theirs.Secret, DepositCall));
        var crossedBack = await host.Webhooks.HandleAsync(theirs.Id, mine.Token, Signed(mine.Secret, DepositCall));

        Assert.Equal(WebhookAnswer.NotFound, crossed);
        Assert.Equal(WebhookAnswer.NotFound, crossedBack);
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal((reads, theirReads), (mine.Reads, theirs.Reads));
    }

    [Fact]
    public async Task A_real_token_with_another_accounts_signature_is_rejected_and_reads_nothing()
    {
        await using var host = await TestHost.CreateAsync(database);
        var mine = await HookAsync(host);
        var theirs = await HookAsync(host, "store-other");
        await host.ReserveAsync(Store, "inv-1");
        var reads = mine.Reads;

        var forged = await host.Webhooks.HandleAsync(mine.Id, mine.Token, Signed(theirs.Secret, DepositCall));
        var unsigned = await host.Webhooks.HandleAsync(mine.Id, mine.Token,
            new WebhookRequest("POST", new Dictionary<string, string>(), DepositCall));
        var wrongMethod = await host.Webhooks.HandleAsync(mine.Id, mine.Token, Signed(mine.Secret, DepositCall) with { Method = "GET" });

        // What the exchange's own check answers: the address was right, the sender was not the exchange.
        Assert.Equal(new WebhookAnswer(401, null, null), forged);
        Assert.Equal(new WebhookAnswer(401, null, null), unsigned);
        Assert.Equal(new WebhookAnswer(401, null, null), wrongMethod);
        Assert.Equal(0, await host.WatchAsync());
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(reads, mine.Reads);
    }

    [Fact]
    public async Task An_account_of_an_exchange_without_webhooks_has_no_address_at_all()
    {
        await using var host = await TestHost.CreateAsync(database);
        var account = await host.AddAccountAsync(Store);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        Assert.Null(await host.Accounts.GetWebhookTokenAsync(Store, account.Id));
        Assert.Null((await host.AccountRowAsync(account.Id)).WebhookToken);
        Assert.Null(await host.Accounts.RegenerateWebhookTokenAsync(Store, account.Id));

        foreach (var token in new[] { "", "null", hook.Token })
            Assert.Equal(WebhookAnswer.NotFound, await host.Webhooks.HandleAsync(account.Id, token, Signed(hook.Secret, DepositCall)));

        Assert.Equal(0, await host.WatchAsync());
    }

    [Fact]
    public async Task A_new_address_ends_the_old_one_at_once()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");

        var renewed = await host.Accounts.RegenerateWebhookTokenAsync(Store, hook.Id);

        Assert.NotNull(renewed);
        Assert.NotEqual(hook.Token, renewed);
        Assert.Equal(WebhookAnswer.NotFound, await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(hook.Secret, DepositCall)));
        Assert.Equal(0, await host.WatchAsync());
        Assert.Equal(200, (await host.Webhooks.HandleAsync(hook.Id, renewed, Signed(hook.Secret, DepositCall))).StatusCode);
        Assert.Equal(1, await host.WatchAsync());
    }

    [Fact]
    public async Task Each_store_that_connected_the_exchange_account_has_an_address_of_its_own()
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await HookAsync(host, Store, uid: "wb-77");
        var second = await HookAsync(host, "store-other", uid: "wb-77");
        Assert.Equal(first.Account.AccountKey, second.Account.AccountKey);
        Assert.NotEqual(first.Token, second.Token);
        await host.ReserveAsync(Store, "inv-1");
        var reads = first.Reads + second.Reads;

        Assert.Equal(WebhookAnswer.NotFound, await host.Webhooks.HandleAsync(first.Id, second.Token, Signed(first.Secret, DepositCall)));
        Assert.Equal(0, await host.WatchAsync());

        // The second store's address works for the exchange account both share.
        Assert.Equal(200, (await host.Webhooks.HandleAsync(second.Id, second.Token, Signed(second.Secret, DepositCall))).StatusCode);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Equal(reads + 1, first.Reads + second.Reads);
    }

    [Fact]
    public async Task An_account_removed_from_the_store_is_unknown_from_then_on()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        Assert.True((await host.Accounts.DeleteAsync(Store, hook.Id)).Ok);

        Assert.Equal(WebhookAnswer.NotFound, await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(hook.Secret, DepositCall)));
    }

    [Fact]
    public async Task A_stored_token_or_key_this_server_can_no_longer_read_refuses_every_call()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        var lostKey = await HookAsync(host);
        await using (var db = database.CreateContext())
        {
            await db.Accounts.Where(a => a.Id == hook.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.WebhookToken, "not-what-was-stored"));
            await db.Accounts.Where(a => a.Id == lostKey.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Credentials, "not-what-was-stored"));
        }

        // Not even the stored text itself opens the address.
        Assert.Equal(WebhookAnswer.NotFound, await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(hook.Secret, DepositCall)));
        Assert.Equal(WebhookAnswer.NotFound, await host.Webhooks.HandleAsync(hook.Id, "not-what-was-stored", Signed(hook.Secret, DepositCall)));
        Assert.Equal(WebhookAnswer.NotFound, await host.Webhooks.HandleAsync(hook.Id, "", Signed(hook.Secret, DepositCall)));
        Assert.Equal(WebhookAnswer.NotFound, await host.Webhooks.HandleAsync(lostKey.Id, lostKey.Token, Signed(lostKey.Secret, DepositCall)));
    }

    // ---- What a refused call costs -----------------------------------------------------------------

    /// <summary>
    /// What the services do while a call is handled, as far as an outsider could ever notice it: every
    /// statement the database is sent and every stored secret that is unprotected.
    /// </summary>
    private sealed class Work(TestDatabase database) : DbCommandInterceptor, IDataProtectionProvider, IDbContextFactory<ExchangePayDbContext>
    {
        private readonly IDataProtectionProvider _protection = new EphemeralDataProtectionProvider();
        private readonly ConcurrentQueue<string> _statements = new();
        private DbContextOptions<ExchangePayDbContext>? _options;
        private int _unprotected;

        /// <summary>Puts this between the host's services and their database and data protection.</summary>
        public void Watch(IServiceCollection services)
        {
            services.AddSingleton<IDataProtectionProvider>(this);
            services.AddSingleton<IDbContextFactory<ExchangePayDbContext>>(this);
        }

        /// <param name="Statements">The statements the database was sent, one after the other.</param>
        public sealed record Cost(int Reads, string Statements, int Unprotected);

        public async Task<(T Result, Cost Cost)> OfAsync<T>(Func<Task<T>> call)
        {
            _statements.Clear();
            Interlocked.Exchange(ref _unprotected, 0);
            var result = await call();
            var statements = _statements.ToArray();
            return (result, new Cost(statements.Length, string.Join("\n;\n", statements), Volatile.Read(ref _unprotected)));
        }

        /// <summary>While set, nothing reaches the database: whoever asks for it fails.</summary>
        public bool DatabaseAway { get; set; }

        public ExchangePayDbContext CreateDbContext()
        {
            if (DatabaseAway)
                throw new InvalidOperationException("The database is away.");
            if (_options is null)
            {
                var options = new DbContextOptionsBuilder<ExchangePayDbContext>();
                options.UseBTCPayServerDatabase(database.ConnectionString, ExchangePayConstants.MigrationsHistoryTable);
                options.AddInterceptors(this);
                _options = options.Options;
            }
            return new ExchangePayDbContext(_options);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _statements.Enqueue(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _statements.Enqueue(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            _statements.Enqueue(command.CommandText);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public IDataProtector CreateProtector(string purpose) => new Protector(this, _protection.CreateProtector(purpose));

        private sealed class Protector(Work owner, IDataProtector inner) : IDataProtector
        {
            public IDataProtector CreateProtector(string purpose) => new Protector(owner, inner.CreateProtector(purpose));
            public byte[] Protect(byte[] plaintext) => inner.Protect(plaintext);

            public byte[] Unprotect(byte[] protectedData)
            {
                Interlocked.Increment(ref owner._unprotected);
                return inner.Unprotect(protectedData);
            }
        }
    }

    [Fact]
    public async Task An_unknown_account_an_account_without_an_address_and_a_wrong_token_cost_the_same_work()
    {
        var work = new Work(database);
        await using var host = await TestHost.CreateAsync(database, configure: work.Watch);
        var hook = await HookAsync(host);
        var plain = await host.AddAccountAsync(Store);
        await host.ReserveAsync(Store, "inv-1");
        Assert.Null((await host.AccountRowAsync(plain.Id)).WebhookToken);
        // A token of the right form, as somebody who guesses would send it.
        var guess = SecretProtector.NewToken();
        Assert.Equal(hook.Token.Length, guess.Length);
        var call = Signed(hook.Secret, DepositCall);

        var wrongToken = await work.OfAsync(() => host.Webhooks.HandleAsync(hook.Id, guess, call));
        var unknown = await work.OfAsync(() => host.Webhooks.HandleAsync(Guid.NewGuid().ToString("N"), guess, call));
        var unknownWithARealToken = await work.OfAsync(() => host.Webhooks.HandleAsync(Guid.NewGuid().ToString("N"), hook.Token, call));
        var noAddress = await work.OfAsync(() => host.Webhooks.HandleAsync(plain.Id, guess, call));

        // The answers are one and the same...
        Assert.Equal(WebhookAnswer.NotFound, wrongToken.Result);
        Assert.Equal(WebhookAnswer.NotFound, unknown.Result);
        Assert.Equal(WebhookAnswer.NotFound, unknownWithARealToken.Result);
        Assert.Equal(WebhookAnswer.NotFound, noAddress.Result);
        // ...and so is the work, whether there was a stored token to read or not: one stored token is
        // unprotected, after one read by the account's id that returns the stored token and nothing else
        // of the account.
        Assert.Equal(wrongToken.Cost, unknown.Cost);
        Assert.Equal(wrongToken.Cost, unknownWithARealToken.Cost);
        Assert.Equal(wrongToken.Cost, noAddress.Cost);
        Assert.Equal(1, wrongToken.Cost.Unprotected);
        Assert.Equal(1, wrongToken.Cost.Reads);
        Assert.Contains("\"WebhookToken\"", wrongToken.Cost.Statements);
        Assert.Contains("\"Id\" = @", wrongToken.Cost.Statements);
        Assert.DoesNotContain("\"Credentials\"", wrongToken.Cost.Statements);
        Assert.DoesNotContain("\"WebhookSecret\"", wrongToken.Cost.Statements);

        // Text no account's id can be is not looked up. That is decided by the caller's own text, so it
        // tells nothing about any account, and the comparison is still made.
        var malformed = await work.OfAsync(() => host.Webhooks.HandleAsync(hook.Id + "\u0000", hook.Token, call));
        Assert.Equal(WebhookAnswer.NotFound, malformed.Result);
        Assert.Equal(new Work.Cost(0, "", 1), malformed.Cost);

        // Only the right token goes on to the account itself.
        var right = await work.OfAsync(() => host.Webhooks.HandleAsync(hook.Id, hook.Token, call));
        Assert.Equal(200, right.Result.StatusCode);
        Assert.Equal(2, right.Cost.Reads);
        Assert.StartsWith(wrongToken.Cost.Statements + "\n;\n", right.Cost.Statements);
        Assert.Contains("\"Credentials\"", right.Cost.Statements);
        Assert.Equal(1, await host.WatchAsync());
    }

    [Theory]
    [InlineData("abc", "abc", true)]
    [InlineData("abc", "abd", false)]
    [InlineData("abc", "ab", false)]
    [InlineData("ab", "abc", false)]
    [InlineData("abc", "ABC", false)]
    [InlineData("abc", null, false)]
    [InlineData(null, null, false)]
    [InlineData("", "", false)]
    [InlineData(null, "", false)]
    [InlineData("", null, false)]
    [InlineData(null, "abc", false)]
    public void A_token_only_matches_the_very_same_token_and_never_an_absent_one(string? given, string? expected, bool matches)
    {
        Assert.Equal(matches, WebhookService.TokenMatches(given, expected));
    }

    // ---- Bodies -------------------------------------------------------------------------------------

    public static TheoryData<string> Garbage() =>
    [
        "",
        " ",
        "not json",
        "{",
        "[]",
        "null",
        "{\"method\":5,\"params\":\"x\"}",
        "{\"method\":\"deposit.processed\"}",
        "{\"method\":\"deposit.processed\",\"params\":{}}",
        "{\"method\":\"deposit.processed\",\"params\":{\"ticker\":\"\"}}",
        "{\"method\":\"deposit.processed\",\"params\":[1,2,3]}",
        "\u0000\u0000\u0000",
        "��<script>alert(1)</script>",
        string.Concat(Enumerable.Repeat("[", 5000)),
        "{\"method\":\"deposit.processed\",\"params\":{\"ticker\":\"USDT\"},\"params\":{\"ticker\":7}}"
    ];

    [Theory]
    [MemberData(nameof(Garbage))]
    public async Task A_genuine_call_with_a_body_nobody_can_read_does_no_harm(string body)
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        var before = await RowVersionsAsync();

        var signed = await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(hook.Secret, body));
        var unsigned = await host.Webhooks.HandleAsync(hook.Id, hook.Token,
            new WebhookRequest("POST", new Dictionary<string, string> { ["X-TXC-SIGNATURE"] = "00" }, body));

        // The exchange gets its answer; nothing is stored and nothing is taken for a deposit.
        Assert.Contains(signed.StatusCode, new[] { 200, 401 });
        Assert.Equal(401, unsigned.StatusCode);
        Assert.Equal(before, await RowVersionsAsync());
        await host.WatchAsync();
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        await host.WatchAsync();
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Payments.Payments);
        Assert.DoesNotContain(host.Logs.Lines, l => l.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Fact]
    public async Task A_call_that_can_not_be_read_at_all_is_answered_as_a_bad_request_and_logged_without_its_content()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");

        var answer = await host.Webhooks.HandleAsync(hook.Id, hook.Token,
            new WebhookRequest("POST", new BrokenHeaders("header-marker-91c2 " + hook.Secret), DepositCall));

        Assert.Equal(new WebhookAnswer(400, null, null), answer);
        Assert.Equal(0, await host.WatchAsync());
        var line = Assert.Single(host.Logs.Of<WebhookService>());
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, line.Level);
        Assert.Contains(hook.Id, line.Message);
        Assert.DoesNotContain("header-marker-91c2", line.Everything);
        Assert.DoesNotContain(Marker, line.Everything);
        Assert.DoesNotContain(hook.Secret, line.Everything);
        Assert.DoesNotContain(hook.Token, line.Everything);
    }

    [Fact]
    public async Task No_token_secret_key_or_body_ever_reaches_a_log()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        var other = await HookAsync(host, "store-other");
        await host.ReserveAsync(Store, "inv-1");
        var credentials = await CredentialsAsync(host, hook.Id);
        host.Advance(TimeSpan.FromSeconds(30));
        hook.Account.Exchange.Put(host.Deposit("wb-1", 40m));

        await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(hook.Secret, DepositCall));
        await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed(credentials.ApiSecret, DepositCall));
        await host.Webhooks.HandleAsync(hook.Id, hook.Token, Signed("forged-secret-55aa", DepositCall));
        await host.Webhooks.HandleAsync(hook.Id, other.Token, Signed(other.Secret, DepositCall));
        await host.Webhooks.HandleAsync(hook.Id, "guessed-token-66bb", Signed(hook.Secret, DepositCall));
        await host.Webhooks.HandleAsync("unknown-account-77cc", hook.Token, Signed(hook.Secret, DepositCall));
        await host.Webhooks.HandleAsync(hook.Id, hook.Token, new WebhookRequest("POST", new BrokenHeaders(hook.Secret), DepositCall));
        var renewed = await host.Accounts.RegenerateWebhookTokenAsync(Store, hook.Id);
        await host.Webhooks.HandleAsync(hook.Id, renewed!, Signed(hook.Secret, DepositCall));
        var controller = Controller(host, DepositCall, Signed(hook.Secret, DepositCall).Headers);
        await controller.ReceiveAt(hook.Id, renewed!);
        await controller.ReceiveAt(hook.Id, "guessed-token-66bb");
        await host.WatchAsync();
        host.Advance(DepositFollowPolicy.FollowUpDelay);
        await host.WatchAsync();
        Assert.Equal("inv-1", host.Payments.Single().InvoiceId);

        var logged = host.Logs.Everything;
        Assert.NotEmpty(host.Logs.Lines);
        foreach (var secret in new[]
                 {
                     hook.Token, renewed!, other.Token, hook.Secret, other.Secret, credentials.ApiSecret, credentials.Passphrase!,
                     hook.Account.ApiKey, "forged-secret-55aa", "guessed-token-66bb", "unknown-account-77cc", Marker,
                     WhiteBitSigner.Sign(hook.Secret, WhiteBitSigner.Payload(DepositCall)), WhiteBitSigner.Payload(DepositCall)
                 })
            Assert.DoesNotContain(secret, logged);
        // Neither does what is stored for the address: it is kept protected.
        var row = await host.AccountRowAsync(hook.Id);
        Assert.DoesNotContain(renewed!, row.WebhookToken);
        Assert.DoesNotContain(hook.Secret, row.WebhookSecret);
    }

    // ---- The endpoint -------------------------------------------------------------------------------

    private static ExchangePayWebhookController Controller(TestHost host, string body, IReadOnlyDictionary<string, string>? headers = null,
        string method = "POST") => Controller(host, Encoding.UTF8.GetBytes(body), headers, method);

    private static ExchangePayWebhookController Controller(TestHost host, byte[] body, IReadOnlyDictionary<string, string>? headers = null,
        string method = "POST") => Controller(host, new MemoryStream(body), headers, method);

    /// <summary>The endpoint with a request in hand. A body says how large it is only when the test sets that.</summary>
    private static ExchangePayWebhookController Controller(TestHost host, Stream body, IReadOnlyDictionary<string, string>? headers = null,
        string method = "POST", long? declaredLength = null, WebhookRateLimit? limit = null, IPAddress? caller = null)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = caller;
        http.Request.Method = method;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("pay.example");
        http.Request.Body = body;
        http.Request.ContentLength = declaredLength;
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            http.Request.Headers[name] = value;
        return new ExchangePayWebhookController(host.Webhooks, limit ?? new WebhookRateLimit(TimeProvider.System))
        {
            ControllerContext = new ControllerContext { HttpContext = http, RouteData = new RouteData() }
        };
    }

    /// <summary>
    /// The clock the limit counts by, moved only by the test. It is the clock that only runs forward, not
    /// the date, which the test can set to anything.
    /// </summary>
    private sealed class Ticking : TimeProvider
    {
        private long _milliseconds = 5_000_000;

        public DateTimeOffset Date { get; set; } = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _milliseconds);
        public override DateTimeOffset GetUtcNow() => Date;

        public void Pass(int milliseconds)
        {
            Interlocked.Add(ref _milliseconds, milliseconds);
            Date += TimeSpan.FromMilliseconds(milliseconds);
        }
    }

    /// <summary>The address of the caller with this number: each number is another caller.</summary>
    private static IPAddress CallerNo(int number) => new([10, (byte)(number >> 16), (byte)(number >> 8), (byte)number]);

    /// <summary>A call whose signature covers the body itself, so it only verifies when the body arrives byte for byte.</summary>
    private static Dictionary<string, string> BodySignature(string secret, byte[] body) => new()
    {
        ["x-txc-signature"] = Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA512.HashData(Encoding.UTF8.GetBytes(secret), body))
    };

    [Fact]
    public async Task The_endpoint_hands_the_call_on_exactly_as_it_arrived()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        // Spacing, escapes and letters outside ASCII: any change to the body would break the signature.
        var body = Encoding.UTF8.GetBytes("{ \"method\" : \"deposit.accepted\",\r\n\t\"params\":{\"ticker\":\"USDT\",\"memo\":\"grüß \\u00e9 €\"} , \"id\":\"9\" }  ");

        var result = await Controller(host, body, BodySignature(hook.Secret, body)).ReceiveAt(hook.Id, hook.Token);

        Assert.Equal(200, Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.Equal(1, await host.WatchAsync());
    }

    [Fact]
    public async Task The_endpoint_answers_a_wrong_address_with_a_bare_not_found()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        var headers = Signed(hook.Secret, DepositCall).Headers;

        var wrongToken = Controller(host, DepositCall, headers);
        var unknownAccount = Controller(host, DepositCall, headers);
        var first = await wrongToken.ReceiveAt(hook.Id, hook.Token + "x");
        var second = await unknownAccount.ReceiveAt("no-such-account", hook.Token);

        Assert.Equal(404, Assert.IsType<StatusCodeResult>(first).StatusCode);
        Assert.Equal(404, Assert.IsType<StatusCodeResult>(second).StatusCode);
        // Nothing in either answer tells the two apart.
        Assert.Empty(wrongToken.Response.Headers);
        Assert.Empty(unknownAccount.Response.Headers);
        Assert.Equal(0, await host.WatchAsync());
    }

    [Fact]
    public async Task The_endpoint_refuses_a_body_over_the_limit_and_tells_a_stranger_nothing_about_it()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        Assert.Equal(64 * 1024, WebhookService.MaxBodyBytes);
        static byte[] Padded(int length)
        {
            var body = Enumerable.Repeat((byte)' ', length).ToArray();
            Encoding.UTF8.GetBytes("{\"method\":\"deposit.processed\",\"params\":{\"ticker\":\"USDT\"}}").CopyTo(body, 0);
            return body;
        }

        // One byte too many: refused, although address and signature are right. The largest body allowed passes.
        var tooLarge = Padded(WebhookService.MaxBodyBytes + 1);
        var over = await Controller(host, tooLarge, BodySignature(hook.Secret, tooLarge)).ReceiveAt(hook.Id, hook.Token);
        Assert.Equal(413, Assert.IsType<StatusCodeResult>(over).StatusCode);
        Assert.Equal(0, await host.WatchAsync());

        // A stranger is answered as for any other body: the address is checked first, and the size is not looked at.
        var stranger = await Controller(host, tooLarge).ReceiveAt("no-such-account", "no-such-token");
        Assert.Equal(404, Assert.IsType<StatusCodeResult>(stranger).StatusCode);
        var wrongToken = await Controller(host, tooLarge, BodySignature(hook.Secret, tooLarge)).ReceiveAt(hook.Id, hook.Token + "x");
        Assert.Equal(404, Assert.IsType<StatusCodeResult>(wrongToken).StatusCode);
        var huge = await Controller(host, new byte[5 * 1024 * 1024]).ReceiveAt(hook.Id, hook.Token);
        Assert.Equal(413, Assert.IsType<StatusCodeResult>(huge).StatusCode);

        var largest = Padded(WebhookService.MaxBodyBytes);
        var within = await Controller(host, largest, BodySignature(hook.Secret, largest)).ReceiveAt(hook.Id, hook.Token);
        Assert.Equal(200, Assert.IsType<StatusCodeResult>(within).StatusCode);
        Assert.Equal(1, await host.WatchAsync());
        Assert.Empty(await host.AllDepositsAsync());
    }

    // ---- The order: the address, then the size, then the content -----------------------------------

    /// <summary>A request body of a given length that counts what is read of it.</summary>
    private sealed class CountedBody(long length) : Stream
    {
        private long _left = length;

        public long BytesRead { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = (int)Math.Min(buffer.Length, _left);
            buffer.Span[..count].Fill((byte)' ');
            _left -= count;
            BytesRead += count;
            return ValueTask.FromResult(count);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_endpoint_reads_nothing_of_the_body_of_a_caller_without_the_address(bool saysItsLength)
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        var plain = await host.AddAccountAsync(Store, "binance");
        await host.ReserveAsync(Store, "inv-1");
        const long length = 5L * 1024 * 1024;

        foreach (var (accountId, token) in new[]
                 {
                     ("no-such-account", hook.Token), (hook.Id, hook.Token + "x"), (hook.Id, SecretProtector.NewToken()),
                     (hook.Id + "\u0000", hook.Token), (plain.Id, hook.Token), ("", ""),
                 })
        {
            var body = new CountedBody(length);
            var result = await Controller(host, body, declaredLength: saysItsLength ? length : null).ReceiveAt(accountId, token);

            Assert.Equal(404, Assert.IsType<StatusCodeResult>(result).StatusCode);
            Assert.Equal(0, body.BytesRead);
        }
        Assert.Equal(0, await host.WatchAsync());
    }

    [Fact]
    public async Task The_endpoint_does_not_start_on_a_body_that_says_it_is_over_the_limit()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);

        var over = new CountedBody(WebhookService.MaxBodyBytes + 1);
        var refused = await Controller(host, over, declaredLength: WebhookService.MaxBodyBytes + 1).ReceiveAt(hook.Id, hook.Token);
        Assert.Equal(413, Assert.IsType<StatusCodeResult>(refused).StatusCode);
        Assert.Equal(0, over.BytesRead);

        // The largest body allowed is read to its end; it is refused for what it is, not for its size.
        var largest = new CountedBody(WebhookService.MaxBodyBytes);
        var read = await Controller(host, largest, declaredLength: WebhookService.MaxBodyBytes).ReceiveAt(hook.Id, hook.Token);
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(read).StatusCode);
        Assert.Equal(WebhookService.MaxBodyBytes, largest.BytesRead);
    }

    [Fact]
    public async Task The_endpoint_stops_at_the_limit_when_a_body_does_not_say_how_large_it_is()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);

        // A body sent in pieces, as large as the caller likes.
        var endless = new CountedBody(long.MaxValue);
        var refused = await Controller(host, endless).ReceiveAt(hook.Id, hook.Token);

        Assert.Equal(413, Assert.IsType<StatusCodeResult>(refused).StatusCode);
        Assert.InRange(endless.BytesRead, WebhookService.MaxBodyBytes + 1, WebhookService.MaxBodyBytes + 8192);
    }

    // ---- Behind a real server -----------------------------------------------------------------------

    /// <summary>
    /// The endpoint behind a real server: Kestrel on a loopback port with the framework's own routing,
    /// filters and binding in front of this one controller. Counts what is read of request bodies above the
    /// server, and keeps every failure that leaves the endpoint.
    /// </summary>
    private sealed class Served : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private long _bodyBytesRead;

        private Served(WebApplication app, ConcurrentQueue<(string, LogLevel, string)> logged)
        {
            _app = app;
            Logged = logged;
        }

        private int _answered;

        public int Port { get; private set; }
        public long BodyBytesRead => Interlocked.Read(ref _bodyBytesRead);
        public int Answered => Volatile.Read(ref _answered);
        public ConcurrentQueue<Exception> Failures { get; } = new();

        /// <summary>Everything the server, the framework and the plugin log while serving, at any level.</summary>
        public ConcurrentQueue<(string Category, LogLevel Level, string Text)> Logged { get; }

        public static async Task<Served> StartAsync(TestHost host, TimeProvider? limitTime = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Trace);
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(host.Webhooks);
            builder.Services.AddSingleton(new WebhookRateLimit(limitTime ?? TimeProvider.System));
            // The endpoint asks it before anything else; the host's own, so that a test can begin a removal.
            builder.Services.AddSingleton(host.Get<RemovalState>());
            builder.Services.AddControllers().ConfigureApplicationPartManager(parts =>
            {
                parts.ApplicationParts.Clear();
                parts.ApplicationParts.Add(new AssemblyPart(typeof(ExchangePayWebhookController).Assembly));
                parts.ApplicationParts.Add(new AssemblyPart(typeof(BTCPayServer.Controllers.UIErrorController).Assembly));
                foreach (var provider in parts.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
                    parts.FeatureProviders.Remove(provider);
                parts.FeatureProviders.Add(new OnlyTheEndpoint());
            });
            var logged = new ConcurrentQueue<(string, LogLevel, string)>();
            builder.Logging.AddProvider(new Recorder(logged));
            var app = builder.Build();
            var served = new Served(app, logged);
            // As BTCPay Server does with its pages on: an answer that is only an error status, and whatever
            // leaves an endpoint, is sent through its own error page.
            app.UseStatusCodePagesWithReExecute("/errors/{0}");
            app.UseExceptionHandler("/errors/500");
            app.UseRouting();
            app.Use(async (http, next) =>
            {
                http.Request.Body = new Counting(http.Request.Body, read => Interlocked.Add(ref served._bodyBytesRead, read));
                try
                {
                    await next(http);
                }
                catch (Exception ex)
                {
                    served.Failures.Enqueue(ex);
                    throw;
                }
                finally
                {
                    Interlocked.Increment(ref served._answered);
                }
            });
            app.MapControllers();
            await app.StartAsync();
            served.Port = new Uri(app.Urls.Single()).Port;
            return served;
        }

        public static string Head(string accountId, string token, params string[] headers) =>
            $"POST /plugins/exchangepay/webhook/{accountId}/{token} HTTP/1.1\r\nHost: pay.example\r\n" +
            string.Concat(headers.Select(h => h + "\r\n")) + "\r\n";

        /// <summary>
        /// Sends a request written by hand, so that the test decides what of the body ever leaves, and
        /// returns the status of the answer. The answer is awaited while the rest is still on its way.
        /// </summary>
        public async Task<int> SendAsync(string head, Func<Stream, Task>? rest = null)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, Port);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            var status = StatusAsync(stream);
            if (rest is not null)
            {
                try
                {
                    await rest(stream);
                }
                catch (IOException)
                {
                    // The server hangs up on a body it refused.
                }
            }
            return await status.WaitAsync(TimeSpan.FromSeconds(60));
        }

        /// <summary>
        /// Sends a request and returns the whole answer as the server wrote it, without the line that says
        /// when: the status, the headers and whatever follows them.
        /// </summary>
        public async Task<string> AnswerAsync(string accountId, string token, params string[] headers)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, Port);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(Head(accountId, token, [.. headers, "Connection: close"])));
            using var reader = new StreamReader(stream, Encoding.ASCII);
            var answer = await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(60));
            return string.Join("\r\n", answer.Split("\r\n").Where(line => !line.StartsWith("Date:", StringComparison.OrdinalIgnoreCase)));
        }

        private static async Task<int> StatusAsync(Stream stream)
        {
            var line = new StringBuilder();
            var one = new byte[1];
            while (line.Length == 0 || line[^1] != '\n')
            {
                if (await stream.ReadAsync(one) == 0)
                    break;
                line.Append((char)one[0]);
            }
            return int.Parse(line.ToString().Split(' ')[1]);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        private sealed class Recorder(ConcurrentQueue<(string, LogLevel, string)> logged) : ILoggerProvider
        {
            public ILogger CreateLogger(string categoryName) => new Category(categoryName, logged);
            public void Dispose() { }

            private sealed class Category(string name, ConcurrentQueue<(string, LogLevel, string)> logged) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                    logged.Enqueue((name, logLevel, formatter(state, exception) + (exception is null ? "" : "\n" + exception)));
            }
        }

        private sealed class OnlyTheEndpoint : ControllerFeatureProvider
        {
            protected override bool IsController(TypeInfo typeInfo) =>
                typeInfo.AsType() == typeof(ExchangePayWebhookController) || typeInfo.AsType() == typeof(BTCPayServer.Controllers.UIErrorController);
        }

        private sealed class Counting(Stream inner, Action<int> onRead) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var read = await inner.ReadAsync(buffer, cancellationToken);
                onRead(read);
                return read;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            public override int Read(byte[] buffer, int offset, int count)
            {
                var read = inner.Read(buffer, offset, count);
                onRead(read);
                return read;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    /// <summary>A body in the pieces a caller sends when it does not say how large the whole is.</summary>
    private static async Task SendInPiecesAsync(Stream stream, byte[] body, int pieceLength)
    {
        for (var at = 0; at < body.Length; at += pieceLength)
        {
            var piece = body.AsMemory(at, Math.Min(pieceLength, body.Length - at));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(piece.Length.ToString("x") + "\r\n"));
            await stream.WriteAsync(piece);
            await stream.WriteAsync("\r\n"u8.ToArray());
        }
        await stream.WriteAsync("0\r\n\r\n"u8.ToArray());
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("multipart/form-data; boundary=x")]
    public async Task Behind_a_real_server_a_caller_without_the_address_is_answered_before_any_of_its_body_is_read(string contentType)
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await using var served = await Served.StartAsync(host);
        var body = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("accountId=a&token=b&", 200)));

        // The whole body is sent: nothing of it is read above the server, whatever the caller says it is.
        var unknown = await served.SendAsync(
            Served.Head("no-such-account", hook.Token, "Content-Type: " + contentType, "Content-Length: " + body.Length),
            stream => stream.WriteAsync(body).AsTask());
        var inPieces = await served.SendAsync(
            Served.Head(hook.Id, hook.Token + "x", "Content-Type: " + contentType, "Transfer-Encoding: chunked"),
            stream => SendInPiecesAsync(stream, body, 512));
        // No body is sent at all, though one is announced: the answer does not wait for it.
        var unsent = await served.SendAsync(
            Served.Head(hook.Id, SecretProtector.NewToken(), "Content-Type: " + contentType, "Content-Length: " + body.Length));

        Assert.Equal(404, unknown);
        Assert.Equal(404, inPieces);
        Assert.Equal(404, unsent);
        Assert.Equal(0, served.BodyBytesRead);
        Assert.Empty(served.Failures);
    }

    [Fact]
    public async Task Behind_a_real_server_every_call_is_answered_not_found_once_the_plugin_s_data_is_being_removed()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await using var served = await Served.StartAsync(host);
        var before = await served.AnswerAsync(hook.Id, hook.Token, "Content-Length: 0");

        host.Get<RemovalState>().Begin();
        var after = await served.AnswerAsync(hook.Id, hook.Token, "Content-Length: 0");
        var unknown = await served.AnswerAsync("no-such-account", hook.Token, "Content-Length: 0");

        // Before, the call got as far as its signature. Now the address answers like one that never was.
        Assert.StartsWith("HTTP/1.1 401 ", before);
        Assert.Equal("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\nServer: Kestrel\r\n\r\n", after);
        Assert.Equal(after, unknown);
        Assert.Equal(0, host.Get<RemovalState>().AtWork);
        Assert.Empty(served.Failures);
    }

    [Fact]
    public async Task Behind_a_real_server_a_refused_call_gets_its_status_and_no_page()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        var plain = await host.AddAccountAsync(Store, "binance");
        await using var served = await Served.StartAsync(host);
        // What a browser sends, and what makes BTCPay Server answer an error with a page of its own.
        const string browser = "Accept: text/html,application/xhtml+xml";

        var unknown = await served.AnswerAsync("no-such-account", hook.Token, browser, "Content-Length: 0");
        var wrongToken = await served.AnswerAsync(hook.Id, hook.Token + "x", browser, "Content-Length: 0");
        var noAddress = await served.AnswerAsync(plain.Id, hook.Token, browser, "Content-Length: 0");
        var tooLarge = await served.AnswerAsync(hook.Id, hook.Token, browser, "Content-Length: " + (WebhookService.MaxBodyBytes + 1));
        var unsigned = await served.AnswerAsync(hook.Id, hook.Token, browser, "Content-Length: 0");

        // The status, that there is no body, and nothing else: no page is made for whoever calls.
        Assert.Equal("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\nServer: Kestrel\r\n\r\n", unknown);
        // No account, a wrong token and an account without a webhook address are the same answer, byte for byte.
        Assert.Equal(unknown, wrongToken);
        Assert.Equal(unknown, noAddress);
        Assert.Equal("HTTP/1.1 413 Payload Too Large\r\nContent-Length: 0\r\nConnection: close\r\nServer: Kestrel\r\n\r\n", tooLarge);
        Assert.Equal("HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\nServer: Kestrel\r\n\r\n", unsigned);
        Assert.Equal(0, served.BodyBytesRead);
        Assert.Equal(5, served.Answered);
        Assert.Empty(served.Failures);
    }

    [Fact]
    public async Task Behind_a_real_server_a_genuine_call_arrives_as_it_was_sent()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        await using var served = await Served.StartAsync(host);
        var call = Signed(hook.Secret, DepositCall);
        var body = Encoding.UTF8.GetBytes(call.Body);
        var headers = call.Headers.Select(h => h.Key + ": " + h.Value).ToArray();

        var whole = await served.SendAsync(Served.Head(hook.Id, hook.Token, [.. headers, "Content-Length: " + body.Length]),
            stream => stream.WriteAsync(body).AsTask());
        Assert.Equal(200, whole);
        Assert.Equal(body.Length, served.BodyBytesRead);
        Assert.Equal(1, await host.WatchAsync());

        // The same call in pieces, and one whose signature is another account's.
        host.Advance(TimeSpan.FromMinutes(1));
        var reads = await host.WatchAsync();
        var inPieces = await served.SendAsync(Served.Head(hook.Id, hook.Token, [.. headers, "Transfer-Encoding: chunked"]),
            stream => SendInPiecesAsync(stream, body, 16));
        Assert.Equal(200, inPieces);
        Assert.Equal(1, await host.WatchAsync());
        var forged = Signed("forged-secret-55aa", DepositCall).Headers.Select(h => h.Key + ": " + h.Value).ToArray();
        var rejected = await served.SendAsync(Served.Head(hook.Id, hook.Token, [.. forged, "Content-Length: " + body.Length]),
            stream => stream.WriteAsync(body).AsTask());
        Assert.Equal(401, rejected);
        Assert.Empty(served.Failures);
        _ = reads;
    }

    [Fact]
    public async Task Behind_a_real_server_a_body_over_the_limit_is_refused_without_a_failure()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await using var served = await Served.StartAsync(host);

        // Announced as too large: refused before a byte of it is sent.
        var announced = await served.SendAsync(Served.Head(hook.Id, hook.Token, "Content-Length: " + (WebhookService.MaxBodyBytes + 1)));
        Assert.Equal(413, announced);
        Assert.Equal(0, served.BodyBytesRead);

        // Sent in pieces without an end: read up to the limit and refused.
        var inPieces = await served.SendAsync(Served.Head(hook.Id, hook.Token, "Transfer-Encoding: chunked"),
            stream => SendInPiecesAsync(stream, new byte[1024 * 1024], 4096));
        Assert.Equal(413, inPieces);
        Assert.Empty(served.Failures);
        Assert.InRange(served.BodyBytesRead, 0, WebhookService.MaxBodyBytes + 8192);
    }

    [Fact]
    public async Task Behind_a_real_server_a_body_that_breaks_off_is_the_callers_fault_and_no_error()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        await using var served = await Served.StartAsync(host);

        // The right address, a body announced and begun, and then the caller hangs up.
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, served.Port);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(Served.Head(hook.Id, hook.Token, "Content-Length: 1000") + "{\"method\":"));
            await stream.FlushAsync();
            for (var i = 0; i < 1200 && served.BodyBytesRead == 0; i++)
                await Task.Delay(25);
        }
        for (var i = 0; i < 1200 && served.Answered == 0; i++)
            await Task.Delay(25);

        Assert.Equal(1, served.Answered);
        // Either the server says the body ended early, which the endpoint answers, or the request is
        // called off. Neither is a failure of this server, and neither is logged as one.
        Assert.All(served.Failures, failure => Assert.IsAssignableFrom<OperationCanceledException>(failure));
        Assert.DoesNotContain(served.Logged, line => line.Level >= LogLevel.Warning);
        Assert.Equal(0, await host.WatchAsync());
    }

    // ---- How often ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_caller_over_its_limit_is_told_to_wait_and_costs_nothing_more()
    {
        var work = new Work(database);
        await using var host = await TestHost.CreateAsync(database, configure: work.Watch);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        var time = new Ticking();
        var limit = new WebhookRateLimit(time);
        var caller = IPAddress.Parse("203.0.113.9");
        var genuine = Signed(hook.Secret, DepositCall);
        Task<IActionResult> Stranger() => Controller(host, new CountedBody(0), limit: limit, caller: caller).ReceiveAt("no-such-account", hook.Token);

        // A hundred calls at once are let in and answered for what they are.
        for (var i = 0; i < 100; i++)
            Assert.Equal(404, Assert.IsType<StatusCodeResult>(await Stranger()).StatusCode);

        // The next one is not: no read of the database, no stored secret unprotected, no byte of the body.
        var body = new CountedBody(1000);
        var over = Controller(host, body, declaredLength: 1000, limit: limit, caller: caller);
        var (refused, cost) = await work.OfAsync(() => over.ReceiveAt("no-such-account", hook.Token));
        Assert.Equal(429, Assert.IsType<StatusCodeResult>(refused).StatusCode);
        Assert.Equal(new Work.Cost(0, "", 0), cost);
        Assert.Equal(0, body.BytesRead);
        // The right address gets the same answer from that caller, so the answer says nothing about accounts.
        var known = await Controller(host, new MemoryStream(Encoding.UTF8.GetBytes(DepositCall)), genuine.Headers, limit: limit, caller: caller).ReceiveAt(hook.Id, hook.Token);
        Assert.Equal(429, Assert.IsType<StatusCodeResult>(known).StatusCode);
        Assert.Equal(0, await host.WatchAsync());

        // Another caller is not held up by it.
        var other = await Controller(host, new MemoryStream(Encoding.UTF8.GetBytes(DepositCall)), genuine.Headers, limit: limit, caller: IPAddress.Parse("198.51.100.7"))
            .ReceiveAt(hook.Id, hook.Token);
        Assert.Equal(200, Assert.IsType<StatusCodeResult>(other).StatusCode);
        Assert.Equal(1, await host.WatchAsync());

        // The caller is let in again a fifth of a second later, for one call. The calls it made while it
        // was refused did not make that wait any longer.
        time.Pass(199);
        Assert.Equal(429, Assert.IsType<StatusCodeResult>(await Stranger()).StatusCode);
        time.Pass(1);
        Assert.Equal(404, Assert.IsType<StatusCodeResult>(await Stranger()).StatusCode);
        Assert.Equal(429, Assert.IsType<StatusCodeResult>(await Stranger()).StatusCode);
        // A caller told to wait is not written about: whoever floods the address would flood the log.
        Assert.Empty(host.Logs.Of<WebhookService>());
        Assert.DoesNotContain("203.0.113.9", host.Logs.Everything);
    }

    [Fact]
    public void A_caller_may_call_a_hundred_times_at_once_and_five_times_a_second_for_good()
    {
        var time = new Ticking();
        var limit = new WebhookRateLimit(time);
        var caller = CallerNo(1);
        Assert.Equal((100, 5), (WebhookRateLimit.Burst, WebhookRateLimit.PerSecond));

        Assert.Equal(100, Enumerable.Range(0, 150).Count(_ => limit.Admits(caller)));

        // Fifty calls a second for a minute: five of them a second get in.
        var let = 0;
        for (var i = 0; i < 3000; i++)
        {
            time.Pass(20);
            if (limit.Admits(caller))
                let++;
        }
        Assert.Equal(300, let);

        // After twenty seconds of silence the caller has its hundred at once again, and never more than
        // that, however long it stayed away.
        time.Pass(20_000);
        Assert.Equal(100, Enumerable.Range(0, 150).Count(_ => limit.Admits(caller)));
        time.Pass(3_600_000);
        Assert.Equal(100, Enumerable.Range(0, 150).Count(_ => limit.Admits(caller)));
    }

    [Theory]
    [InlineData("203.0.113.9", "203.0.113.9")]
    [InlineData("::ffff:203.0.113.9", "203.0.113.9")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:3::1", "2001:db8:1:3::/64")]
    [InlineData("fe80::1%3", "fe80::/64")]
    [InlineData("::1", "::/64")]
    [InlineData(null, "unknown")]
    public void Calls_are_counted_by_address_and_for_IPv6_by_network(string? remoteAddress, string countedAs)
    {
        // Nothing a caller sends takes part: not the account id, not a header.
        Assert.Equal(countedAs, WebhookRateLimit.Caller(remoteAddress is null ? null : IPAddress.Parse(remoteAddress)));
    }

    [Fact]
    public void The_addresses_of_one_IPv6_network_share_a_count()
    {
        var limit = new WebhookRateLimit(new Ticking());

        for (var i = 1; i <= 100; i++)
            Assert.True(limit.Admits(IPAddress.Parse($"2001:db8:1:2::{i:x}")));
        Assert.False(limit.Admits(IPAddress.Parse("2001:db8:1:2:ffff:ffff:ffff:ffff")));
        // The network next to it is another caller.
        Assert.True(limit.Admits(IPAddress.Parse("2001:db8:1:3::1")));

        // An IPv4 caller is the same caller in either spelling of its address.
        for (var i = 0; i < 100; i++)
            Assert.True(limit.Admits(IPAddress.Parse(i % 2 == 0 ? "203.0.113.9" : "::ffff:203.0.113.9")));
        Assert.False(limit.Admits(IPAddress.Parse("203.0.113.9")));
        Assert.False(limit.Admits(IPAddress.Parse("::ffff:203.0.113.9")));
        Assert.True(limit.Admits(IPAddress.Parse("203.0.113.10")));

        // Calls that come without an address are one caller.
        for (var i = 0; i < 100; i++)
            Assert.True(limit.Admits(null));
        Assert.False(limit.Admits(null));
        Assert.Equal(5, limit.Callers);
    }

    [Fact]
    public void However_many_addresses_call_the_table_of_callers_keeps_its_size()
    {
        var time = new Ticking();
        var limit = new WebhookRateLimit(time);
        Assert.Equal(256, WebhookRateLimit.MaxCallers);

        // Ten thousand callers at once: each is let in, and the table holds two hundred and fifty-six of them.
        Assert.Equal(10_000, Enumerable.Range(0, 10_000).Count(n => limit.Admits(CallerNo(n))));
        Assert.Equal(256, limit.Callers);

        // A place is free when its caller's count is gone, a fifth of a second after a single call.
        time.Pass(199);
        Assert.True(limit.Admits(CallerNo(20_000)));
        Assert.Equal(256, limit.Callers);
        time.Pass(1);
        Assert.True(limit.Admits(CallerNo(20_001)));
        // Everybody who called once before has left; the two who came since have not.
        Assert.Equal(2, limit.Callers);

        // And so on, however often the table fills up and empties.
        for (var round = 1; round <= 5; round++)
        {
            time.Pass(1000);
            Assert.Equal(2_000, Enumerable.Range(0, 2_000).Count(n => limit.Admits(CallerNo(round * 30_000 + n))));
            Assert.Equal(256, limit.Callers);
        }
    }

    [Fact]
    public void When_every_place_is_taken_a_newcomer_gets_the_place_of_the_caller_whose_count_ends_first()
    {
        var time = new Ticking();
        var limit = new WebhookRateLimit(time);
        // Strangers from two hundred and fifty-six addresses call fifty times each: every place is taken,
        // and none of their counts is gone for ten seconds.
        for (var n = 0; n < 256; n++)
            Assert.Equal(50, Enumerable.Range(0, 50).Count(_ => limit.Admits(CallerNo(n))));
        // Half of them call ten times more.
        for (var n = 0; n < 128; n++)
            Assert.Equal(10, Enumerable.Range(0, 10).Count(_ => limit.Admits(CallerNo(n))));
        Assert.Equal(256, limit.Callers);

        // The caller the address is there for is let in at once, and again, within its own limit.
        time.Pass(50);
        Assert.Equal(100, Enumerable.Range(0, 150).Count(_ => limit.Admits(CallerNo(1000))));
        Assert.Equal(256, limit.Callers);

        // It took the place of one who had called the least. Who called more kept place and count: of
        // their hundred at once, forty are left to each.
        for (var n = 0; n < 128; n++)
            Assert.Equal(40, Enumerable.Range(0, 60).Count(_ => limit.Admits(CallerNo(n))));
        Assert.Equal(256, limit.Callers);
        // More newcomers, one after the other: each gets the place of whoever's count ends first, and
        // from the second on that is the newcomer before it.
        for (var n = 2000; n < 2128; n++)
            Assert.True(limit.Admits(CallerNo(n)));
        Assert.Equal(256, limit.Callers);
        // Nobody who called more lost a place: each is still at its limit.
        for (var n = 0; n < 128; n++)
            Assert.False(limit.Admits(CallerNo(n)));
        // The caller the address is there for kept its place too, and its count.
        Assert.False(limit.Admits(CallerNo(1000)));
        time.Pass(200);
        Assert.True(limit.Admits(CallerNo(1000)));
        Assert.False(limit.Admits(CallerNo(1000)));
    }

    [Fact]
    public void All_callers_together_have_a_limit_of_their_own()
    {
        var time = new Ticking();
        var limit = new WebhookRateLimit(time);
        Assert.Equal((25_600, 1_280), (WebhookRateLimit.BurstOfAll, WebhookRateLimit.PerSecondOfAll));

        // Forty thousand addresses call once each, at the same moment: what a full table of callers at
        // their limits could ask for is let in, and no more.
        Assert.Equal(25_600, Enumerable.Range(0, 40_000).Count(n => limit.Admits(CallerNo(n))));
        Assert.Equal(256, limit.Callers);
        // Then nobody is let in, with a place or without one ...
        Assert.False(limit.Admits(CallerNo(25_599)));
        Assert.False(limit.Admits(CallerNo(50_000)));
        Assert.Equal(256, limit.Callers);
        // ... until time has passed: one thousand two hundred and eighty calls a second for all together.
        time.Pass(1000);
        Assert.Equal(1_280, Enumerable.Range(60_000, 5_000).Count(n => limit.Admits(CallerNo(n))));
        time.Pass(250);
        Assert.Equal(320, Enumerable.Range(70_000, 5_000).Count(n => limit.Admits(CallerNo(n))));

        // A call that is refused counts for nothing: of two thousand calls a second for a minute, a
        // minute's calls get in.
        var let = 0;
        for (var i = 0; i < 6000; i++)
        {
            time.Pass(10);
            let += Enumerable.Range(0, 20).Count(k => limit.Admits(CallerNo(100_000 + i * 20 + k)));
        }
        Assert.Equal(60 * 1_280, let);
        Assert.Equal(256, limit.Callers);
    }

    [Fact]
    public async Task Calls_that_arrive_at_the_same_moment_are_each_counted_once()
    {
        const int threads = 4, rounds = 300, callsEach = 60;
        var time = new Ticking();
        var limit = new WebhookRateLimit(time);
        var letAsOne = 0;
        var letAlone = 0;
        var failures = new ConcurrentQueue<Exception>();
        var sizes = new ConcurrentQueue<int>();
        var started = 0;
        // Between two rounds, while every thread waits: the size of the table, then a fifth of a second passes.
        using var round = new Barrier(threads, _ =>
        {
            sizes.Enqueue(limit.Callers);
            time.Pass(200);
        });

        await Task.WhenAll(Enumerable.Range(0, threads).Select(thread => Task.Factory.StartNew(() =>
        {
            for (var r = 0; r < rounds; r++)
            {
                // A round starts for all threads at once, as nearly as threads can be made to.
                Interlocked.Increment(ref started);
                var giveUp = Environment.TickCount64 + 5000;
                while (Volatile.Read(ref started) < threads * (r + 1) && Environment.TickCount64 < giveUp)
                    Thread.SpinWait(8);
                try
                {
                    for (var i = 0; i < callsEach; i++)
                    {
                        // One caller all threads call as, and a caller nobody called as before.
                        if (limit.Admits(CallerNo(1)))
                            Interlocked.Increment(ref letAsOne);
                        if (limit.Admits(CallerNo(1000 + (thread * rounds + r) * callsEach + i)))
                            Interlocked.Increment(ref letAlone);
                    }
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                }
                if (!round.SignalAndWait(TimeSpan.FromSeconds(120)))
                    return;
            }
        }, TaskCreationOptions.LongRunning)));

        Assert.Empty(failures);
        // The shared caller: its hundred at once, then one more call each round, whichever thread got it.
        Assert.Equal(100 + rounds - 1, letAsOne);
        // Each of the others called once and found a place: those of the round before had left by then.
        Assert.Equal(threads * rounds * callsEach, letAlone);
        Assert.Equal(rounds, sizes.Count);
        Assert.All(sizes, size => Assert.Equal(1 + threads * callsEach, size));
    }

    [Fact]
    public void Setting_the_date_of_the_server_changes_no_count()
    {
        var time = new Ticking();
        var limit = new WebhookRateLimit(time);
        var caller = CallerNo(1);
        Assert.Equal(100, Enumerable.Range(0, 150).Count(_ => limit.Admits(caller)));

        // Set back a day: the caller does not wait a day.
        time.Date -= TimeSpan.FromDays(1);
        Assert.False(limit.Admits(caller));
        time.Pass(200);
        Assert.True(limit.Admits(caller));
        Assert.False(limit.Admits(caller));
        // Set on by two: the count is not gone either.
        time.Date += TimeSpan.FromDays(2);
        Assert.False(limit.Admits(caller));
    }

    [Fact]
    public async Task The_server_has_one_table_of_callers_for_all_calls()
    {
        await using var host = await TestHost.CreateAsync(database);
        var limit = host.Get<WebhookRateLimit>();
        Assert.Same(limit, host.Get<WebhookRateLimit>());

        // The endpoint is made anew for every call, out of the services the plugin registers.
        foreach (var address in new[] { "203.0.113.9", "203.0.113.9", "198.51.100.7" })
        {
            var http = new DefaultHttpContext { RequestServices = host.Services };
            http.Connection.RemoteIpAddress = IPAddress.Parse(address);
            var endpoint = ActivatorUtilities.CreateInstance<ExchangePayWebhookController>(host.Services);
            endpoint.ControllerContext = new ControllerContext { HttpContext = http, RouteData = new RouteData() };
            Assert.Equal(404, Assert.IsType<StatusCodeResult>(await endpoint.ReceiveAt("no-such-account", "no-such-token")).StatusCode);
        }

        Assert.Equal(2, limit.Callers);
    }

    [Fact]
    public async Task Behind_a_real_server_a_caller_over_its_limit_is_told_to_wait_before_anything_else()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        var time = new Ticking();
        await using var served = await Served.StartAsync(host, time);
        var call = Signed(hook.Secret, DepositCall);
        var body = Encoding.UTF8.GetBytes(call.Body);
        string[] genuine = [.. call.Headers.Select(h => h.Key + ": " + h.Value), "Content-Length: " + body.Length];

        for (var i = 0; i < 100; i++)
            Assert.Equal(404, await served.SendAsync(Served.Head("no-such-account", hook.Token, "Content-Length: 0")));

        // Over the limit: answered at once, though a body is announced and never sent, and whatever the address.
        Assert.Equal(429, await served.SendAsync(Served.Head("no-such-account", hook.Token, "Content-Length: 1000")));
        Assert.Equal(429, await served.SendAsync(Served.Head(hook.Id, hook.Token, genuine), stream => stream.WriteAsync(body).AsTask()));
        // The answer is the status and nothing with it, also for a caller who asks for a page.
        Assert.Equal("HTTP/1.1 429 Too Many Requests\r\nContent-Length: 0\r\nConnection: close\r\nServer: Kestrel\r\n\r\n",
            await served.AnswerAsync(hook.Id, hook.Token, "Accept: text/html,application/xhtml+xml", "Content-Length: 0"));
        Assert.Equal(0, served.BodyBytesRead);
        Assert.Equal(0, await host.WatchAsync());

        // Once the count has gone down the exchange's call is taken again.
        time.Pass(200);
        Assert.Equal(200, await served.SendAsync(Served.Head(hook.Id, hook.Token, genuine), stream => stream.WriteAsync(body).AsTask()));
        Assert.Equal(1, await host.WatchAsync());
        Assert.Empty(served.Failures);
        Assert.DoesNotContain(served.Logged, line => line.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_endpoint_survives_a_body_that_is_not_text()
    {
        await using var host = await TestHost.CreateAsync(database);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        var body = new byte[4096];
        new Random(7).NextBytes(body);

        var unsigned = await Controller(host, body).ReceiveAt(hook.Id, hook.Token);
        var empty = await Controller(host, []).ReceiveAt(hook.Id, hook.Token);

        Assert.Equal(401, Assert.IsType<StatusCodeResult>(unsigned).StatusCode);
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(empty).StatusCode);
        Assert.Equal(0, await host.WatchAsync());
        Assert.Empty(await host.AllDepositsAsync());
        Assert.Empty(host.Logs.Of<WebhookService>());
    }

    [Fact]
    public void The_endpoint_is_open_to_the_exchange_and_bounded()
    {
        var type = typeof(ExchangePayWebhookController);
        var action = type.GetMethod(nameof(ExchangePayWebhookController.Receive))!;

        // An exchange signs in nowhere and sends no anti-forgery token; the address is its only pass.
        Assert.NotNull(type.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.NotNull(action.GetCustomAttribute<IgnoreAntiforgeryTokenAttribute>());
        var route = Assert.Single(action.GetCustomAttributes<HttpPostAttribute>());
        Assert.Equal("plugins/exchangepay/webhook/{accountId}/{token}", route.Template);
        Assert.Empty(action.GetCustomAttributes<HttpGetAttribute>());
        // Nothing for the framework to bind: binding would read the body of a caller who says it sends a form.
        Assert.Empty(action.GetParameters());
        // The server stops reading a larger body by itself.
        var limit = action.GetCustomAttribute<RequestSizeLimitAttribute>();
        Assert.NotNull(limit);
        var bytes = (long)typeof(RequestSizeLimitAttribute).GetField("_bytes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(limit)!;
        Assert.Equal(WebhookService.MaxBodyBytes, bytes);
    }

    // ---- The address is a secret --------------------------------------------------------------------

    private const BindingFlags AnyMember = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    [Fact]
    public void The_token_of_an_address_is_read_made_and_shown_in_the_places_named_here_and_nowhere_else()
    {
        static MethodInfo Of<T>(string name) => typeof(T).GetMethod(name, AnyMember)!;
        var saved = typeof(AccountData).GetProperty(nameof(AccountData.WebhookToken))!;

        // The saved token is read in the account service alone: for the check of a call's address, and to
        // see whether an account has an address at all.
        Assert.Equal(
            ["AccountService.FindWebhookTokenAsync", "AccountService.GetWebhookTokenAsync", "AccountService.ToView", "AccountService.UpdateAsync"],
            Compiled.MethodsUsing(saved.GetMethod!));
        Assert.Equal(["WebhookService.CheckAddressAsync"], Compiled.MethodsUsing(Of<AccountService>(nameof(AccountService.FindWebhookTokenAsync))));
        // Nothing in the plugin has the saved token read back to it.
        Assert.Empty(Compiled.MethodsUsing(Of<AccountService>(nameof(AccountService.GetWebhookTokenAsync))));

        // A token is made when an account is saved and when its owner asks for a new address. Only then is
        // it handed on, to the one action that asked.
        Assert.Equal(
            ["AccountService.AddAsync", "AccountService.RegenerateWebhookTokenAsync", "AccountService.UpdateAsync"],
            Compiled.MethodsUsing(saved.SetMethod!));
        Assert.Equal(["UIExchangePayAccountsController.NewWebhookToken"],
            Compiled.MethodsUsing(Of<AccountService>(nameof(AccountService.RegenerateWebhookTokenAsync))));

        // That action puts the whole address together, and the page of the account prints it.
        var address = typeof(WebhookAddressViewModel);
        var made = Assert.Single(address.GetConstructors());
        Assert.Equal(["UIExchangePayAccountsController.NewWebhookToken"], Compiled.MethodsUsing(made));
        Assert.Equal(["Views_ExchangePay_EditAccount.ExecuteAsync"],
            Compiled.MethodsUsing(address.GetProperty(nameof(WebhookAddressViewModel.Address))!.GetMethod!)
                .Where(method => !method.StartsWith(nameof(WebhookAddressViewModel) + ".", StringComparison.Ordinal)).ToArray());
        var onThePage = typeof(AccountFormViewModel).GetProperty(nameof(AccountFormViewModel.NewWebhookAddress))!;
        Assert.Equal(["UIExchangePayAccountsController.NewWebhookToken"], Compiled.MethodsUsing(onThePage.SetMethod!));
        Assert.Equal(["Views_ExchangePay_EditAccount.ExecuteAsync"], Compiled.MethodsUsing(onThePage.GetMethod!));
        // No other code so much as holds the text of the address.
        Assert.Equal(["UIExchangePayAccountsController"], Compiled.HoldersOf("exchangepay/webhook"));

        // The action is one of the store's pages: for the people who may change the store, never by a link.
        var action = Of<UIExchangePayAccountsController>(nameof(UIExchangePayAccountsController.NewWebhookToken));
        Assert.Equal("accounts/{accountId}/webhook-token", Assert.Single(action.GetCustomAttributes<HttpPostAttribute>()).Template);
        Assert.Empty(action.GetCustomAttributes<HttpGetAttribute>());
        Assert.DoesNotContain(action.GetCustomAttributes(inherit: false).Concat(typeof(UIExchangePayAccountsController).GetCustomAttributes(inherit: false)),
            a => a is AuthorizeAttribute or AllowAnonymousAttribute or IgnoreAntiforgeryTokenAttribute or RouteAttribute);
        Assert.Equal(typeof(ExchangePayStoreController), typeof(UIExchangePayAccountsController).BaseType);
        var authorize = Assert.Single(typeof(ExchangePayStoreController).GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal(Policies.CanModifyStoreSettings, authorize.Policy);
        Assert.Equal(BTCPayServer.Abstractions.Constants.AuthenticationSchemes.Cookie, authorize.AuthenticationSchemes);
        Assert.NotNull(typeof(ExchangePayStoreController).GetCustomAttribute<AutoValidateAntiforgeryTokenAttribute>());
    }

    /// <summary>Every call a type makes to a log, the console or a trace, with the method it is made in.</summary>
    private static string[] WritesOf(Type type) =>
    [
        .. Compiled.UsedBy(type)
            .Where(use => (use.Used as Type ?? use.Used.DeclaringType) is { } owner &&
                          (owner.Namespace?.StartsWith("Microsoft.Extensions.Logging", StringComparison.Ordinal) == true ||
                           owner == typeof(Console) || owner == typeof(System.Diagnostics.Debug) || owner == typeof(System.Diagnostics.Trace)))
            .Select(use => use.Method + ": " + (use.Used as Type ?? use.Used.DeclaringType)!.Name + "." + use.Used.Name).Distinct().Order(StringComparer.Ordinal)
    ];

    [Fact]
    public void Nothing_that_serves_a_call_writes_about_it_or_looks_at_its_address()
    {
        // The endpoint, the count of callers, what is known about a call and the pages of the accounts write
        // nothing at all. The service writes one warning, without the token (a test above reads it).
        foreach (var type in new[] { typeof(ExchangePayWebhookController), typeof(WebhookRateLimit), typeof(WebhookCall), typeof(UIExchangePayAccountsController) })
            Assert.Empty(WritesOf(type));
        Assert.Equal(["Handle: LoggerExtensions.LogWarning"], WritesOf(typeof(WebhookService)));

        // All the endpoint takes from the server about a call: who calls, the two parts of the address the
        // route cut out, the method, the headers and the body. Not the path, the address as a whole or the query.
        Assert.Equal(
            [
                "BadHttpRequestException.get_StatusCode", "ConnectionInfo.get_RemoteIpAddress",
                "ContentResult..ctor", "ContentResult.set_Content", "ContentResult.set_ContentType", "ContentResult.set_StatusCode",
                "Controller..ctor", "ControllerBase.StatusCode", "ControllerBase.get_HttpContext", "ControllerBase.get_Request", "ControllerBase.get_RouteData",
                "HttpContext.get_Connection", "HttpContext.get_RequestAborted",
                "HttpRequest.get_Body", "HttpRequest.get_ContentLength", "HttpRequest.get_Headers", "HttpRequest.get_Method",
                "RouteData.get_Values", "RouteValueDictionary.get_Item"
            ],
            Compiled.UsedBy(typeof(ExchangePayWebhookController))
                .Where(use => use.Used.DeclaringType?.Namespace?.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) == true)
                .Select(use => use.Used.DeclaringType!.Name + "." + use.Used.Name).Distinct().Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Behind_a_real_server_no_call_leaves_its_address_in_what_BTCPay_Server_keeps_of_its_log()
    {
        var work = new Work(database);
        await using var host = await TestHost.CreateAsync(database, configure: work.Watch);
        var hook = await HookAsync(host);
        await host.ReserveAsync(Store, "inv-1");
        await using var served = await Served.StartAsync(host, new Ticking());
        var call = Signed(hook.Secret, DepositCall);
        var body = Encoding.UTF8.GetBytes(call.Body);
        string[] genuine = [.. call.Headers.Select(h => h.Key + ": " + h.Value), "Content-Length: " + body.Length];
        Task<int> Genuine() => served.SendAsync(Served.Head(hook.Id, hook.Token, genuine), stream => stream.WriteAsync(body).AsTask());

        // Every way a call can end: taken, not signed, too large, for nobody, failing, told to wait.
        Assert.Equal(200, await Genuine());
        Assert.Equal(401, await served.SendAsync(Served.Head(hook.Id, hook.Token, "Content-Length: 0")));
        Assert.Equal(413, await served.SendAsync(Served.Head(hook.Id, hook.Token, "Content-Length: 70000")));
        Assert.Equal(404, await served.SendAsync(Served.Head(hook.Id, "guessed-token-66bb", "Content-Length: 0")));
        Assert.Equal(404, await served.SendAsync(Served.Head("unknown-account-77cc", hook.Token, "Content-Length: 0")));
        work.DatabaseAway = true;
        Assert.Equal(500, await Genuine());
        work.DatabaseAway = false;
        Assert.Single(served.Failures);
        var status = 0;
        for (var i = 0; i < 100 && status != 429; i++)
            status = await Genuine();
        Assert.Equal(429, status);
        Assert.True(await host.WatchAsync() > 0);

        // BTCPay Server keeps of the framework's own lines the errors only, and everything of everybody else.
        var kept = served.Logged
            .Where(line => line.Level >= LogLevel.Error || !line.Category.StartsWith("Microsoft", StringComparison.Ordinal))
            .Select(line => line.Text).Append(host.Logs.Everything).ToList();
        // The call that failed is among it.
        Assert.Contains(served.Logged, line => line.Level >= LogLevel.Error && line.Text.Contains("The database is away."));
        Assert.All(kept, text =>
        {
            Assert.DoesNotContain(hook.Token, text);
            Assert.DoesNotContain("guessed-token-66bb", text);
            Assert.DoesNotContain("exchangepay/webhook", text);
            Assert.DoesNotContain("unknown-account-77cc", text);
        });
        // The framework itself does write the address of every call, in lines below an error. Those are the
        // ones BTCPay Server leaves out, so this is not the plugin's to prevent, only to know.
        Assert.Contains(served.Logged, line => line.Level < LogLevel.Error && line.Text.Contains(hook.Token));
    }

    /// <summary>Headers that can't be read, standing in for a request the exchange's own check chokes on.</summary>
    private sealed class BrokenHeaders(string message) : IReadOnlyDictionary<string, string>
    {
        public string this[string key] => throw new InvalidOperationException(message);
        public IEnumerable<string> Keys => throw new InvalidOperationException(message);
        public IEnumerable<string> Values => throw new InvalidOperationException(message);
        public int Count => throw new InvalidOperationException(message);
        public bool ContainsKey(string key) => throw new InvalidOperationException(message);
        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => throw new InvalidOperationException(message);
        public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value) => throw new InvalidOperationException(message);
        IEnumerator IEnumerable.GetEnumerator() => throw new InvalidOperationException(message);
    }
}

/// <summary>The two steps of a call taken together, the way the endpoint takes them.</summary>
file static class WebhookCalls
{
    /// <summary>A call whose headers and body are already in hand: the address is checked, then the rest.</summary>
    public static async Task<WebhookAnswer> HandleAsync(this WebhookService webhooks, string accountId, string token, WebhookRequest request) =>
        await webhooks.CheckAddressAsync(accountId, token) is { } call ? webhooks.Handle(call, request) : WebhookAnswer.NotFound;

    /// <summary>The endpoint called at an address, which it takes from the route.</summary>
    public static Task<IActionResult> ReceiveAt(this ExchangePayWebhookController endpoint, string accountId, string token)
    {
        endpoint.RouteData.Values["accountId"] = accountId;
        endpoint.RouteData.Values["token"] = token;
        return endpoint.Receive();
    }
}

/// <summary>
/// What the compiled plugin refers to, method by method: every member a method calls, reads or names and
/// every text it holds. The pages are compiled into the same assembly, so they are covered too.
/// </summary>
file static class Compiled
{
    private static readonly OpCode[] OneByte = new OpCode[256];
    private static readonly OpCode[] TwoBytes = new OpCode[256];
    private static readonly Lazy<IReadOnlyList<(MethodBase In, object Used)>> Plugin = new(() => [.. Read(typeof(WebhookService).Assembly)]);

    static Compiled()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var code = (OpCode)field.GetValue(null)!;
            (code.Size == 1 ? OneByte : TwoBytes)[(byte)code.Value] = code;
        }
    }

    /// <summary>The types whose code refers to the member, each named by the type written in the source.</summary>
    public static string[] UsersOf(MemberInfo member) =>
        [.. Plugin.Value.Where(use => use.Used is MemberInfo used && Same(used, member)).Select(use => Written(use.In).Type.Name).Distinct().Order()];

    /// <summary>The methods, as written in the source, whose code refers to the member.</summary>
    public static string[] MethodsUsing(MemberInfo member) =>
        [.. Plugin.Value.Where(use => use.Used is MemberInfo used && Same(used, member)).Select(use => Name(use.In)).Distinct().Order()];

    /// <summary>The types whose code holds a text with this in it.</summary>
    public static string[] HoldersOf(string text) =>
        [.. Plugin.Value.Where(use => use.Used is string held && held.Contains(text, StringComparison.OrdinalIgnoreCase))
            .Select(use => Written(use.In).Type.Name).Distinct().Order()];

    /// <summary>Every member the methods of a type refer to, each with the method it is in, as written in the source.</summary>
    public static IEnumerable<(string Method, MemberInfo Used)> UsedBy(Type type) =>
        Plugin.Value.Where(use => use.Used is MemberInfo && Written(use.In).Type == type).Select(use => (Written(use.In).Method, (MemberInfo)use.Used));

    private static string Name(MethodBase method) => Written(method) is var (type, name) ? type.Name + "." + name : "";

    private static bool Same(MemberInfo one, MemberInfo other) =>
        one.Module == other.Module && one.MetadataToken == other.MetadataToken;

    /// <summary>
    /// The type and method a piece of compiled code was written in: the compiler moves the body of an
    /// asynchronous method and of a lambda into types and methods of its own, named after where they came from.
    /// </summary>
    private static (Type Type, string Method) Written(MethodBase method)
    {
        var name = method.Name;
        var type = method.DeclaringType!;
        while (type.DeclaringType is { } outer)
        {
            if (Origin(type.Name) is { } fromType)
                name = fromType;
            type = outer;
        }
        return (type, Origin(method.Name) ?? name);
    }

    private static string? Origin(string compilerName)
    {
        var start = 0;
        while (start < compilerName.Length && compilerName[start] == '<')
            start++;
        var end = compilerName.IndexOf('>');
        return start > 0 && end > start ? compilerName[start..end] : null;
    }

    private static IEnumerable<(MethodBase, object)> Read(Assembly assembly)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var type in assembly.GetTypes())
            foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
                foreach (var used in Read(method))
                    yield return (method, used);
    }

    private static IEnumerable<object> Read(MethodBase method)
    {
        if (method.GetMethodBody()?.GetILAsByteArray() is not { } code)
            yield break;
        var typeArguments = method.DeclaringType is { IsGenericType: true } generic ? generic.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        for (var at = 0; at < code.Length;)
        {
            var instruction = code[at] == 0xFE ? TwoBytes[code[at + 1]] : OneByte[code[at]];
            at += instruction.Size;
            switch (instruction.OperandType)
            {
                case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok or OperandType.InlineType:
                    yield return method.Module.ResolveMember(BitConverter.ToInt32(code, at), typeArguments, methodArguments)!;
                    at += 4;
                    break;
                case OperandType.InlineString:
                    yield return method.Module.ResolveString(BitConverter.ToInt32(code, at));
                    at += 4;
                    break;
                case OperandType.InlineSwitch:
                    at += 4 + 4 * BitConverter.ToInt32(code, at);
                    break;
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    at += 1;
                    break;
                case OperandType.InlineVar:
                    at += 2;
                    break;
                case OperandType.InlineI8 or OperandType.InlineR:
                    at += 8;
                    break;
                default:
                    at += 4;
                    break;
            }
        }
    }
}
