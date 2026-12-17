using Npgsql;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// What a database holds besides PostgreSQL's own objects, read from its catalogue as one line an object:
/// schemas, columns, indexes, constraints, triggers, functions, types and sequences. Two databases hold
/// the same when their lines are the same, so a test can say "nothing is left" or "the same as before"
/// about everything at once and not only about the objects it thought of.
/// </summary>
public static class DatabaseCatalog
{
    private const string NotSystem = "NOT IN ('pg_catalog', 'information_schema', 'pg_toast')";

    /// <summary>
    /// One query a kind of object. A column's place in its table is left out: a column that is dropped
    /// and added again stands last, and nothing reads a column by its place.
    /// </summary>
    private static readonly (string Kind, string Sql)[] Queries =
    [
        ("schema",
            "SELECT nspname::text FROM pg_namespace WHERE nspname !~ '^pg_' AND nspname <> 'information_schema'"),
        ("column",
            "SELECT format('%I.%I.%I %s null=%s identity=%s collation=%s default=%s', table_schema, table_name, column_name, " +
            "udt_name, is_nullable, coalesce(identity_generation, '-'), coalesce(collation_name, '-'), coalesce(column_default, '-')) " +
            $"FROM information_schema.columns WHERE table_schema {NotSystem}"),
        ("index",
            $"SELECT format('%I.%I: %s', schemaname, indexname, indexdef) FROM pg_indexes WHERE schemaname {NotSystem}"),
        ("constraint",
            "SELECT format('%I.%I on %s: %s', n.nspname, c.conname, c.conrelid::regclass, pg_get_constraintdef(c.oid)) " +
            $"FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace WHERE n.nspname {NotSystem}"),
        ("trigger",
            "SELECT format('%I on %s: %s', t.tgname, t.tgrelid::regclass, pg_get_triggerdef(t.oid)) " +
            "FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace " +
            $"WHERE NOT t.tgisinternal AND n.nspname {NotSystem}"),
        ("function",
            "SELECT format('%I.%I(%s) %s', n.nspname, p.proname, pg_get_function_identity_arguments(p.oid), md5(p.prosrc)) " +
            $"FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname {NotSystem}"),
        ("type",
            "SELECT format('%I.%I %s', n.nspname, t.typname, t.typtype) " +
            $"FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace WHERE n.nspname {NotSystem}"),
        ("sequence",
            $"SELECT format('%I.%I %s', sequence_schema, sequence_name, data_type) FROM information_schema.sequences WHERE sequence_schema {NotSystem}")
    ];

    /// <summary>Every object of the database, a line each and in one order, so that two readings compare as lists.</summary>
    public static async Task<string[]> ReadAsync(string connectionString)
    {
        var lines = new List<string>();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var (kind, sql) in Queries)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                lines.Add(kind + " " + reader.GetString(0));
        }
        lines.Sort(StringComparer.Ordinal);
        return [.. lines];
    }
}
