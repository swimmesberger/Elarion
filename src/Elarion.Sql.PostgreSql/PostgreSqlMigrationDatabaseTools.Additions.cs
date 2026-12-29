using System.Text;
using Elarion.Migrations;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

// What a stream gave a table that is not in its script: columns (SchemaDumpOptions.AddedColumns) and checks. pg_dump writes
// both inside the table's statement, so the statements come from the catalog, spelled by the functions pg_dump itself uses.
// Everything else on a table, such as an index, is an entry of its own in the dump.
internal sealed partial class PostgreSqlMigrationDatabaseTools {
    /// <summary>The script with an entry for each column and check to add, for tables of <paramref name="others"/>.</summary>
    private async Task<string> WithAdditionsAsync(string script, SchemaDumpOptions options,
        IReadOnlySet<SchemaObject> others, CancellationToken cancellationToken) {
        var entries = ObjectsOf(script).ToHashSet();
        var (first, last) = (new StringBuilder(), new StringBuilder());
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // The script empties the search path, so every type and function in the statements carries its schema, which
        // format_type and pg_get_expr write only for what the path does not reach.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var path = new NpgsqlCommand("SELECT set_config('search_path', '', true)", connection, transaction))
            await path.ExecuteNonQueryAsync(cancellationToken);

        foreach (var column in options.AddedColumns) {
            await using var command = new NpgsqlCommand(AddedColumnSql, connection, transaction) {
                Parameters = {
                    new NpgsqlParameter<string?> { TypedValue = column.Table.Schema },
                    new NpgsqlParameter<string> { TypedValue = column.Table.Name },
                    new NpgsqlParameter<string> { TypedValue = column.Name }
                }
            };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException($"The database has no column {column}.");

            var (table, name, definition) = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
            var (identity, comment) = (reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4));
            var sequenceDefault = reader.IsDBNull(5) ? null : reader.GetString(5);
            // pg_dump writes the identity and the comment as entries of their own, unless it leaves the table out.
            var leftOut = options.ExcludedTables.Contains(column.Table);
            var statement = $"ALTER TABLE {table} ADD COLUMN {name} {definition}{(leftOut ? identity : "")}"
                            + (reader.GetBoolean(6) ? " NOT NULL;" : ";");
            if (leftOut && comment is not null) statement += $"\nCOMMENT ON COLUMN {table}.{name} IS {comment};";
            var entry = column.Table with { Name = column.Table.Name + " " + column.Name };
            first.Append(Entry("COLUMN", entry, statement));

            // The sequence is made with the tables. pg_dump sets the default itself when the column owns the sequence.
            if (sequenceDefault is not null && !entries.Contains(new SchemaObject("DEFAULT", entry)))
                last.Append(Entry("DEFAULT", entry, $"ALTER TABLE {table} ALTER COLUMN {name} SET DEFAULT {sequenceDefault};"));
        }

        foreach (var check in await ReadChecksAsync(connection, transaction, cancellationToken))
            if (others.Contains(new SchemaObject("TABLE", check.Table)) && !options.ExcludedTables.Contains(check.Table)
                                                                       && !others.Contains(check.Entry))
                first.Append(Entry(check.Entry.Kind, check.Entry.Name, check.Statement));

        // After what a column or a check may need (the extensions, schemas, types and functions, which pg_dump writes
        // first), before what may read the column (the tables, views and everything after them).
        var starts = DumpEntry().Matches(script);
        var tables = starts.First(entry => !DefinedFirst.Contains(entry.Groups["kind"].Value)).Groups["header"].Index;
        var end = starts[^1].Groups["header"].Index;
        return script[..tables] + first + script[tables..end] + last + script[end..];

        static string Entry(string kind, SchemaObjectName name, string statement) {
            return $"--\n-- Name: {name.Name}; Type: {kind}; Schema: {name.Schema ?? "-"}; Owner: -\n--\n\n{statement}\n\n\n";
        }
    }

    /// <summary>The kinds of entries of a <c>pg_dump</c> script that read no table.</summary>
    private static readonly HashSet<string> DefinedFirst = new(StringComparer.Ordinal) {
        "EXTENSION", "SCHEMA", "COMMENT", "TYPE", "SHELL TYPE", "DOMAIN", "COLLATION", "FUNCTION", "PROCEDURE",
        "AGGREGATE", "OPERATOR", "OPERATOR FAMILY", "OPERATOR CLASS", "CAST"
    };

    /// <summary>
    /// The checks <c>pg_dump</c> writes inside their table's statement, named as it names the ones it writes apart.
    /// </summary>
    private static async Task<IReadOnlyList<(SchemaObjectName Table, SchemaObject Entry, string Statement)>> ReadChecksAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken) {
        await using var command = new NpgsqlCommand(
            """
            SELECT n.nspname, c.relname, k.conname,
                   'ALTER TABLE ' || quote_ident(n.nspname) || '.' || quote_ident(c.relname)
                   || ' ADD CONSTRAINT ' || quote_ident(k.conname) || ' ' || pg_get_constraintdef(k.oid) || ';'
            FROM pg_constraint k
            JOIN pg_class c ON c.oid = k.conrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE k.contype = 'c' AND k.convalidated AND k.conislocal AND c.relkind IN ('r', 'p')
              AND n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
            ORDER BY n.nspname, c.relname, k.conname
            """, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var checks = new List<(SchemaObjectName, SchemaObject, string)>();
        while (await reader.ReadAsync(cancellationToken)) {
            var table = new SchemaObjectName(reader.GetString(0), reader.GetString(1));
            checks.Add((table, new SchemaObject("CHECK CONSTRAINT", table with { Name = table.Name + " " + reader.GetString(2) }),
                reader.GetString(3)));
        }

        return checks;
    }

    /// <summary>
    /// One column as <c>ADD COLUMN</c> takes it: the table, the column, its definition, its identity, its comment, its
    /// default when that reads a sequence, and whether it is <c>NOT NULL</c>.
    /// </summary>
    private const string AddedColumnSql =
        """
        SELECT quote_ident(n.nspname) || '.' || quote_ident(c.relname),
               quote_ident(a.attname),
               format_type(a.atttypid, a.atttypmod)
               || CASE WHEN a.attcollation <> 0 AND a.attcollation <> t.typcollation
                       THEN ' COLLATE ' || quote_ident(ln.nspname) || '.' || quote_ident(l.collname) ELSE '' END
               || CASE a.attgenerated::text
                       WHEN 's' THEN ' GENERATED ALWAYS AS (' || pg_get_expr(ad.adbin, ad.adrelid) || ') STORED'
                       WHEN 'v' THEN ' GENERATED ALWAYS AS (' || pg_get_expr(ad.adbin, ad.adrelid) || ') VIRTUAL'
                       ELSE CASE WHEN s.reads THEN '' ELSE coalesce(' DEFAULT ' || pg_get_expr(ad.adbin, ad.adrelid), '') END END,
               CASE a.attidentity::text
                    WHEN 'a' THEN ' GENERATED ALWAYS AS IDENTITY'
                    WHEN 'd' THEN ' GENERATED BY DEFAULT AS IDENTITY' ELSE '' END,
               quote_literal(col_description(a.attrelid, a.attnum)),
               CASE WHEN s.reads THEN pg_get_expr(ad.adbin, ad.adrelid) END,
               a.attnotnull
        FROM pg_attribute a
        JOIN pg_class c ON c.oid = a.attrelid
        JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_type t ON t.oid = a.atttypid
        LEFT JOIN pg_attrdef ad ON ad.adrelid = a.attrelid AND ad.adnum = a.attnum
        LEFT JOIN pg_collation l ON l.oid = a.attcollation
        LEFT JOIN pg_namespace ln ON ln.oid = l.collnamespace
        CROSS JOIN LATERAL (
            SELECT EXISTS (
                SELECT 1 FROM pg_depend d JOIN pg_class q ON q.oid = d.refobjid AND q.relkind = 'S'
                WHERE d.classid = 'pg_attrdef'::regclass AND d.objid = ad.oid AND d.refclassid = 'pg_class'::regclass) AS reads) s
        WHERE c.relkind IN ('r', 'p') AND a.attnum > 0 AND NOT a.attisdropped
          AND ($1::text IS NULL OR n.nspname = $1) AND c.relname = $2 AND a.attname = $3
        """;
}
