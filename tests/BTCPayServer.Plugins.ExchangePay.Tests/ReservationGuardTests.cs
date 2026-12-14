using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Services;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using ExchangePay.Core.Reservations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

/// <summary>
/// Two payers must never be given the same exchange account for payments that could be taken for each other.
/// The reservation service sees to that under locks; these tests are about the database, which refuses on
/// its own every active claim that overlaps another one, also when the two are not the same claim, and about
/// what the service does when the database refuses its claim. <see cref="ReservationsAtOnceTests{TDatabase}"/>
/// fires many payers at the service at once.
/// </summary>
public sealed class ReservationGuardTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Schema = ExchangePayConstants.DatabaseSchema;

    private static void AssertNoOverlap(IReadOnlyList<ReservationData> rows)
    {
        var active = rows.Where(r => r.Active).ToArray();
        for (var i = 0; i < active.Length; i++)
        {
            for (var j = i + 1; j < active.Length; j++)
            {
                Assert.False(active[i].ToClaim().Overlaps(active[j].ToClaim()),
                    $"Invoices {active[i].InvoiceId} and {active[j].InvoiceId} both hold {active[i].LockKey} / {active[j].LockKey}");
            }
        }
    }

    // ---- The database itself ------------------------------------------------------------------------

    private static ReservationData Row(ReservationData like, string id, string? claimNetwork, decimal? claimAmount,
        bool active = true, string? asset = null)
    {
        var claim = new Claim { AccountKey = like.AccountKey, Asset = asset ?? like.Asset, NetworkId = claimNetwork, Amount = claimAmount };
        return new ReservationData
        {
            Id = id,
            StoreId = like.StoreId,
            InvoiceId = "invoice-of-" + id,
            PaymentMethodId = like.PaymentMethodId,
            AccountId = like.AccountId,
            AccountKey = like.AccountKey,
            Asset = claim.Asset,
            NetworkId = claimNetwork ?? like.NetworkId,
            Chain = like.Chain,
            Address = like.Address,
            Mode = claimAmount is null ? MatchMode.ReservedAddress : MatchMode.ExactAmount,
            Scope = claimNetwork is null ? LockScope.Asset : LockScope.Network,
            ClaimNetworkId = claimNetwork,
            ClaimAmount = claimAmount,
            ExpectedAmount = claimAmount,
            BucketKey = claim.BucketKey,
            LockKey = claim.LockKey,
            Active = active,
            ReleasedAt = active ? null : like.CreatedAt,
            From = like.From,
            ReleaseAt = like.ReleaseAt,
            LateUntil = like.LateUntil,
            CreatedAt = like.CreatedAt
        };
    }

    /// <summary>A released reservation to copy the account and the times from.</summary>
    private static async Task<ReservationData> TemplateAsync(TestHost host)
    {
        await host.AddAccountAsync("store-a");
        var template = await host.ReserveAsync("store-a", "inv-template");
        await host.Reservations.ReleaseAsync(template.Id);
        return template;
    }

    private async Task<string?> InsertAsync(ReservationData row)
    {
        await using var db = database.CreateContext();
        db.Reservations.Add(row);
        try
        {
            await db.SaveChangesAsync();
            return null;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException postgres)
        {
            return postgres.SqlState;
        }
    }

    public static TheoryData<string?, string?, string?, string?> OverlappingClaims() => new()
    {
        // held network, held amount, second network, second amount
        { null, null, "tron", null },
        { null, null, null, "10" },
        { null, null, "tron", "10" },
        { "tron", null, null, null },
        { "tron", null, null, "10" },
        { "tron", null, "tron", "10" },
        { null, "10", null, null },
        { null, "10", "tron", null },
        { null, "10", "tron", "10.00" },
        { "tron", "10", "tron", null },
        { "tron", "10", null, "10.0" },
        { "tron", "10", null, null }
    };

    [Theory]
    [MemberData(nameof(OverlappingClaims))]
    public async Task The_database_refuses_an_active_claim_that_overlaps_another_without_being_the_same(
        string? heldNetwork, string? heldAmount, string? secondNetwork, string? secondAmount)
    {
        await using var host = await TestHost.CreateAsync(database);
        var template = await TemplateAsync(host);
        var held = Row(template, "held", heldNetwork, heldAmount is null ? null : decimal.Parse(heldAmount));
        var second = Row(template, "second", secondNetwork, secondAmount is null ? null : decimal.Parse(secondAmount));
        Assert.True(held.ToClaim().Overlaps(second.ToClaim()));
        Assert.NotEqual(held.LockKey, second.LockKey);
        Assert.Null(await InsertAsync(held));

        Assert.Equal(PostgresErrorCodes.ExclusionViolation, await InsertAsync(second));

        // Once the first claim is given back the second is welcome, and then the first cannot come back.
        await using var db = database.CreateContext();
        await db.Reservations.Where(r => r.Id == "held").ExecuteUpdateAsync(s => s.SetProperty(r => r.Active, false));
        Assert.Null(await InsertAsync(second));
        var back = await Assert.ThrowsAnyAsync<Exception>(() =>
            db.Reservations.Where(r => r.Id == "held").ExecuteUpdateAsync(s => s.SetProperty(r => r.Active, true)));
        var postgres = back as PostgresException ?? Assert.IsType<PostgresException>(back.InnerException);
        Assert.Equal(PostgresErrorCodes.ExclusionViolation, postgres.SqlState);
    }

    [Fact]
    public async Task The_database_accepts_active_claims_that_cannot_be_taken_for_each_other()
    {
        await using var host = await TestHost.CreateAsync(database);
        var template = await TemplateAsync(host);

        // One invoice per network, one invoice per amount, and another asset of the same account.
        Assert.Null(await InsertAsync(Row(template, "tron", "tron", null)));
        Assert.Null(await InsertAsync(Row(template, "ethereum", "ethereum", null)));
        Assert.Null(await InsertAsync(Row(template, "bsc-10", "bsc", 10m)));
        Assert.Null(await InsertAsync(Row(template, "bsc-10.01", "bsc", 10.01m)));
        Assert.Null(await InsertAsync(Row(template, "usdc", null, null, asset: "USDC")));
        // History: released reservations may overlap anything.
        Assert.Null(await InsertAsync(Row(template, "old-1", null, null, active: false)));
        Assert.Null(await InsertAsync(Row(template, "old-2", "tron", 10m, active: false)));

        AssertNoOverlap(await host.AllReservationsAsync());
        Assert.Equal(5, (await host.AllReservationsAsync()).Count(r => r.Active));
    }

    [Fact]
    public async Task The_same_amount_written_with_other_digits_is_the_same_claim()
    {
        await using var host = await TestHost.CreateAsync(database);
        var template = await TemplateAsync(host);
        Assert.Null(await InsertAsync(Row(template, "held", null, 10.5m)));

        var again = Row(template, "again", null, 10.50m);
        Assert.Equal(Row(template, "x", null, 10.5m).LockKey, again.LockKey);
        var refused = await InsertAsync(again);
        Assert.Contains(refused, new[] { PostgresErrorCodes.UniqueViolation, PostgresErrorCodes.ExclusionViolation });
    }

    // ---- A claim that appears between the look and the insert ---------------------------------------

    /// <summary>Waits until a connection to the test database stands still behind another one's open transaction.</summary>
    private async Task WaitUntilBlockedAsync()
    {
        for (var i = 0; i < 600; i++)
        {
            var waiting = await database.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND wait_event = 'transactionid'");
            if (waiting > 0)
                return;
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        Assert.Fail("The reservation was not held up by the claim that was being written: the database let it through.");
    }

    /// <summary>A claim somebody is writing: inserted in a transaction that stays open until the test ends it.</summary>
    private sealed class OpenClaim(Task writer, TaskCompletionSource<bool> end) : IAsyncDisposable
    {
        /// <summary>A test that fails half-way must not leave the transaction open: it would hold up the next test.</summary>
        public async ValueTask DisposeAsync()
        {
            end.TrySetResult(false);
            try
            {
                await writer;
            }
            catch (Exception)
            {
                // Whatever went wrong while writing was reported where the test awaited it.
            }
        }

        public Task CommitAsync()
        {
            end.TrySetResult(true);
            return writer;
        }

        public Task WithdrawAsync()
        {
            end.TrySetResult(false);
            return writer;
        }
    }

    /// <summary>
    /// Writes a claim the way a process would that takes none of the plugin's locks, and leaves it uncommitted:
    /// a reservation that looks at the claims now cannot see it.
    /// </summary>
    private async Task<OpenClaim> WriteWithoutCommittingAsync(ReservationData row)
    {
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(async () =>
        {
            await using var db = database.CreateContext();
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                db.Reservations.Add(row);
                await db.SaveChangesAsync();
                written.TrySetResult();
                if (await end.Task)
                    await transaction.CommitAsync();
                else
                    await transaction.RollbackAsync();
            });
        });
        await await Task.WhenAny(written.Task, writer);
        return new OpenClaim(writer, end);
    }

    [Theory]
    [InlineData("tron", null)]
    [InlineData(null, "10")]
    [InlineData(null, null)]
    public async Task A_claim_written_while_we_look_is_refused_by_the_database_and_the_payer_gets_another_account(
        string? rogueNetwork, string? rogueAmount)
    {
        await using var host = await TestHost.CreateAsync(database);
        var first = await host.AddAccountAsync("store-a");
        var second = await host.AddAccountAsync("store-a");
        Assert.True(first.View.Priority < second.View.Priority);
        var template = await host.ReserveAsync("store-a", "inv-template");
        Assert.Equal(first.View.Id, template.AccountId);
        await host.Reservations.ReleaseAsync(template.Id);

        // Someone claims the first account and has not committed yet.
        await using var rogue = await WriteWithoutCommittingAsync(Row(template, "rogue", rogueNetwork, rogueAmount is null ? null : decimal.Parse(rogueAmount)));

        var reserving = Task.Run(() => host.Reservations.ReserveAsync(host.Request("store-a", "inv-1")));
        await WaitUntilBlockedAsync();
        await rogue.CommitAsync();
        var result = await reserving;

        Assert.Equal(ReserveOutcome.Reserved, result.Outcome);
        Assert.Equal(second.View.Id, result.Reservation!.AccountId);
        var rows = await host.AllReservationsAsync();
        AssertNoOverlap(rows);
        Assert.Equal(new[] { "inv-1", "invoice-of-rogue" }, rows.Where(r => r.Active).Select(r => r.InvoiceId).Order());
    }

    [Fact]
    public async Task A_claim_written_while_we_look_on_the_only_account_leaves_the_payer_with_the_busy_answer()
    {
        await using var host = await TestHost.CreateAsync(database);
        await host.AddAccountAsync("store-a");
        var template = await host.ReserveAsync("store-a", "inv-template");
        await host.Reservations.ReleaseAsync(template.Id);

        await using var rogue = await WriteWithoutCommittingAsync(Row(template, "rogue", "tron", null));

        var reserving = Task.Run(() => host.Reservations.ReserveAsync(host.Request("store-a", "inv-1")));
        await WaitUntilBlockedAsync();
        await rogue.CommitAsync();
        var result = await reserving;

        Assert.Equal(ReserveOutcome.Busy, result.Outcome);
        Assert.Null(result.Reservation);
        Assert.Equal("invoice-of-rogue", Assert.Single(await host.AllReservationsAsync(), r => r.Active).InvoiceId);
    }

    [Fact]
    public async Task A_claim_that_is_being_written_and_then_withdrawn_does_not_cost_the_payer_the_account()
    {
        await using var host = await TestHost.CreateAsync(database);
        var only = await host.AddAccountAsync("store-a");
        var template = await host.ReserveAsync("store-a", "inv-template");
        await host.Reservations.ReleaseAsync(template.Id);

        await using var rogue = await WriteWithoutCommittingAsync(Row(template, "rogue", "tron", null));

        var reserving = Task.Run(() => host.Reservations.ReserveAsync(host.Request("store-a", "inv-1")));
        await WaitUntilBlockedAsync();
        await rogue.WithdrawAsync();
        var result = await reserving;

        Assert.Equal(ReserveOutcome.Reserved, result.Outcome);
        Assert.Equal(only.View.Id, result.Reservation!.AccountId);
        Assert.Equal("inv-1", Assert.Single(await host.AllReservationsAsync(), r => r.Active).InvoiceId);
    }

    [Fact]
    public async Task The_constraint_is_part_of_the_schema_the_migrations_create()
    {
        var definition = await database.ScalarAsync<string>(
            "SELECT pg_get_constraintdef(c.oid) FROM pg_constraint c JOIN pg_class t ON t.oid = c.conrelid " +
            $"JOIN pg_namespace n ON n.oid = t.relnamespace WHERE n.nspname = '{Schema}' AND t.relname = 'Reservations' " +
            $"AND c.contype = 'x' AND c.conname = '{ExchangePayDbContext.ClaimExclusion}'");

        Assert.StartsWith("EXCLUDE USING gist", definition);
        Assert.Contains("\"BucketKey\"", definition);
        Assert.Contains("\"ClaimNetworkId\"", definition);
        Assert.Contains("\"ClaimAmount\"", definition);
        Assert.EndsWith("WHERE (\"Active\")", definition);

        // The service tells the two refusals apart from every other database error by these names.
        var index = await database.ScalarAsync<string>(
            $"SELECT indexdef FROM pg_indexes WHERE schemaname = '{Schema}' AND tablename = 'Reservations' AND indexname = '{ExchangePayDbContext.ClaimIndex}'");
        Assert.Contains("UNIQUE", index);
        Assert.Contains("\"LockKey\"", index);
    }
}
