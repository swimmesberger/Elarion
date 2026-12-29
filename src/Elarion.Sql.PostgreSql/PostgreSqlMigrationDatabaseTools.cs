using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// The PostgreSQL <see cref="IMigrationDatabaseTools"/> (ADR-0150) that <c>AddElarionPostgreSql</c> registers. It
/// describes a database from <c>pg_catalog</c>, leaving out the system schemas, what extensions own (TimescaleDB's
/// catalog and chunks among it), partitions and the plan's history tables; it creates a throwaway database on the same
/// server; it dumps with <c>pg_dump</c>; and it rebuilds a database from the server's maintenance database.
/// </summary>
internal sealed partial class PostgreSqlMigrationDatabaseTools(
    NpgsqlDataSource dataSource,
    string configuredConnectionString,
    Action<NpgsqlSlimDataSourceBuilder>? configure) : IMigrationDatabaseTools {
    /// <summary>The maintenance database <c>CREATE DATABASE</c> and <c>DROP DATABASE</c> connect to.</summary>
    private const string MaintenanceDatabase = "postgres";

    private const string EfHistoryTable = "__EFMigrationsHistory";

    // A host that keeps winning is no start or poll that meets the reset once; the test shall see it.
    private const int EmptyAttempts = 5;

    public string Provider => "postgresql";

    public async Task<SchemaSnapshot> DescribeAsync(SchemaDescribeOptions options, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(options);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        PostgreSqlServerVersion.EnsureSupported(connection);
        var defaultSchema = await ScalarAsync<string?>(connection, "SELECT current_schema()", cancellationToken);

        var relations = new List<(uint Oid, string Schema, string Name, char Kind, string? Comment)>();
        await using (var command = new NpgsqlCommand(RelationsSql, connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken)) {
            while (await reader.ReadAsync(cancellationToken)) {
                var schema = reader.GetString(1);
                var name = reader.GetString(2);
                if (IsHistory(schema, name, defaultSchema, options.ExcludedHistories)) continue;

                relations.Add((reader.GetFieldValue<uint>(0), schema, name, reader.GetChar(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
        }

        var oids = relations.Select(r => r.Oid).ToArray();
        var columns = new Dictionary<uint, List<SchemaColumn>>();
        var values = new Dictionary<(uint, string), IReadOnlyList<string>>();
        var primaryKeys = new Dictionary<uint, IReadOnlyList<string>>();
        var uniqueKeys = new Dictionary<uint, List<IReadOnlyList<string>>>();

        await using (var command = new NpgsqlCommand(ChecksSql, connection)) {
            command.Parameters.Add(new NpgsqlParameter { ParameterName = "oids", Value = Oids(oids) });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) {
                var key = (reader.GetFieldValue<uint>(0), reader.GetString(1));
                if (!values.ContainsKey(key) && CheckValues(reader.GetString(2)) is { } allowed) values[key] = allowed;
            }
        }

        await using (var command = new NpgsqlCommand(ColumnsSql, connection)) {
            command.Parameters.Add(new NpgsqlParameter { ParameterName = "oids", Value = Oids(oids) });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) {
                var oid = reader.GetFieldValue<uint>(0);
                var name = reader.GetString(1);
                var @default = reader.IsDBNull(4) ? null : reader.GetString(4);
                if (!columns.TryGetValue(oid, out var list)) columns[oid] = list = [];
                list.Add(new SchemaColumn {
                    Name = name,
                    Type = reader.GetString(2),
                    Nullable = reader.GetBoolean(3),
                    Default = @default,
                    // A serial column is numbered by its sequence as an identity column is.
                    Identity = reader.GetBoolean(5) || (@default?.StartsWith("nextval(", StringComparison.Ordinal) ?? false),
                    Generated = reader.GetBoolean(6),
                    Comment = reader.IsDBNull(7) ? null : reader.GetString(7),
                    Values = values.GetValueOrDefault((oid, name))
                });
            }
        }

        await using (var command = new NpgsqlCommand(KeysSql, connection)) {
            command.Parameters.Add(new NpgsqlParameter { ParameterName = "oids", Value = Oids(oids) });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) {
                var oid = reader.GetFieldValue<uint>(0);
                var names = Strings(reader.GetString(2));
                if (reader.GetChar(1) == 'p') {
                    primaryKeys[oid] = names;
                    continue;
                }

                if (!uniqueKeys.TryGetValue(oid, out var list)) uniqueKeys[oid] = list = [];
                if (!list.Any(k => k.SequenceEqual(names, StringComparer.Ordinal))) list.Add(names);
            }
        }

        var uniqueConstraints = new Dictionary<uint, List<SchemaUniqueConstraint>>();
        await using (var command = new NpgsqlCommand(UniqueConstraintsSql, connection)) {
            command.Parameters.Add(new NpgsqlParameter { ParameterName = "oids", Value = Oids(oids) });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) {
                var oid = reader.GetFieldValue<uint>(0);
                if (!uniqueConstraints.TryGetValue(oid, out var list)) uniqueConstraints[oid] = list = [];
                list.Add(new SchemaUniqueConstraint {
                    Name = reader.GetString(1),
                    Primary = reader.GetBoolean(2),
                    Partial = reader.GetBoolean(3),
                    Columns = Strings(reader.GetString(4))
                });
            }
        }

        var enums = new List<SchemaEnum>();
        await using (var command = new NpgsqlCommand(EnumsSql, connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken)) {
            while (await reader.ReadAsync(cancellationToken))
                enums.Add(new SchemaEnum {
                    Schema = reader.GetString(0), Name = reader.GetString(1), Labels = Strings(reader.GetString(2))
                });
        }

        // PostgreSQL keeps no NOT NULL for a view's column: it is derived from the view's plan, and not known where the
        // plan proves nothing (ADR-0178).
        var views = new ViewNullability(connection);
        foreach (var (oid, schema, name, kind, _) in relations) {
            if (kind is not ('v' or 'm') || !columns.TryGetValue(oid, out var list)) continue;

            var derived = await views.ColumnsAsync(schema, name, cancellationToken);
            for (var i = 0; i < list.Count; i++) {
                var nullable = derived?.GetValueOrDefault(list[i].Name);
                list[i] = list[i] with { Nullable = nullable ?? true, NullabilityUnknown = nullable is null };
            }
        }

        return new SchemaSnapshot {
            Provider = Provider,
            DefaultSchema = defaultSchema,
            Tables = [
                .. relations.Select(r => new SchemaTable {
                    Schema = r.Schema,
                    Name = r.Name,
                    Kind = r.Kind is 'v' or 'm' ? SchemaTableKind.View : SchemaTableKind.Table,
                    Comment = r.Comment,
                    Columns = columns.GetValueOrDefault(r.Oid) ?? [],
                    PrimaryKey = primaryKeys.GetValueOrDefault(r.Oid) ?? [],
                    UniqueKeys = [.. (uniqueKeys.GetValueOrDefault(r.Oid) ?? []).OrderBy(k => string.Join(",", k), StringComparer.Ordinal)],
                    UniqueConstraints = [.. (uniqueConstraints.GetValueOrDefault(r.Oid) ?? []).OrderBy(c => c.Name, StringComparer.Ordinal)]
                })
            ],
            Enums = enums
        };
    }

    public async Task<IMigrationScratchDatabase> CreateScratchDatabaseAsync(string? connectionString,
        CancellationToken cancellationToken) {
        if (connectionString is not null) {
            var given = new NpgsqlConnectionStringBuilder(connectionString);
            var configured = new NpgsqlConnectionStringBuilder(configuredConnectionString);
            if (string.IsNullOrWhiteSpace(given.SearchPath) && !string.IsNullOrWhiteSpace(configured.SearchPath))
                given.SearchPath = configured.SearchPath;
            return new Scratch(this, given.ConnectionString, given.Database ?? given.Username ?? "(default)", created: false);
        }

        var name = "elarion_scratch_" + Guid.NewGuid().ToString("N")[..12];
        await ExecuteOnMaintenanceAsync($"CREATE DATABASE {Quote(name)}", cancellationToken);
        var builder = new NpgsqlConnectionStringBuilder(configuredConnectionString) { Database = name };
        return new Scratch(this, builder.ConnectionString, name, created: true);
    }

    public async Task<string> DumpAsync(SchemaDumpOptions options, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(options);
        var arguments = new List<string> { "--schema-only", "--no-owner", "--no-privileges" };
        var restricted = options.Schema is not null || options.Tables is not null;
        if (options.Schema is not null) arguments.Add("--schema=" + Pattern(options.Schema));
        if (options.Tables is not null) {
            if (options.Tables.Count == 0)
                throw new InvalidOperationException("The stream created no table; there is nothing to dump.");
            foreach (var table in options.Tables) arguments.Add("--table=" + Pattern(table));
        }

        if (restricted) {
            // --schema and --table leave the extensions out; the tables may need them.
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand("SELECT extname FROM pg_extension WHERE extname <> 'plpgsql' ORDER BY extname", connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) arguments.Add("--extension=" + Quote(reader.GetString(0)));
        }

        foreach (var schema in options.ExcludedSchemas) arguments.Add("--exclude-schema=" + Pattern(schema));
        foreach (var table in options.ExcludedTables) arguments.Add("--exclude-table=" + Pattern(table));
        foreach (var history in options.ExcludedHistories)
            arguments.Add("--exclude-table=" + (history.Schema is null ? "*." + Quote(history.TableName) : Pattern(new SchemaObjectName(history.Schema, history.TableName))));
        arguments.Add("--exclude-table=*." + Quote(EfHistoryTable));

        var tool = options.Tool is { Count: > 0 } custom ? custom : ["pg_dump"];
        var start = new ProcessStartInfo(tool[0]) {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var word in tool.Skip(1)) start.ArgumentList.Add(word);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        var connection1 = new NpgsqlConnectionStringBuilder(configuredConnectionString);
        if (connection1.Host is { } host) start.Environment["PGHOST"] = host;
        start.Environment["PGPORT"] = connection1.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (connection1.Username is { } user) start.Environment["PGUSER"] = user;
        if (connection1.Password is { } password) start.Environment["PGPASSWORD"] = password;
        if (connection1.Database is { } database) start.Environment["PGDATABASE"] = database;

        Process process;
        try {
            process = Process.Start(start) ?? throw new InvalidOperationException($"'{tool[0]}' did not start.");
        }
        catch (System.ComponentModel.Win32Exception ex) {
            throw new InvalidOperationException(
                $"'{tool[0]}' could not be started ({ex.Message}). Install the PostgreSQL client tools, or pass --tool with the dump tool's command line.",
                ex);
        }

        using (process) {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{tool[0]} failed with exit code {process.ExitCode}: {(await error).Trim()}");

            return await WithAddedColumnsAsync((await output).Replace("\r\n", "\n", StringComparison.Ordinal),
                options.AddedColumns, cancellationToken);
        }
    }

    public async Task ResetAsync(CancellationToken cancellationToken) {
        var builder = new NpgsqlConnectionStringBuilder(configuredConnectionString);
        var database = builder.Database ?? builder.Username
                       ?? throw new InvalidOperationException("The connection string names no database to reset.");
        if (database == MaintenanceDatabase)
            throw new InvalidOperationException($"The configured database is '{MaintenanceDatabase}', the server's maintenance database; it is not dropped.");

        await ExecuteOnMaintenanceAsync($"DROP DATABASE IF EXISTS {Quote(database)} WITH (FORCE)", cancellationToken);
        await ExecuteOnMaintenanceAsync($"CREATE DATABASE {Quote(database)}", cancellationToken);
        // The pools of this process hold connections the drop terminated.
        NpgsqlConnection.ClearAllPools();
    }

    public async Task EmptyTablesAsync(SchemaEmptyOptions options, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(options);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        PostgreSqlServerVersion.EnsureSupported(connection);
        var defaultSchema = await ScalarAsync<string?>(connection, "SELECT current_schema()", cancellationToken);

        var tables = new List<string>();
        await using (var command = new NpgsqlCommand(TablesSql, connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken)) {
            while (await reader.ReadAsync(cancellationToken)) {
                var schema = reader.GetString(0);
                var name = reader.GetString(1);
                if (IsHistory(schema, name, defaultSchema, options.KeptHistories)) continue;
                if (options.KeptTables.Any(t => t.Name == name && (t.Schema is null || t.Schema == schema))) continue;

                tables.Add(Quote(schema) + "." + Quote(name));
            }
        }

        if (tables.Count == 0) return;

        // One statement: TRUNCATE checks the foreign keys among the tables it lists, so their order does not matter. No
        // CASCADE: a kept table that references an emptied one fails the reset loudly instead of losing its rows.
        var truncate = $"TRUNCATE TABLE {string.Join(", ", tables)} RESTART IDENTITY";
        for (var attempt = 1;; attempt++)
            try {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await using (var command = new NpgsqlCommand(truncate, connection, transaction))
                    await command.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return;
            }
            catch (PostgresException ex) when (attempt < EmptyAttempts && ex.SqlState == PostgresErrorCodes.DeadlockDetected) {
                // It locks the tables one after the other, and a host that works on them (its start, its worker) may hold a later
                // one and want an earlier one. The database took everything back and let the host go on, so begin again.
            }
    }

    private async Task ExecuteOnMaintenanceAsync(string sql, CancellationToken cancellationToken) {
        var builder = new NpgsqlConnectionStringBuilder(configuredConnectionString) {
            Database = MaintenanceDatabase, Pooling = false, SearchPath = null
        };
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken cancellationToken) {
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is DBNull or null ? default! : (T)value;
    }

    private static bool IsHistory(string schema, string name, string? defaultSchema,
        IReadOnlyList<MigrationHistoryLocation> histories) {
        if (name == EfHistoryTable) return true;

        return histories.Any(h => h.TableName == name && string.Equals(h.Schema ?? defaultSchema, schema, StringComparison.Ordinal));
    }

    /// <summary>The oids as text: the parameter binds without the array mapping a hand-built data source may lack.</summary>
    private static string Oids(uint[] oids) {
        return "{" + string.Join(",", oids) + "}";
    }

    private static IReadOnlyList<string> Strings(string json) {
        using var document = JsonDocument.Parse(json);
        return [.. document.RootElement.EnumerateArray().Select(e => e.GetString() ?? "")];
    }

    /// <summary>
    /// The values a column check allows, from the definition PostgreSQL writes back:
    /// <c>CHECK ((kind = ANY (ARRAY['a'::text, 'b'::text])))</c>, or <c>CHECK ((kind = 'a'::text))</c> for one value.
    /// </summary>
    internal static IReadOnlyList<string>? CheckValues(string definition) {
        var any = AnyArray().Match(definition);
        var list = any.Success ? any.Groups["list"].Value : Single().Match(definition) is { Success: true } one ? one.Groups["list"].Value : null;
        if (list is null) return null;

        var values = Literal().Matches(list).Select(m => m.Groups["value"].Value.Replace("''", "'", StringComparison.Ordinal)).ToList();
        return values.Count == 0 ? null : values;
    }

    [GeneratedRegex(@"^CHECK \(+\(?""?[^\s""]+""?\)?(?:::[\w ]+)? = ANY \(+ARRAY\[(?<list>.*)\](?:\)?::[\w ]+\[\])?\)+$", RegexOptions.Singleline)]
    private static partial Regex AnyArray();

    [GeneratedRegex(@"^CHECK \(+\(?""?[^\s""]+""?\)?(?:::[\w ]+)? = (?<list>'(?:[^']|'')*'::[\w ]+)\)+$", RegexOptions.Singleline)]
    private static partial Regex Single();

    [GeneratedRegex(@"'(?<value>(?:[^']|'')*)'::")]
    private static partial Regex Literal();

    internal static string Quote(string identifier) {
        return "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static string Pattern(string name) {
        return Quote(name);
    }

    private static string Pattern(SchemaObjectName name) {
        return name.Schema is null ? "*." + Quote(name.Name) : Quote(name.Schema) + "." + Quote(name.Name);
    }

    /// <summary>The relations of the database's own schemas: no system schema, nothing an extension owns, no partition.</summary>
    private const string RelationsSql =
        """
        SELECT c.oid, n.nspname, c.relname, c.relkind, obj_description(c.oid, 'pg_class')
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind IN ('r', 'p', 'v', 'm')
          AND NOT c.relispartition
          AND n.nspname NOT IN ('pg_catalog', 'information_schema')
          AND n.nspname NOT LIKE 'pg\_toast%' AND n.nspname NOT LIKE 'pg\_temp\_%'
          AND NOT EXISTS (SELECT 1 FROM pg_depend d
                          WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype = 'e')
          AND NOT EXISTS (SELECT 1 FROM pg_depend d
                          WHERE d.classid = 'pg_namespace'::regclass AND d.objid = n.oid AND d.deptype = 'e')
        ORDER BY n.nspname, c.relname
        """;

    /// <summary>
    /// The tables <c>EmptyTablesAsync</c> empties: the relations above that hold rows, partitioned parents included.
    /// A partition or an inheritance child is left out: TRUNCATE of its parent empties it.
    /// </summary>
    private const string TablesSql =
        """
        SELECT n.nspname, c.relname
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind IN ('r', 'p')
          AND NOT c.relispartition
          AND NOT EXISTS (SELECT 1 FROM pg_inherits i WHERE i.inhrelid = c.oid)
          AND n.nspname NOT IN ('pg_catalog', 'information_schema')
          AND n.nspname NOT LIKE 'pg\_toast%' AND n.nspname NOT LIKE 'pg\_temp\_%'
          AND NOT EXISTS (SELECT 1 FROM pg_depend d
                          WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype = 'e')
          AND NOT EXISTS (SELECT 1 FROM pg_depend d
                          WHERE d.classid = 'pg_namespace'::regclass AND d.objid = n.oid AND d.deptype = 'e')
        ORDER BY n.nspname, c.relname
        """;

    /// <summary>The columns; a domain is described by its base type, and its NOT NULL by the column's.</summary>
    private const string ColumnsSql =
        """
        SELECT a.attrelid, a.attname,
               CASE WHEN t.typtype = 'd' THEN bt.typname ELSE t.typname END,
               NOT a.attnotnull AND NOT (t.typtype = 'd' AND t.typnotnull),
               CASE WHEN a.attgenerated = '' THEN pg_get_expr(ad.adbin, ad.adrelid) END,
               a.attidentity <> '',
               a.attgenerated <> '',
               col_description(a.attrelid, a.attnum)
        FROM pg_attribute a
        JOIN pg_type t ON t.oid = a.atttypid
        LEFT JOIN pg_type bt ON bt.oid = t.typbasetype
        LEFT JOIN pg_attrdef ad ON ad.adrelid = a.attrelid AND ad.adnum = a.attnum
        WHERE a.attrelid = ANY (@oids::text::oid[]) AND a.attnum > 0 AND NOT a.attisdropped
        ORDER BY a.attrelid, a.attnum
        """;

    /// <summary>Primary keys and unique constraints, then the plain unique indexes no constraint stands behind.</summary>
    private const string KeysSql =
        """
        SELECT con.conrelid, con.contype,
               array_to_json(ARRAY(SELECT a.attname FROM unnest(con.conkey) WITH ORDINALITY k(attnum, ord)
                                   JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum
                                   ORDER BY k.ord))::text
        FROM pg_constraint con
        WHERE con.conrelid = ANY (@oids::text::oid[]) AND con.contype IN ('p', 'u')
        UNION ALL
        SELECT i.indrelid, 'u',
               array_to_json(ARRAY(SELECT a.attname
                                   FROM unnest((i.indkey::int2[])[0:i.indnkeyatts - 1]) WITH ORDINALITY k(attnum, ord)
                                   JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
                                   ORDER BY k.ord))::text
        FROM pg_index i
        WHERE i.indrelid = ANY (@oids::text::oid[]) AND i.indisunique AND NOT i.indisprimary
          AND i.indpred IS NULL AND i.indexprs IS NULL
          AND NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.conindid = i.indexrelid AND c.contype IN ('p', 'u', 'x'))
        """;

    /// <summary>The check constraints over one column.</summary>
    private const string ChecksSql =
        """
        SELECT con.conrelid, a.attname, pg_get_constraintdef(con.oid)
        FROM pg_constraint con
        JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = con.conkey[1]
        WHERE con.conrelid = ANY (@oids::text::oid[]) AND con.contype = 'c' AND cardinality(con.conkey) = 1
        ORDER BY con.conname
        """;

    /// <summary>The enum types of the database's own schemas, with their labels in order.</summary>
    /// <summary>
    /// Every index that refuses a duplicate, named by the constraint that owns it or else by itself: the primary key,
    /// unique constraints and unique indexes, partial and over expressions included (no columns for those).
    /// </summary>
    private const string UniqueConstraintsSql =
        """
        SELECT i.indrelid, coalesce(con.conname, ic.relname), i.indisprimary, i.indpred IS NOT NULL,
               CASE WHEN i.indexprs IS NULL
                    THEN array_to_json(ARRAY(SELECT a.attname
                                             FROM unnest((i.indkey::int2[])[0:i.indnkeyatts - 1]) WITH ORDINALITY k(attnum, ord)
                                             JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
                                             ORDER BY k.ord))::text
                    ELSE '[]' END
        FROM pg_index i
        JOIN pg_class ic ON ic.oid = i.indexrelid
        LEFT JOIN pg_constraint con ON con.conindid = i.indexrelid AND con.conrelid = i.indrelid AND con.contype IN ('p', 'u')
        WHERE i.indrelid = ANY (@oids::text::oid[]) AND i.indisunique
        """;

    private const string EnumsSql =
        """
        SELECT n.nspname, t.typname, array_to_json(array_agg(e.enumlabel ORDER BY e.enumsortorder))::text
        FROM pg_type t
        JOIN pg_enum e ON e.enumtypid = t.oid
        JOIN pg_namespace n ON n.oid = t.typnamespace
        WHERE n.nspname NOT IN ('pg_catalog', 'information_schema')
          AND NOT EXISTS (SELECT 1 FROM pg_depend d
                          WHERE d.classid = 'pg_type'::regclass AND d.objid = t.oid AND d.deptype = 'e')
          AND NOT EXISTS (SELECT 1 FROM pg_depend d
                          WHERE d.classid = 'pg_namespace'::regclass AND d.objid = n.oid AND d.deptype = 'e')
        GROUP BY n.nspname, t.typname
        ORDER BY n.nspname, t.typname
        """;

    /// <summary>A database on the same server the commands migrate and describe, dropped when disposed if it was created.</summary>
    private sealed class Scratch(PostgreSqlMigrationDatabaseTools owner, string connectionString, string name, bool created)
        : IMigrationScratchDatabase {
        public string Name => name;

        public void Redirect(IServiceCollection services) {
            ArgumentNullException.ThrowIfNull(services);
            var configure = owner.Configure;
            services.RemoveAll<NpgsqlDataSource>();
            services.RemoveAll<System.Data.Common.DbDataSource>();
            services.RemoveAll<IMigrationDatabaseTools>();
            services.RemoveAll<PostgreSqlHandedDataSource>();
            services.RemoveAll<PostgreSqlLoginConnection>();
            services.AddSingleton(sp => SqlPostgreSqlServiceCollectionExtensions.BuildDataSource(sp, connectionString, configure));
            services.AddSingleton(new PostgreSqlLoginConnection(connectionString, configure));
            // A host that passed its own data source registered it as an instance; the redirected one is built here.
            services.AddSingleton<System.Data.Common.DbDataSource>(sp => sp.GetRequiredService<NpgsqlDataSource>());
            services.AddSingleton<IMigrationDatabaseTools>(sp =>
                new PostgreSqlMigrationDatabaseTools(sp.GetRequiredService<NpgsqlDataSource>(), connectionString, configure));
        }

        public async ValueTask DisposeAsync() {
            if (!created) return;

            NpgsqlConnection.ClearAllPools();
            await owner.ExecuteOnMaintenanceAsync($"DROP DATABASE IF EXISTS {Quote(name)} WITH (FORCE)", CancellationToken.None);
        }
    }

    private Action<NpgsqlSlimDataSourceBuilder>? Configure => configure;
}
