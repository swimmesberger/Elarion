using System.Data;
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
        foreach (var text in statements) {
            cancellationToken.ThrowIfCancellationRequested();
            try {
                described.Add(await DescribeAsync(connection, text, cancellationToken));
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
                    .. d.Columns.Select(c => {
                        var origin = origins.GetValueOrDefault((c.TableOid, c.Attribute));
                        return new SchemaStatementColumn {
                            Name = c.Name,
                            Type = types.GetValueOrDefault(c.TypeOid) ?? c.FallbackType,
                            Nullable = origin?.Nullable,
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

    private sealed record Described(
        string Text, IReadOnlyList<string> Parameters, IReadOnlyList<DescribedColumn> Columns, SchemaStatementError? Error);

    private sealed record DescribedColumn(string Name, uint TypeOid, uint TableOid, short Attribute, string FallbackType);

    private sealed record Origin(string Table, string Column, bool? Nullable);
}
