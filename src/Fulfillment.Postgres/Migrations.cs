using Npgsql;

namespace Fulfillment.Postgres;

/// <summary>
/// Versioned schema changes. Each migration is a numbered SQL file embedded in the assembly
/// (migrations/store.0002_order_details.sql). Applied ones are recorded in schema_migrations, so each runs
/// exactly once per schema, in order, inside the caller's transaction: a failed migration leaves nothing
/// half-applied. To change the schema, add a new file with the next number; never edit one that has shipped.
/// </summary>
public static class Migrations
{
    const string Prefix = "Fulfillment.Postgres.migrations.";

    /// <summary>The migrations in a set ("store" for a tenant's tables, "control" for tenants and keys), in order.</summary>
    public static IReadOnlyList<(int Version, string Name, string Sql)> All(string set)
    {
        var asm = typeof(Migrations).Assembly;
        return asm.GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix + set + ".", StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .Select(n =>
            {
                var file = n[(Prefix.Length + set.Length + 1)..^4];         // "0002_order_details"
                var version = int.Parse(file[..file.IndexOf('_', StringComparison.Ordinal)], System.Globalization.CultureInfo.InvariantCulture);
                using var stream = asm.GetManifestResourceStream(n)!;
                using var reader = new StreamReader(stream);
                return (version, file, reader.ReadToEnd());
            })
            .OrderBy(m => m.version)
            .ToList();
    }

    /// <summary>Applies the set's pending migrations in the connection's current schema. Returns how many ran.</summary>
    public static async Task<int> Apply(NpgsqlConnection conn, NpgsqlTransaction tx, string set, CancellationToken ct)
    {
        await PostgresStore.Exec(conn, tx, """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                version     integer     PRIMARY KEY,
                name        text        NOT NULL,
                applied_at  timestamptz NOT NULL DEFAULT now()
            )
            """, ct);
        var applied = new HashSet<int>();
        await using (var cmd = new NpgsqlCommand("SELECT version FROM schema_migrations", conn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) applied.Add(r.GetInt32(0));

        var ran = 0;
        foreach (var (version, name, sql) in All(set))
        {
            if (applied.Contains(version)) continue;
            await PostgresStore.Exec(conn, tx, sql, ct);
            await PostgresStore.Exec(conn, tx, "INSERT INTO schema_migrations (version, name) VALUES (@v, @n)", ct, ("v", version), ("n", name));
            ran++;
        }
        return ran;
    }

    /// <summary>Lowercase letters, digits and underscores: safe to put in SQL as a schema name.</summary>
    public static bool IsSafeName(string name) =>
        name.Length is >= 1 and <= 63 && (char.IsAsciiLetterLower(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_');
}
