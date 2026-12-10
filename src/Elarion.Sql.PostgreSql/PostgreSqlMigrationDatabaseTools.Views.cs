using Npgsql;

namespace Elarion.Sql.PostgreSql;

internal sealed partial class PostgreSqlMigrationDatabaseTools {
    /// <summary>
    /// The nullability of the columns of views and materialized views, derived from their plans (ADR-0178), and of the
    /// tables they read, as declared; each relation is read from <c>pg_catalog</c> and each view planned once. A view is
    /// planned as <c>SELECT * FROM</c> it, so that the planner expands it and every view it reads; a materialized view,
    /// which the planner scans as a table, as <c>SELECT * FROM (</c> its definition <c>)</c>, and the materialized views
    /// its definition scans by their own derivation. The commands run on <paramref name="connection"/> one after another,
    /// never while a reader of it is open.
    /// </summary>
    private sealed class ViewNullability(NpgsqlConnection connection) {
        private readonly Dictionary<(string Schema, string Name), Relation?> _relations = [];

        /// <summary>
        /// Each column of the relation by name: as a table declares it, as a view's plan proves it, or
        /// <see langword="null"/> when that is not known; <see langword="null"/> for a relation that does not exist.
        /// </summary>
        public async Task<IReadOnlyDictionary<string, bool?>?> ColumnsAsync(string schema, string name,
            CancellationToken cancellationToken) {
            var relation = await RelationAsync(schema, name, cancellationToken);
            if (relation is null) return null;
            if (relation.Kind is not ('v' or 'm')) return relation.Declared;

            if (relation.Derived is { } derived) return derived;
            // A view that reads itself through materialized views is not known, rather than planned forever.
            if (relation.Deriving) return relation.Columns.ToDictionary(c => c, _ => (bool?)null, StringComparer.Ordinal);

            relation.Deriving = true;
            relation.Derived = await DeriveAsync(schema, name, relation, cancellationToken);
            relation.Deriving = false;
            return relation.Derived;
        }

        private async Task<Dictionary<string, bool?>> DeriveAsync(string schema, string name, Relation relation,
            CancellationToken cancellationToken) {
            var unknown = relation.Columns.ToDictionary(c => c, _ => (bool?)null, StringComparer.Ordinal);
            var query = relation.Kind == 'v'
                ? $"SELECT * FROM {Quote(schema)}.{Quote(name)}"
                : relation.Definition is { } definition
                    ? $"SELECT * FROM ({definition.Trim().TrimEnd(';')}) AS elarion_view"
                    : null;
            if (query is null) return unknown;

            string? planJson;
            try {
                await using var command = new NpgsqlCommand("EXPLAIN (VERBOSE, FORMAT JSON) " + query, connection);
                planJson = await command.ExecuteScalarAsync(cancellationToken) as string;
            }
            catch (PostgresException) {
                return unknown;
            }

            if (planJson is null) return unknown;

            // The subqueries the plan may keep are named by the rules of the view and of the views it reads, and the
            // outermost by the relation itself (ADR-0183).
            var subqueries = await SubqueriesAsync(schema, name, cancellationToken);
            Add(subqueries, relation.Kind == 'v' ? name : "elarion_view", relation.Columns);
            var columns = await PlanAsync(planJson, relation.Columns.Count, cancellationToken, subqueries);
            return relation.Columns.Select((column, i) => (column, columns[i]))
                .ToDictionary(c => c.column, c => c.Item2, StringComparer.Ordinal);
        }

        /// <summary>
        /// The nullability of the first <paramref name="count"/> output columns of a plan (<see cref="PostgreSqlPlanNullability"/>),
        /// each column it reads as it is answered by its relation.
        /// </summary>
        public async Task<bool?[]> PlanAsync(string planJson, int count, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyList<string>>>? subqueries = null) {
            if (PostgreSqlPlanNullability.Parse(planJson, subqueries) is not { } plan) return new bool?[count];

            var scanned = new Dictionary<(string, string), IReadOnlyDictionary<string, bool?>?>();
            foreach (var (schema, name) in plan.Relations)
                scanned[(schema, name)] = await ColumnsAsync(schema, name, cancellationToken);

            return plan.Columns(count, (schema, name, column) =>
                scanned.GetValueOrDefault((schema, name)) is { } known ? known.GetValueOrDefault(column) : null);
        }

        /// <summary>
        /// The column names of every subquery the plan of the relation may keep, by alias: each range table entry of the
        /// rewrite rule of the relation and of every view it reads, read off the rules' node trees (<c>:eref</c>).
        /// </summary>
        private async Task<Dictionary<string, IReadOnlyList<IReadOnlyList<string>>>> SubqueriesAsync(string schema,
            string name, CancellationToken cancellationToken) {
            var subqueries = new Dictionary<string, IReadOnlyList<IReadOnlyList<string>>>(StringComparer.Ordinal);
            try {
                await using var command = new NpgsqlCommand(RulesSql, connection);
                command.Parameters.Add(new NpgsqlParameter { ParameterName = "schema", Value = schema });
                command.Parameters.Add(new NpgsqlParameter { ParameterName = "name", Value = name });
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    foreach (var (alias, columns) in PostgreSqlRuleAliases.Read(reader.GetString(0)))
                        Add(subqueries, alias, columns);
            }
            catch (PostgresException) {
                // Without the rules every kept subquery stays unknown.
            }

            return subqueries;
        }

        private static void Add(Dictionary<string, IReadOnlyList<IReadOnlyList<string>>> subqueries, string alias,
            IReadOnlyList<string> columns) {
            subqueries[alias] = subqueries.TryGetValue(alias, out var known) ? [.. known, columns] : [columns];
        }

        /// <summary>
        /// The rewrite rule of a view or materialized view and of every view it reads, views over views followed; a
        /// materialized view it reads is scanned as a table, so its rule is not read.
        /// </summary>
        private const string RulesSql =
            """
            WITH RECURSIVE relations(oid) AS (
                SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = @schema AND c.relname = @name
                UNION
                SELECT d.refobjid
                FROM relations v
                JOIN pg_rewrite r ON r.ev_class = v.oid
                JOIN pg_depend d ON d.classid = 'pg_rewrite'::regclass AND d.objid = r.oid
                                AND d.refclassid = 'pg_class'::regclass AND d.refobjid <> v.oid
                JOIN pg_class rc ON rc.oid = d.refobjid AND rc.relkind = 'v'
            )
            SELECT r.ev_action::text FROM relations v JOIN pg_rewrite r ON r.ev_class = v.oid AND r.rulename = '_RETURN'
            """;

        private async Task<Relation?> RelationAsync(string schema, string name, CancellationToken cancellationToken) {
            if (_relations.TryGetValue((schema, name), out var cached)) return cached;

            Relation? relation = null;
            await using (var command = new NpgsqlCommand(RelationSql, connection)) {
                command.Parameters.Add(new NpgsqlParameter { ParameterName = "schema", Value = schema });
                command.Parameters.Add(new NpgsqlParameter { ParameterName = "name", Value = name });
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) {
                    relation ??= new Relation(reader.GetChar(0), reader.IsDBNull(3) ? null : reader.GetString(3));
                    relation.Columns.Add(reader.GetString(1));
                    relation.Declared[reader.GetString(1)] = reader.GetBoolean(2);
                }
            }

            _relations[(schema, name)] = relation;
            return relation;
        }

        /// <summary>A relation's columns in order, whether each accepts NULL (a domain's NOT NULL counted), and a materialized view's definition.</summary>
        private const string RelationSql =
            """
            SELECT c.relkind, a.attname, NOT a.attnotnull AND NOT (t.typtype = 'd' AND t.typnotnull),
                   CASE WHEN c.relkind = 'm' THEN pg_get_viewdef(c.oid) END
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            JOIN pg_type t ON t.oid = a.atttypid
            WHERE n.nspname = @schema AND c.relname = @name
            ORDER BY a.attnum
            """;

        private sealed class Relation(char kind, string? definition) {
            public char Kind { get; } = kind;

            public string? Definition { get; } = definition;

            public List<string> Columns { get; } = [];

            public Dictionary<string, bool?> Declared { get; } = new(StringComparer.Ordinal);

            public Dictionary<string, bool?>? Derived { get; set; }

            public bool Deriving { get; set; }
        }
    }
}
