using System.Text;
using System.Text.RegularExpressions;
using Elarion.Migrations;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

// What a schema holds besides tables and views. pg_dump takes no option that leaves a function or a type out, and it
// writes the sequence of a serial column although the column's table is left out, so the dump's text is filtered.
internal sealed partial class PostgreSqlMigrationDatabaseTools {
    public async Task<IReadOnlyList<SchemaObject>> DescribeObjectsAsync(CancellationToken cancellationToken) {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        PostgreSqlServerVersion.EnsureSupported(connection);
        // pg_dump empties the search path, so the type of an argument carries its schema; format_type writes the schema
        // only for what the path does not reach.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var path = new NpgsqlCommand("SET LOCAL search_path TO ''", connection, transaction))
            await path.ExecuteNonQueryAsync(cancellationToken);

        var objects = new List<SchemaObject>();
        await using var command = new NpgsqlCommand(ObjectsSql, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            objects.Add(new SchemaObject(reader.GetString(0),
                new SchemaObjectName(reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2))));
        return objects;
    }

    /// <summary>
    /// The script without the entries of <paramref name="objects"/>. <c>pg_dump</c> writes a comment with the kind, the
    /// schema and the name before each entry; the comment on an object is an entry of its own right after it.
    /// </summary>
    internal static string WithoutObjects(string script, IReadOnlyList<SchemaObject> objects) {
        if (objects.Count == 0) return script;

        var excluded = objects.ToHashSet();
        var kept = new StringBuilder(script.Length);
        var position = 0;
        var leavesOut = false;
        foreach (Match entry in DumpEntry().Matches(script)) {
            var header = entry.Groups["header"].Index;
            if (!leavesOut) kept.Append(script, position, entry.Index - position);
            // A SET before an entry holds for every entry after it, so it stays when its own entry goes.
            kept.Append(script, entry.Index, header - entry.Index);
            position = header;

            var kind = entry.Groups["kind"].Value;
            if (kind is "COMMENT" or "SECURITY LABEL") continue;

            // pg_dump writes a dash for what is in no schema, such as a schema itself.
            var schema = entry.Groups["schema"].Value;
            leavesOut = excluded.Contains(new SchemaObject(kind,
                new SchemaObjectName(schema == "-" ? null : schema, entry.Groups["name"].Value)));
        }

        if (!leavesOut) kept.Append(script, position, script.Length - position);
        return kept.ToString();
    }

    /// <summary>
    /// The start of an entry, <c>-- Name: people; Type: TABLE; Schema: public; Owner: -</c> between two empty comment
    /// lines, with the settings before it, or the end of the dump.
    /// </summary>
    [GeneratedRegex(
        @"(?:^SET [^\n]+;\n\n)*(?<header>^--\n-- (?:Name: (?<name>[^\n]*); Type: (?<kind>[A-Z ]+); Schema: (?<schema>[^\n]*); Owner: [^\n]*|PostgreSQL database dump complete)\n--\n)",
        RegexOptions.Multiline)]
    private static partial Regex DumpEntry();

    /// <summary>
    /// The database's own schemas and their functions, procedures, aggregates, sequences and types, with the kind and the
    /// name <c>pg_dump</c> gives their entries. What the server makes for a table or a type (a row type, an array type, the
    /// constructors of a range) has no entry, so naming it does no harm.
    /// </summary>
    private const string ObjectsSql =
        """
        SELECT o.kind, n.nspname, o.name
        FROM (
            SELECT 'pg_proc'::regclass AS catalog, p.oid, p.pronamespace AS namespace,
                   CASE p.prokind WHEN 'p' THEN 'PROCEDURE' WHEN 'a' THEN 'AGGREGATE' ELSE 'FUNCTION' END AS kind,
                   p.proname || '('
                   || CASE WHEN p.prokind = 'a' AND p.pronargs = 0 THEN '*'
                           ELSE array_to_string(ARRAY(SELECT format_type(a.type, NULL)
                                                      FROM unnest(p.proargtypes) WITH ORDINALITY a(type, position)
                                                      ORDER BY a.position), ', ') END
                   || ')' AS name
            FROM pg_proc p
            UNION ALL
            SELECT 'pg_class'::regclass, c.oid, c.relnamespace, 'SEQUENCE', c.relname
            FROM pg_class c
            WHERE c.relkind = 'S'
            UNION ALL
            SELECT 'pg_type'::regclass, t.oid, t.typnamespace, CASE t.typtype WHEN 'd' THEN 'DOMAIN' ELSE 'TYPE' END, t.typname
            FROM pg_type t
            LEFT JOIN pg_class c ON c.oid = t.typrelid
            WHERE t.typtype IN ('d', 'e', 'r') OR (t.typtype = 'c' AND c.relkind = 'c')
            UNION ALL
            SELECT 'pg_namespace'::regclass, s.oid, NULL, 'SCHEMA', s.nspname
            FROM pg_namespace s
        ) o
        LEFT JOIN pg_namespace n ON n.oid = o.namespace
        WHERE coalesce(n.nspname, o.name) NOT IN ('pg_catalog', 'information_schema')
          AND coalesce(n.nspname, o.name) NOT LIKE 'pg\_toast%' AND coalesce(n.nspname, o.name) NOT LIKE 'pg\_temp\_%'
          AND NOT EXISTS (SELECT 1 FROM pg_depend d
                          WHERE d.classid = o.catalog AND d.objid = o.oid AND d.deptype = 'e')
        ORDER BY o.kind, n.nspname, o.name
        """;
}
