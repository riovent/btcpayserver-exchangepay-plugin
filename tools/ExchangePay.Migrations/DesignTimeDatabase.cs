using BTCPayServer.Plugins.ExchangePay.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace ExchangePay.Migrations;

/// <summary>
/// How the Entity Framework Core tools get the plugin's context. Without the environment variable it is
/// the context the tools would make themselves. With it, the context is pointed at the database the
/// variable names. <c>scripts/migrations.sh update</c> hands the connection string over this way and not
/// with the tools' own <c>--connection</c>: a command's arguments show in the process list to everybody
/// on the machine, password included, and a process's environment only to its own user.
/// </summary>
public sealed class DesignTimeDatabase : IDesignTimeDbContextFactory<ExchangePayDbContext>
{
    /// <summary>The environment variable that holds the connection string. The script has the same name.</summary>
    public const string Variable = "EXCHANGEPAY_MIGRATIONS_DATABASE";

    public ExchangePayDbContext CreateDbContext(string[] args)
    {
        var context = new ExchangePayDbContext();
        var connection = Environment.GetEnvironmentVariable(Variable);
        if (!string.IsNullOrWhiteSpace(connection))
        {
            context.Database.SetConnectionString(connection);
        }
        return context;
    }
}
