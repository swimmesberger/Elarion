using System.Data;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elarion.Migrations;
using Npgsql;
using Npgsql.Schema;

namespace Elarion.Sql.PostgreSql;

internal sealed partial class PostgreSqlMigrationDatabaseTools {
    /// <summary>
    /// Describes each statement without running it (ADR-0159): PostgreSQL parses and plans it, and answers with the
    /// types of its parameters (Npgsql's <see cref="NpgsqlCommandBuilder.DeriveParameters"/>) and the columns of its
    /// result (a schema-only read). The types and the table columns are then named from <c>pg_catalog</c>, as the schema
    /// snapshot names them, a domain by its base type.
    /// </summary>
    public async Task<IReadOnlyList<SchemaStatement>?> DescribeStatementsAsync(IReadOnlyCollection<string> statements,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(statements);
        if (statements.Count == 0) return [];

        var described = new List<Described>(statements.Count);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using (var plan = new NpgsqlCommand(PlanFunction, connection))
            await plan.ExecuteNonQueryAsync(cancellationToken);

        foreach (var text in statements) {
            cancellationToken.ThrowIfCancellationRequested();
            try {
                var statement = await DescribeAsync(connection, text, cancellationToken);
                described.Add(statement with {
                    OuterJoinColumns = await OuterJoinColumnsAsync(connection, text, statement.Columns.Count, cancellationToken)
                });
            }
            catch (PostgresException ex) {
                described.Add(new Described(text, [], [], new SchemaStatementError(ex.SqlState, ex.MessageText)));
            }
        }

        var types = await TypeNamesAsync(connection,
            [.. described.SelectMany(d => d.Columns).Select(c => c.TypeOid).Distinct()], cancellationToken);
        var origins = await OriginsAsync(connection,
            [.. described.SelectMany(d => d.Columns).Where(c => c.TableOid != 0).Select(c => (c.TableOid, c.Attribute)).Distinct()],
            cancellationToken);

        return [
            .. described.Select(d => new SchemaStatement {
                Text = d.Text,
                Parameters = d.Parameters,
                Error = d.Error,
                Columns = [
                    .. d.Columns.Select((c, i) => {
                        var origin = origins.GetValueOrDefault((c.TableOid, c.Attribute));
                        return new SchemaStatementColumn {
                            Name = c.Name,
                            Type = types.GetValueOrDefault(c.TypeOid) ?? c.FallbackType,
                            // A column read from the nullable side of an outer join can be NULL whatever its table
                            // declares (ADR-0176).
                            Nullable = origin is not null && d.OuterJoinColumns.Contains(i) ? true : origin?.Nullable,
                            Table = origin?.Table,
                            Column = origin?.Column
                        };
                    })
                ]
            })
        ];
    }

    private static async Task<Described> DescribeAsync(NpgsqlConnection connection, string text,
        CancellationToken cancellationToken) {
        await using var derive = new NpgsqlCommand(text, connection);
        // Npgsql has no asynchronous DeriveParameters; it sends one Parse and Describe per statement.
        NpgsqlCommandBuilder.DeriveParameters(derive);
        var parameters = derive.Parameters
            .Select(p => p.PostgresType is { } type ? Unqualified(type.InternalName) : p.DataTypeName ?? "unknown")
            .ToList();

        // The result's columns: the parameters go untyped and NULL, so the server infers their types again, and nothing
        // runs (SchemaOnly sends Parse and Describe only).
        await using var read = new NpgsqlCommand(text, connection);
        foreach (NpgsqlParameter parameter in derive.Parameters)
            read.Parameters.Add(new NpgsqlParameter { ParameterName = parameter.ParameterName, Value = DBNull.Value });

        var columns = new List<DescribedColumn>();
        await using (var reader = await read.ExecuteReaderAsync(CommandBehavior.SchemaOnly, cancellationToken)) {
            var schema = await reader.GetColumnSchemaAsync(cancellationToken);
            foreach (var column in schema.Cast<NpgsqlDbColumn>())
                columns.Add(new DescribedColumn(
                    column.ColumnName, column.TypeOID, column.TableOID, column.ColumnAttributeNumber ?? 0,
                    column.PostgresType is { } type ? Unqualified(type.InternalName) : column.DataTypeName ?? "unknown"));
        }

        return new Described(text, parameters, columns, null);
    }

    /// <summary>The catalog name of each type (<c>int4</c>, <c>_text</c>), a domain by its base type, as the snapshot names a column's type.</summary>
    private static async Task<Dictionary<uint, string>> TypeNamesAsync(NpgsqlConnection connection, uint[] oids,
        CancellationToken cancellationToken) {
        var names = new Dictionary<uint, string>();
        if (oids.Length == 0) return names;

        await using var command = new NpgsqlCommand(
            """
            SELECT t.oid, CASE WHEN t.typtype = 'd' THEN b.typname ELSE t.typname END
            FROM pg_type t LEFT JOIN pg_type b ON b.oid = t.typbasetype
            WHERE t.oid = ANY(@oids::text::oid[])
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { ParameterName = "oids", Value = Oids(oids) });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) names[reader.GetFieldValue<uint>(0)] = reader.GetString(1);

        return names;
    }

    /// <summary>
    /// The table column each result column reads: its table, its name and, for a table (not a view, whose columns carry
    /// no nullability), whether it is nullable.
    /// </summary>
    private static async Task<Dictionary<(uint, short), Origin>> OriginsAsync(NpgsqlConnection connection,
        (uint Table, short Attribute)[] columns, CancellationToken cancellationToken) {
        var origins = new Dictionary<(uint, short), Origin>();
        if (columns.Length == 0) return origins;

        await using var command = new NpgsqlCommand(
            """
            SELECT a.attrelid, a.attnum, n.nspname, c.relname, a.attname, NOT a.attnotnull, c.relkind IN ('r', 'p', 'f')
            FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE a.attrelid = ANY(@tables::text::oid[]) AND a.attnum > 0
            """, connection);
        command.Parameters.Add(new NpgsqlParameter {
            ParameterName = "tables", Value = Oids([.. columns.Select(c => c.Table).Distinct()])
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) {
            var key = (reader.GetFieldValue<uint>(0), reader.GetInt16(1));
            if (!columns.Contains(key)) continue;

            origins[key] = new Origin(
                reader.GetString(2) + "." + reader.GetString(3), reader.GetString(4),
                reader.GetBoolean(6) ? reader.GetBoolean(5) : null);
        }

        return origins;
    }

    // Npgsql names a type of another schema than pg_catalog with its schema; the snapshot names it alone.
    private static string Unqualified(string name) {
        var dot = name.LastIndexOf('.');
        return dot < 0 ? name : name[(dot + 1)..];
    }

    /// <summary>
    /// The positions of the result columns read from the nullable side of an outer join (ADR-0176), from the statement's
    /// generic plan: <c>EXPLAIN (VERBOSE, GENERIC_PLAN, FORMAT JSON)</c> plans it with its parameters unbound (PostgreSQL
    /// 16, ADR-0177) and names each join's type, the relationship of its inputs and every node's output. A column is on
    /// the nullable side when the plan's output reads it as <c>alias.column</c> and the alias is a node under the inner
    /// input of a left join, the outer input of a right join, or either input of a full join. An expression over such a
    /// column is not marked; a statement the planner refuses is left as the describe answered it.
    /// </summary>
    private static async Task<IReadOnlySet<int>> OuterJoinColumnsAsync(NpgsqlConnection connection, string text,
        int columns, CancellationToken cancellationToken) {
        if (columns == 0) return NoColumns;

        string? plan;
        try {
            // GENERIC_PLAN plans $n placeholders left unbound. The registered text names its parameters @p0, @p1, which
            // Npgsql rewrites only for a command that binds them, and a bound value is planned as a constant; a command
            // with $n and nothing to bind is refused at the protocol level. So the text goes in as a value, with $n.
            await using var command = new NpgsqlCommand("SELECT pg_temp.elarion_plan(@statement)", connection);
            command.Parameters.Add(new NpgsqlParameter<string>("statement", Positional(text)));
            plan = await command.ExecuteScalarAsync(cancellationToken) as string;
        }
        catch (PostgresException) {
            return NoColumns;
        }

        return plan is null ? NoColumns : OuterJoinColumns(plan, columns);
    }

    /// <summary>The positions of the result columns an <c>EXPLAIN (VERBOSE, FORMAT JSON)</c> plan reads from the nullable side of an outer join.</summary>
    internal static IReadOnlySet<int> OuterJoinColumns(string planJson, int columns) {
        using var document = JsonDocument.Parse(planJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0
            || !document.RootElement[0].TryGetProperty("Plan", out var root))
            return NoColumns;

        var nullable = new HashSet<string>(StringComparer.Ordinal);
        Walk(root, false);
        if (nullable.Count == 0 || !root.TryGetProperty("Output", out var output)) return NoColumns;

        var marked = new HashSet<int>();
        var position = 0;
        foreach (var expression in output.EnumerateArray()) {
            if (position == columns) break;

            if (ColumnReference().Match(expression.GetString() ?? "") is { Success: true } match
                && nullable.Contains(Unquote(match.Groups[1].Value)))
                marked.Add(position);
            position++;
        }

        return marked;

        void Walk(JsonElement node, bool underNullable) {
            if (underNullable && node.TryGetProperty("Alias", out var alias) && alias.GetString() is { } name)
                nullable.Add(name);
            var join = node.TryGetProperty("Join Type", out var type) ? type.GetString() : null;
            if (!node.TryGetProperty("Plans", out var plans)) return;

            foreach (var child in plans.EnumerateArray()) {
                var relationship = child.TryGetProperty("Parent Relationship", out var r) ? r.GetString() : null;
                var side = (join, relationship) switch {
                    ("Left", "Inner") or ("Right", "Outer") or ("Full", "Inner" or "Outer") => true,
                    _ => false
                };
                Walk(child, underNullable || side);
            }
        }

        static string Unquote(string identifier) {
            return identifier.Length > 1 && identifier[0] == '"'
                ? identifier[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
                : identifier;
        }
    }

    private static readonly IReadOnlySet<int> NoColumns = new HashSet<int>();

    // Plans a statement given as text, its parameters as $n and unbound; a function of the describe's session only.
    private const string PlanFunction =
        """
        CREATE FUNCTION pg_temp.elarion_plan(statement text) RETURNS SETOF json LANGUAGE plpgsql AS
        $plan$ BEGIN RETURN QUERY EXECUTE 'EXPLAIN (VERBOSE, GENERIC_PLAN, FORMAT JSON) ' || statement; END $plan$
        """;

    /// <summary>
    /// The text with each parameter <c>@pN</c> of a fixed-text statement written as PostgreSQL's <c>$N+1</c>, outside
    /// string literals, quoted identifiers, dollar-quoted strings and comments.
    /// </summary>
    internal static string Positional(string text) {
        var builder = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length) {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c is '\'' or '"') {
                var escapes = c == '\'' && i > 0 && text[i - 1] is 'E' or 'e' && (i < 2 || !IsWord(text[i - 2]));
                var end = i + 1;
                while (end < text.Length) {
                    if (escapes && text[end] == '\\') {
                        end += 2;
                        continue;
                    }

                    if (text[end] == c) {
                        if (end + 1 < text.Length && text[end + 1] == c) {
                            end += 2;
                            continue;
                        }

                        break;
                    }

                    end++;
                }

                Copy(Math.Min(end + 1, text.Length));
            }
            else if (c == '-' && next == '-') {
                var end = text.IndexOf('\n', i);
                Copy(end < 0 ? text.Length : end);
            }
            else if (c == '/' && next == '*') {
                var depth = 0;
                var end = i;
                while (end < text.Length) {
                    if (text[end] == '/' && end + 1 < text.Length && text[end + 1] == '*') {
                        depth++;
                        end += 2;
                    }
                    else if (text[end] == '*' && end + 1 < text.Length && text[end + 1] == '/') {
                        depth--;
                        end += 2;
                        if (depth == 0) break;
                    }
                    else {
                        end++;
                    }
                }

                Copy(Math.Min(end, text.Length));
            }
            else if (c == '$' && (i == 0 || !IsWord(text[i - 1])) && DollarTag(i) is { } tag) {
                var close = text.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                Copy(close < 0 ? text.Length : close + tag.Length);
            }
            else if (c == '@' && next == 'p' && (i == 0 || (!IsWord(text[i - 1]) && text[i - 1] != '@'))) {
                var end = i + 2;
                while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
                if (end > i + 2 && (end == text.Length || !IsWord(text[end]))) {
                    var number = int.Parse(text.AsSpan(i + 2, end - i - 2), System.Globalization.CultureInfo.InvariantCulture);
                    builder.Append('$').Append(number + 1);
                    i = end;
                }
                else {
                    Copy(i + 1);
                }
            }
            else {
                Copy(i + 1);
            }
        }

        return builder.ToString();

        void Copy(int end) {
            builder.Append(text, i, end - i);
            i = end;
        }

        string? DollarTag(int start) {
            var end = start + 1;
            while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] == '_')) end++;
            return end < text.Length && text[end] == '$' && (end == start + 1 || !char.IsAsciiDigit(text[start + 1]))
                ? text.Substring(start, end - start + 1)
                : null;
        }

        static bool IsWord(char c) {
            return char.IsLetterOrDigit(c) || c is '_' or '$';
        }
    }

    // alias.column, each a plain or a quoted identifier: the plan's output of a column read as it is.
    [GeneratedRegex("""^((?:[A-Za-z_][A-Za-z0-9_$]*)|(?:"(?:[^"]|"")+"))\.(?:[A-Za-z_][A-Za-z0-9_$]*|"(?:[^"]|"")+")$""")]
    private static partial Regex ColumnReference();

    private sealed record Described(
        string Text, IReadOnlyList<string> Parameters, IReadOnlyList<DescribedColumn> Columns, SchemaStatementError? Error) {
        public IReadOnlySet<int> OuterJoinColumns { get; init; } = NoColumns;
    }

    private sealed record DescribedColumn(string Name, uint TypeOid, uint TableOid, short Attribute, string FallbackType);

    private sealed record Origin(string Table, string Column, bool? Nullable);
}
