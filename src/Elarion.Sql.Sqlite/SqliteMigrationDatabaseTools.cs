using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Elarion.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Sql.Sqlite;

/// <summary>
/// The SQLite <see cref="IMigrationDatabaseTools"/> (ADR-0150) that <c>AddElarionSqlite</c> registers. It describes a
/// database from its schema table and <c>PRAGMA table_xinfo</c>, <c>index_list</c> and <c>index_info</c>; its throwaway
/// database is a temporary file; it dumps the schema table's statements in the order they build the schema; and it
/// rebuilds a database by deleting its file.
/// </summary>
internal sealed partial class SqliteMigrationDatabaseTools(string configuredConnectionString) : IMigrationDatabaseTools {
    private static readonly string[] EfTables = ["__EFMigrationsHistory", "__EFMigrationsLock"];

    public string Provider => "sqlite";

    public async Task<SchemaSnapshot> DescribeAsync(SchemaDescribeOptions options, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(options);
        await using var connection = await OpenAsync(configuredConnectionString, cancellationToken);
        var excluded = Excluded(options.ExcludedHistories, []);

        var relations = new List<(string Type, string Name, string? Sql)>();
        await using (var command = connection.CreateCommand()) {
            command.CommandText =
                "SELECT type, name, sql FROM sqlite_schema WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) {
                var name = reader.GetString(1);
                if (excluded.Contains(name)) continue;

                relations.Add((reader.GetString(0), name, reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
        }

        var tables = new List<SchemaTable>();
        foreach (var (type, name, sql) in relations) {
            var checks = sql is null ? new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) : CheckValues(sql);
            var columns = new List<(SchemaColumn Column, int Key)>();
            await using (var command = connection.CreateCommand()) {
                command.CommandText = $"PRAGMA table_xinfo({Quote(name)})";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) {
                    var hidden = reader.GetInt32(6);
                    if (hidden == 1) continue; // a virtual table's hidden column

                    var column = reader.GetString(1);
                    columns.Add((new SchemaColumn {
                        Name = column,
                        Type = reader.GetString(2).ToUpperInvariant(),
                        Nullable = reader.GetInt32(3) == 0,
                        Default = reader.IsDBNull(4) ? null : reader.GetString(4),
                        Generated = hidden is 2 or 3,
                        Values = checks.GetValueOrDefault(column)
                    }, reader.GetInt32(5)));
                }
            }

            var primaryKey = columns.Where(c => c.Key > 0).OrderBy(c => c.Key).Select(c => c.Column.Name).ToList();
            var withoutRowId = sql is not null && WithoutRowId().IsMatch(sql);
            // A single INTEGER PRIMARY KEY is the rowid: SQLite numbers it, and it never holds NULL.
            var rowId = !withoutRowId && primaryKey.Count == 1
                        && columns.First(c => c.Key == 1).Column.Type == "INTEGER" ? primaryKey[0] : null;
            var kind = type == "view" ? SchemaTableKind.View : SchemaTableKind.Table;

            var (uniqueKeys, uniqueConstraints) = kind == SchemaTableKind.View
                ? ([], [])
                : await UniqueKeysAsync(connection, name, cancellationToken);
            tables.Add(new SchemaTable {
                Name = name,
                Kind = kind,
                Columns = [
                    .. columns.Select(c => kind == SchemaTableKind.View
                        // SQLite keeps no NOT NULL for a view's column, and nothing derives one (ADR-0178).
                        ? c.Column with { Nullable = true, NullabilityUnknown = true }
                        : c.Column.Name == rowId
                            ? c.Column with { Identity = true, Nullable = false }
                            : c.Column)
                ],
                PrimaryKey = primaryKey,
                UniqueKeys = uniqueKeys,
                UniqueConstraints = uniqueConstraints
            });
        }

        return new SchemaSnapshot { Provider = Provider, Tables = tables };
    }

    /// <summary>
    /// The column sets of the unique keys (not the primary key's, not partial, not over an expression), and every index
    /// that refuses a duplicate by name. SQLite's rowid key has no index, so it is in neither.
    /// </summary>
    private static async Task<(IReadOnlyList<IReadOnlyList<string>> Keys, IReadOnlyList<SchemaUniqueConstraint> Constraints)>
        UniqueKeysAsync(SqliteConnection connection, string table, CancellationToken cancellationToken) {
        var indexes = new List<(string Name, bool Primary, bool Partial)>();
        await using (var command = connection.CreateCommand()) {
            command.CommandText = $"PRAGMA index_list({Quote(table)})";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                if (reader.GetInt32(2) == 1)
                    indexes.Add((reader.GetString(1), reader.GetString(3) == "pk", reader.GetInt32(4) == 1));
        }

        var keys = new List<IReadOnlyList<string>>();
        var constraints = new List<SchemaUniqueConstraint>();
        foreach (var index in indexes) {
            var columns = new List<string>();
            var expression = false;
            await using (var command = connection.CreateCommand()) {
                command.CommandText = $"PRAGMA index_info({Quote(index.Name)})";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) {
                    if (reader.IsDBNull(2)) expression = true;
                    else columns.Add(reader.GetString(2));
                }
            }

            constraints.Add(new SchemaUniqueConstraint {
                Name = index.Name, Columns = expression ? [] : columns, Primary = index.Primary, Partial = index.Partial
            });
            if (!index.Primary && !index.Partial && !expression && columns.Count > 0
                && !keys.Any(k => k.SequenceEqual(columns, StringComparer.Ordinal)))
                keys.Add(columns);
        }

        return ([.. keys.OrderBy(k => string.Join(",", k), StringComparer.Ordinal)],
            [.. constraints.OrderBy(c => c.Name, StringComparer.Ordinal)]);
    }

    public Task<IMigrationScratchDatabase> CreateScratchDatabaseAsync(string? connectionString,
        CancellationToken cancellationToken) {
        if (connectionString is not null) {
            var given = new SqliteConnectionStringBuilder(connectionString);
            return Task.FromResult<IMigrationScratchDatabase>(new Scratch(given.ConnectionString, given.DataSource, created: false));
        }

        var path = Path.Combine(Path.GetTempPath(), "elarion_scratch_" + Guid.NewGuid().ToString("N")[..12] + ".db");
        var builder = new SqliteConnectionStringBuilder(configuredConnectionString) {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate
        };
        return Task.FromResult<IMigrationScratchDatabase>(new Scratch(builder.ConnectionString, path, created: true));
    }

    public async Task<IReadOnlyList<SchemaObject>> DescribeObjectsAsync(SchemaDumpOptions options,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(options);
        await using var connection = await OpenAsync(configuredConnectionString, cancellationToken);
        return [.. (await ReadStatementsAsync(connection, options, cancellationToken)).Select(statement => statement.Object)];
    }

    public async Task<string> DumpAsync(SchemaDumpOptions options, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Tool is { Count: > 0 })
            throw new InvalidOperationException("SQLite's schema is dumped in process; --tool is for PostgreSQL's pg_dump.");

        await using var connection = await OpenAsync(configuredConnectionString, cancellationToken);
        var script = new StringBuilder();
        foreach (var column in options.AddedColumns)
            script.Append(await AddColumnAsync(connection, column, cancellationToken)).Append(";\n\n");

        var others = options.ExcludedObjects.ToHashSet();
        foreach (var (created, sql) in await ReadStatementsAsync(connection, options, cancellationToken))
            if (!others.Contains(created))
                script.Append(sql.Replace("\r\n", "\n", StringComparison.Ordinal)).Append(";\n\n");

        return script.ToString();
    }

    /// <summary>
    /// The statements of the schema table in the order they build the schema, without the histories and without the tables
    /// <paramref name="options"/> excludes with everything on them.
    /// </summary>
    private static async Task<IReadOnlyList<(SchemaObject Object, string Sql)>> ReadStatementsAsync(
        SqliteConnection connection, SchemaDumpOptions options, CancellationToken cancellationToken) {
        var excluded = Excluded(options.ExcludedHistories, options.ExcludedTables.Select(t => t.Name));
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT tbl_name, upper(type), name, sql FROM sqlite_schema
            WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite\_%' ESCAPE '\'
            ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 WHEN 'view' THEN 2 ELSE 3 END, rowid
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var statements = new List<(SchemaObject, string)>();
        while (await reader.ReadAsync(cancellationToken))
            if (!excluded.Contains(reader.GetString(0)))
                statements.Add((new SchemaObject(reader.GetString(1), new SchemaObjectName(null, reader.GetString(2))), reader.GetString(3)));

        return statements;
    }

    /// <summary>
    /// The statement that adds <paramref name="column"/> to its table, from the catalog: the type, the default and the
    /// <c>NOT NULL</c>. SQLite keeps the expression of a computed column only in the text of the table's statement, so
    /// one is refused by name.
    /// </summary>
    private static async Task<string> AddColumnAsync(SqliteConnection connection, SchemaColumnName column,
        CancellationToken cancellationToken) {
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT type, \"notnull\", dflt_value, hidden FROM pragma_table_xinfo($table) WHERE name = $column COLLATE NOCASE";
        command.Parameters.AddWithValue("$table", column.Table.Name);
        command.Parameters.AddWithValue("$column", column.Name);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException($"The database has no column {column}.");
        if (reader.GetInt32(3) != 0)
            throw new NotSupportedException(
                $"{column} is a computed column, and SQLite's catalog does not hold its expression apart from its table's "
                + "statement. Write the baseline script by hand.");

        var type = reader.GetString(0);
        return $"ALTER TABLE {Quote(column.Table.Name)} ADD COLUMN {Quote(column.Name)}"
               + (type.Length == 0 ? "" : " " + type)
               + (reader.IsDBNull(2) ? "" : $" DEFAULT ({reader.GetString(2)})")
               + (reader.GetInt32(1) != 0 ? " NOT NULL" : "");
    }

    public Task ResetAsync(CancellationToken cancellationToken) {
        var path = new SqliteConnectionStringBuilder(configuredConnectionString).DataSource;
        if (string.IsNullOrWhiteSpace(path) || path == ":memory:" || path.StartsWith("file::memory:", StringComparison.Ordinal))
            throw new InvalidOperationException("The configured SQLite database is in memory; there is no file to reset.");

        DeleteDatabaseFile(path);
        return Task.CompletedTask;
    }

    public async Task EmptyTablesAsync(SchemaEmptyOptions options, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(options);
        var excluded = Excluded(options.KeptHistories, options.KeptTables.Select(t => t.Name));
        await using var connection = await OpenAsync(configuredConnectionString, cancellationToken);

        // The ordinary and virtual tables of the main database; a shadow table belongs to its virtual table, which
        // empties it.
        var tables = new List<string>();
        await using (var command = connection.CreateCommand()) {
            command.CommandText =
                "SELECT name FROM pragma_table_list WHERE schema = 'main' AND type IN ('table', 'virtual') AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) {
                var name = reader.GetString(0);
                if (!excluded.Contains(name)) tables.Add(name);
            }
        }

        if (tables.Count == 0) return;

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var sql = new StringBuilder("PRAGMA defer_foreign_keys = ON;\n");
        foreach (var table in tables) sql.Append("DELETE FROM ").Append(Quote(table)).Append(";\n");
        await using (var command = connection.CreateCommand()) {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = sql.ToString();
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // AUTOINCREMENT counters start again, as PostgreSQL's identities do after RESTART IDENTITY.
        await using (var command = connection.CreateCommand()) {
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name = 'sqlite_sequence'";
            if (await command.ExecuteScalarAsync(cancellationToken) is not null) {
                // The names come from the catalog, not from a caller; quoted as literals they bind nothing untrusted.
                command.CommandText = "DELETE FROM sqlite_sequence WHERE name IN ("
                                      + string.Join(", ", tables.Select(t => "'" + t.Replace("'", "''", StringComparison.Ordinal) + "'"))
                                      + ")";
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static void DeleteDatabaseFile(string path) {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private static async Task<SqliteConnection> OpenAsync(string connectionString, CancellationToken cancellationToken) {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    /// <summary>The tables a description or a dump leaves out: the plan's histories, EF Core's and <paramref name="others"/>.</summary>
    private static HashSet<string> Excluded(IEnumerable<MigrationHistoryLocation> histories, IEnumerable<string> others) {
        var excluded = new HashSet<string>(EfTables, StringComparer.OrdinalIgnoreCase);
        foreach (var history in histories) excluded.Add(SqliteSchemaHistory.TableNameOf(history));
        foreach (var other in others) excluded.Add(other);
        return excluded;
    }

    /// <summary>The values each <c>CHECK (column IN ('a', 'b'))</c> of a table's statement allows.</summary>
    internal static Dictionary<string, IReadOnlyList<string>> CheckValues(string sql) {
        var values = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in CheckIn().Matches(sql)) {
            var column = match.Groups["column"].Value;
            var literals = Literal().Matches(match.Groups["list"].Value)
                .Select(m => m.Groups["value"].Value.Replace("''", "'", StringComparison.Ordinal)).ToList();
            if (literals.Count > 0) values.TryAdd(column, literals);
        }

        return values;
    }

    [GeneratedRegex(@"CHECK\s*\(\s*[""`\[]?(?<column>[^\s""`\]()]+)[""`\]]?\s+IN\s*\((?<list>(?:\s*'(?:[^']|'')*'\s*,?)+)\)\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex CheckIn();

    [GeneratedRegex(@"'(?<value>(?:[^']|'')*)'")]
    private static partial Regex Literal();

    [GeneratedRegex(@"\)\s*WITHOUT\s+ROWID\s*(?:,|;|$)", RegexOptions.IgnoreCase)]
    private static partial Regex WithoutRowId();

    private static string Quote(string identifier) {
        return "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>A temporary file the commands migrate and describe, deleted when disposed if it was created.</summary>
    private sealed class Scratch(string connectionString, string name, bool created) : IMigrationScratchDatabase {
        public string Name => name;

        public void Redirect(IServiceCollection services) {
            ArgumentNullException.ThrowIfNull(services);
            services.RemoveAll<DbDataSource>();
            services.RemoveAll<IMigrationDatabaseFactory>();
            services.RemoveAll<IMigrationDatabaseTools>();
            services.AddSingleton<DbDataSource>(_ => new SqliteDataSource(connectionString));
            services.AddSingleton<IMigrationDatabaseFactory>(new SqliteMigrationDatabaseFactory(connectionString));
            services.AddSingleton<IMigrationDatabaseTools>(new SqliteMigrationDatabaseTools(connectionString));
        }

        public ValueTask DisposeAsync() {
            if (created) DeleteDatabaseFile(name);
            return ValueTask.CompletedTask;
        }
    }
}

