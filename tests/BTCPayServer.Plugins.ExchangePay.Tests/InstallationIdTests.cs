using System.Text;
using BTCPayServer.Plugins.ExchangePay.Data;
using BTCPayServer.Plugins.ExchangePay.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.ExchangePay.Tests;

public sealed class InstallationIdTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string Table = $"\"{ExchangePayConstants.DatabaseSchema}\".\"PluginState\"";

    [Fact]
    public async Task The_first_question_makes_the_id_and_every_later_one_reads_it()
    {
        await database.ResetAsync();
        Assert.Equal(0L, await database.ScalarAsync<long>($"SELECT count(*) FROM {Table}"));

        var id = await InstallationId.GetOrCreateAsync(database.Factory, TestContext.Current.CancellationToken);

        // 128 bits as 26 characters an exchange accepts in a client id: lower-case letters and 2 to 7.
        Assert.Equal(26, id.Length);
        Assert.Matches("^[a-z2-7]{26}$", id);
        Assert.True(InstallationId.IsValid(id));
        Assert.Equal(id, await InstallationId.GetOrCreateAsync(database.Factory, TestContext.Current.CancellationToken));
        Assert.Equal(id, await database.ScalarAsync<string>($"SELECT \"Value\" FROM {Table} WHERE \"Key\" = 'installation-id'"));
        Assert.Equal(1L, await database.ScalarAsync<long>($"SELECT count(*) FROM {Table}"));
    }

    [Fact]
    public async Task Processes_that_ask_for_the_first_time_at_once_all_get_the_same_id()
    {
        await database.ResetAsync();

        var ids = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => InstallationId.GetOrCreateAsync(database.Factory, TestContext.Current.CancellationToken))));

        Assert.Single(ids.Distinct());
        Assert.Equal(1L, await database.ScalarAsync<long>($"SELECT count(*) FROM {Table}"));
    }

    [Fact]
    public async Task The_id_stays_when_the_callers_own_transaction_is_rolled_back()
    {
        await database.ResetAsync();
        string id;
        await using (var db = database.CreateContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            id = await InstallationId.GetOrCreateAsync(database.Factory, TestContext.Current.CancellationToken);
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(id, await InstallationId.GetOrCreateAsync(database.Factory, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Two_installations_get_two_ids()
    {
        // An emptied table stands for the database of another server.
        await database.ResetAsync();
        var one = await InstallationId.GetOrCreateAsync(database.Factory, TestContext.Current.CancellationToken);
        await database.ResetAsync();
        var other = await InstallationId.GetOrCreateAsync(database.Factory, TestContext.Current.CancellationToken);

        Assert.NotEqual(one, other);
        // The first eight characters go into every client id, so they have to differ as well.
        Assert.NotEqual(one[..8], other[..8]);
    }

    [Fact]
    public async Task A_value_that_is_no_id_is_not_handed_out()
    {
        await database.ResetAsync();
        await database.ExecuteAsync($"INSERT INTO {Table} (\"Key\", \"Value\") VALUES ('installation-id', 'Typed by hand!')");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => InstallationId.GetOrCreateAsync(database.Factory, TestContext.Current.CancellationToken));
        Assert.Contains("installation-id", error.Message);
        // It is not replaced either: a second id would make this server look like two.
        Assert.Equal("Typed by hand!", await database.ScalarAsync<string>($"SELECT \"Value\" FROM {Table}"));
    }

    [Theory]
    // The test vectors of RFC 4648, in lower case and without padding.
    [InlineData("", "")]
    [InlineData("f", "my")]
    [InlineData("fo", "mzxq")]
    [InlineData("foo", "mzxw6")]
    [InlineData("foob", "mzxw6yq")]
    [InlineData("fooba", "mzxw6ytb")]
    [InlineData("foobar", "mzxw6ytboi")]
    public void Base32_is_written_as_the_standard_says(string text, string expected)
    {
        Assert.Equal(expected, InstallationId.ToBase32(Encoding.ASCII.GetBytes(text)));
    }

    [Fact]
    public void Sixteen_bytes_keep_every_bit()
    {
        var ones = Enumerable.Repeat((byte)0xff, 16).ToArray();
        // 25 characters of five set bits, and a last one that carries the three bits that are left.
        Assert.Equal(new string('7', 25) + "4", InstallationId.ToBase32(ones));
        Assert.Equal(new string('a', 26), InstallationId.ToBase32(new byte[16]));
        Assert.False(InstallationId.IsValid(new string('a', 25)));
        Assert.False(InstallationId.IsValid(new string('A', 26)));
        Assert.False(InstallationId.IsValid(new string('1', 26)));
    }
}
