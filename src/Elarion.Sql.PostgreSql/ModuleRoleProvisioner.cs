using Elarion.Migrations;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// Gives each stream of a migration plan the database role of its module on one migration session (ADR-0172): an
/// exclusive session provisions the roles and grants of <see cref="ModuleRolePlan"/> before the first history is touched,
/// runs each stream's history and steps under the stream's role (so the objects its steps create belong to it), hands
/// the role what the login created in the module's schema and grants the module's read surface once its steps ran,
/// shares the application's schema with the module roles at the end, and goes back to the login when it is disposed. A
/// read-only session takes on a stream's role only where it exists and the login may take it on, so it reads a history
/// as it is.
/// </summary>
/// <remarks>
/// Every statement is idempotent, so the provisioning runs on every migrate. Roles belong to the cluster, and the plan's
/// advisory lock to one database: two databases of one cluster (the tenant stores) may create or grant the same role at
/// once, so the statements on roles take a lost race as done and try again.
/// </remarks>
internal sealed class ModuleRoleProvisioner(
    NpgsqlConnection connection,
    string prefix,
    string? schema,
    string historyTableName,
    int commandTimeoutSeconds,
    bool exclusive,
    ILogger logger,
    IReadOnlyList<string>? modulesWithoutSchema = null) {
    private const int RoleStatementAttempts = 5;

    private ModuleRolePlan? _plan;
    private string? _currentRole;

    /// <summary>The role the session has set with <c>SET ROLE</c>, unquoted; <see langword="null"/> for the login.</summary>
    internal string? CurrentRole => _currentRole;

    public async Task BeginAsync(MigrationSessionPlan plan, CancellationToken cancellationToken) {
        await ResetAsync(cancellationToken);
        var login = await ScalarAsync<string>("SELECT session_user::text", cancellationToken);
        var defaultSchema = await ScalarAsync<string?>("SELECT coalesce($1::text, current_schema()::text)",
            cancellationToken, schema);
        _plan = ModuleRolePlan.Derive(prefix, login, plan, defaultSchema, historyTableName);
        if (!exclusive) return;

        await EnsureMayCreateRolesAsync(login, cancellationToken);

        foreach (var role in _plan.AllRoles.Distinct(StringComparer.Ordinal))
            await CreateRoleAsync(role, cancellationToken);
        foreach (var statement in _plan.MembershipStatements())
            await RoleStatementAsync(statement, cancellationToken);

        foreach (var statement in _plan.ApplicationSchemaStatements())
            await ExecuteAsync(statement, cancellationToken);
        if (_plan.DefaultSchema is { } defaultSchemaName)
            await TransferOwnershipAsync(defaultSchemaName, _plan.ApplicationRole, cancellationToken);
        // A module without a schema has no stream and no role: what it writes is the application's, which a host that
        // turned the boundaries on would otherwise only learn from the absence of a line.
        if (modulesWithoutSchema is { Count: > 0 })
            logger.LogInformation(
                "{Count} module(s) own no schema ({Modules}): their tables stay with the application role {Role}, so no " +
                "module boundary applies to them.", modulesWithoutSchema.Count, string.Join(", ", modulesWithoutSchema),
                _plan.ApplicationRole);

        foreach (var module in _plan.Modules.Where(static m => m.Runs)) {
            await EnsureSchemaAsync(module.Schema, cancellationToken);
            foreach (var statement in _plan.SchemaStatements(module))
                await ExecuteAsync(statement, cancellationToken);
            await TransferOwnershipAsync(module.Schema, module.Role, cancellationToken);
        }
    }

    public async Task EnterAsync(string? stream, CancellationToken cancellationToken) {
        if (_plan is null) return;

        var role = _plan.RoleOf(stream);
        if (role == _currentRole) return;

        if (!exclusive && !await MayTakeOnAsync(role, cancellationToken)) {
            await ResetAsync(cancellationToken);
            return;
        }

        await ExecuteAsync("SET ROLE " + ModuleRoleNames.Quote(role), cancellationToken);
        _currentRole = role;
    }

    public async Task CompleteAsync(string? stream, CancellationToken cancellationToken) {
        if (_plan is null || !exclusive || stream is null) return;
        if (_plan.Modules.FirstOrDefault(m => m.Stream == stream) is not { } module) return;

        // As the login, which owns them: what a code step created in the schema past the stream's role (a session or a
        // connection it resolved itself) goes to the module's role before the surface is granted, so the role owns every
        // relation it grants and the other roles hold on it what they hold on the rest of the schema.
        await ResetAsync(cancellationToken);
        await TransferOwnershipAsync(module.Schema, module.Role, cancellationToken);

        // As the module's role, which owns the relations it grants, in one transaction, so a reader never sees the
        // surface without its grant.
        await EnterAsync(stream, cancellationToken);
        var existing = await ExistingRelationsAsync(module.Schema, module.Surface, cancellationToken);
        foreach (var missing in module.Surface.Where(name => !existing.Contains(name)))
            logger.LogWarning(
                "Module stream '{Stream}' publishes {Schema}.{Relation} as its read surface, but its migrations did not " +
                "create it; nothing is granted on it.", stream, module.Schema, missing);

        await ExecuteInTransactionAsync(_plan.SurfaceStatements(module, existing), cancellationToken);
    }

    public async Task EndAsync(CancellationToken cancellationToken) {
        if (_plan is null || !exclusive) return;

        if (_plan.DefaultSchema is { } defaultSchema) {
            await EnterAsync(null, cancellationToken);
            var history = await ExistingRelationsAsync(defaultSchema, [_plan.HistoryTableName], cancellationToken);
            await ExecuteInTransactionAsync(_plan.SharedStatements(history.Count > 0), cancellationToken);
        }

        await ResetAsync(cancellationToken);
    }

    /// <summary>Goes back to the login's own role.</summary>
    public async Task ResetAsync(CancellationToken cancellationToken) {
        if (_currentRole is null) return;

        await ExecuteAsync("RESET ROLE", cancellationToken);
        _currentRole = null;
    }

    /// <summary>
    /// Drops the role of a module whose schema was dropped (<c>db drop-stream</c>): first what it owns and holds in this
    /// database (as the role itself, which may), then the role. A role that still owns objects in another database of
    /// the cluster (another tenant's store) stays, and the last store to drop the stream drops it.
    /// </summary>
    /// <returns>Whether the role was dropped.</returns>
    public async Task<bool> DropRoleAsync(string schemaName, CancellationToken cancellationToken) {
        await ResetAsync(cancellationToken);
        var role = ModuleRoleNames.Module(prefix, schemaName);
        if (!await MayTakeOnAsync(role, cancellationToken)) return false;

        var quoted = ModuleRoleNames.Quote(role);
        await ExecuteAsync("SET ROLE " + quoted, cancellationToken);
        try {
            await ExecuteAsync("DROP OWNED BY " + quoted, cancellationToken);
        }
        finally {
            await ExecuteAsync("RESET ROLE", cancellationToken);
        }

        // DROP OWNED, run as the role, leaves the privileges the login granted it on schemas the login owns (USAGE on
        // the default schema and on the other modules' schemas): the login, which granted them, takes them back.
        foreach (var granted in await SchemasGrantedToAsync(role, cancellationToken))
            await ExecuteAsync($"REVOKE ALL ON SCHEMA {ModuleRoleNames.Quote(granted)} FROM {quoted}", cancellationToken);

        // Nor does it take back what another role granted it on its relations (the application role shares the tables of
        // the application's schema with every module): each grantor, which the login may take on, takes it back.
        foreach (var grantor in await RelationsGrantedToAsync(role, cancellationToken)) {
            if (!await MayTakeOnAsync(grantor.Key, cancellationToken)) continue;

            await ExecuteAsync("SET ROLE " + ModuleRoleNames.Quote(grantor.Key), cancellationToken);
            try {
                foreach (var (sequence, relation) in grantor.Value)
                    await ExecuteAsync($"REVOKE ALL ON {(sequence ? "SEQUENCE" : "TABLE")} {relation} FROM {quoted}",
                        cancellationToken);
            }
            finally {
                await ExecuteAsync("RESET ROLE", cancellationToken);
            }
        }

        try {
            await RoleStatementAsync("DROP ROLE IF EXISTS " + quoted, cancellationToken);
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DependentObjectsStillExist) {
            logger.LogWarning(
                "Kept the role {Role} of the dropped stream in schema {Schema}: another database of the cluster still " +
                "holds objects of it ({Detail}). It is dropped with the stream's last schema.", role, schemaName,
                ex.Detail ?? ex.MessageText);
            return false;
        }
    }

    // Creating roles needs CREATEROLE (or a superuser); say so before anything else fails on it.
    private async Task EnsureMayCreateRolesAsync(string login, CancellationToken cancellationToken) {
        await using var command = new NpgsqlCommand(
            "SELECT rolsuper OR rolcreaterole FROM pg_roles WHERE rolname = session_user", connection) {
            CommandTimeout = commandTimeoutSeconds
        };
        if (await command.ExecuteScalarAsync(cancellationToken) is true) return;

        throw new MigrationException(
            $"The host gives each module a database role of its own, and the login '{login}' that " +
            "migrates may not create roles. Grant it CREATEROLE (ALTER ROLE … CREATEROLE) or migrate with a login that " +
            "has it, or leave UseModuleRoles off.");
    }

    private async Task CreateRoleAsync(string role, CancellationToken cancellationToken) {
        if (await RoleExistsAsync(role, cancellationToken)) return;

        try {
            await RoleStatementAsync($"CREATE ROLE {ModuleRoleNames.Quote(role)} NOLOGIN", cancellationToken);
            logger.LogInformation("Created the database role {Role}.", role);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DuplicateObject
                                               or PostgresErrorCodes.UniqueViolation) {
            // Another database of the cluster created it between the check and the statement.
        }
    }

    private async Task<bool> RoleExistsAsync(string role, CancellationToken cancellationToken) {
        return await ScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = $1)", cancellationToken,
            role);
    }

    // Whether the role exists and the login may take it on (a member, or a superuser).
    private async Task<bool> MayTakeOnAsync(string role, CancellationToken cancellationToken) {
        // CASE, not AND: pg_has_role fails on a role that does not exist, and AND does not promise to look left first.
        return await ScalarAsync<bool>(
            """
            SELECT CASE WHEN EXISTS (SELECT 1 FROM pg_roles WHERE rolname = $1)
                        THEN pg_has_role(session_user, $1::name, 'MEMBER') ELSE false END
            """,
            cancellationToken, role);
    }

    // A statement on a role, which another database of the cluster may run at the same moment.
    private async Task RoleStatementAsync(string statement, CancellationToken cancellationToken) {
        for (var attempt = 1;; attempt++)
            try {
                await ExecuteAsync(statement, cancellationToken);
                return;
            }
            catch (PostgresException ex) when (attempt < RoleStatementAttempts && IsConcurrentUpdate(ex)) {
                await Task.Delay(TimeSpan.FromMilliseconds(20 * attempt), cancellationToken);
            }
    }

    // "tuple concurrently updated" (an internal error), or a conflict the catalogs report as one.
    private static bool IsConcurrentUpdate(PostgresException ex) {
        return ex.SqlState switch {
            PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected
                or PostgresErrorCodes.UniqueViolation => true,
            PostgresErrorCodes.InternalError => ex.MessageText.Contains("concurrently", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private async Task EnsureSchemaAsync(string name, CancellationToken cancellationToken) {
        if (await ScalarAsync<bool>("SELECT to_regnamespace($1) IS NOT NULL", cancellationToken,
                ModuleRoleNames.Quote(name)))
            return;

        await ExecuteAsync($"CREATE SCHEMA IF NOT EXISTS {ModuleRoleNames.Quote(name)}", cancellationToken);
    }

    /// <summary>
    /// Hands the objects of <paramref name="schemaName"/> that the login owns to <paramref name="role"/>: what a migration
    /// created before the host used module roles, or a code step created past its stream's role, and nothing an extension
    /// or another role owns. A sequence that belongs to a column and an index follow their table. Runs as the login.
    /// </summary>
    private async Task TransferOwnershipAsync(string schemaName, string role, CancellationToken cancellationToken) {
        const string sql = """
                           WITH login AS (SELECT oid FROM pg_roles WHERE rolname = session_user),
                                ns AS (SELECT oid FROM pg_namespace WHERE nspname = $1)
                           SELECT CASE c.relkind WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'MATERIALIZED VIEW'
                                                 WHEN 'S' THEN 'SEQUENCE' WHEN 'f' THEN 'FOREIGN TABLE' ELSE 'TABLE' END,
                                  quote_ident(n.nspname) || '.' || quote_ident(c.relname)
                           FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                           WHERE c.relnamespace = (SELECT oid FROM ns) AND c.relowner = (SELECT oid FROM login)
                             AND c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f')
                             AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass
                                             AND d.objid = c.oid AND d.deptype IN ('e', 'a', 'i'))
                           UNION ALL
                           SELECT CASE p.prokind WHEN 'a' THEN 'AGGREGATE' ELSE 'ROUTINE' END, p.oid::regprocedure::text
                           FROM pg_proc p
                           WHERE p.pronamespace = (SELECT oid FROM ns) AND p.proowner = (SELECT oid FROM login)
                             AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_proc'::regclass
                                             AND d.objid = p.oid AND d.deptype = 'e')
                           UNION ALL
                           SELECT CASE t.typtype WHEN 'd' THEN 'DOMAIN' ELSE 'TYPE' END,
                                  quote_ident(n.nspname) || '.' || quote_ident(t.typname)
                           FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace
                           WHERE t.typnamespace = (SELECT oid FROM ns) AND t.typowner = (SELECT oid FROM login)
                             AND t.typtype IN ('c', 'd', 'e', 'r')
                             AND (t.typtype <> 'c' OR (SELECT relkind FROM pg_class WHERE oid = t.typrelid) = 'c')
                             AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_type'::regclass
                                             AND d.objid = t.oid AND d.deptype = 'e')
                           """;
        var objects = new List<(string Kind, string Name)>();
        await using (var command = new NpgsqlCommand(sql, connection) {
                         CommandTimeout = commandTimeoutSeconds,
                         Parameters = { new NpgsqlParameter<string> { TypedValue = schemaName } }
                     })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken)) {
            while (await reader.ReadAsync(cancellationToken))
                objects.Add((reader.GetString(0), reader.GetString(1)));
        }

        if (objects.Count == 0) return;

        var quoted = ModuleRoleNames.Quote(role);
        await ExecuteInTransactionAsync(
            objects.Select(o => $"ALTER {o.Kind} {o.Name} OWNER TO {quoted}"), cancellationToken);
        logger.LogInformation("Handed {Count} object(s) of schema {Schema} to the database role {Role}.",
            objects.Count, schemaName, role);
    }

    // The schemas of this database on which the role holds a privilege.
    private async Task<IReadOnlyList<string>> SchemasGrantedToAsync(string role, CancellationToken cancellationToken) {
        await using var command = new NpgsqlCommand(
            """
            SELECT DISTINCT n.nspname::text FROM pg_namespace n CROSS JOIN LATERAL aclexplode(n.nspacl) a
            WHERE a.grantee = (SELECT oid FROM pg_roles WHERE rolname = $1)
            ORDER BY 1
            """, connection) {
            CommandTimeout = commandTimeoutSeconds,
            Parameters = { new NpgsqlParameter<string> { TypedValue = role } }
        };
        var schemas = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) schemas.Add(reader.GetString(0));

        return schemas;
    }

    // The relations of this database on which the role holds a privilege, by the role that granted it.
    private async Task<IReadOnlyDictionary<string, List<(bool Sequence, string Relation)>>> RelationsGrantedToAsync(
        string role, CancellationToken cancellationToken) {
        await using var command = new NpgsqlCommand(
            """
            SELECT DISTINCT pg_get_userbyid(a.grantor)::text, c.relkind = 'S',
                   quote_ident(n.nspname) || '.' || quote_ident(c.relname)
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace CROSS JOIN LATERAL aclexplode(c.relacl) a
            WHERE a.grantee = (SELECT oid FROM pg_roles WHERE rolname = $1)
            ORDER BY 1, 3
            """, connection) {
            CommandTimeout = commandTimeoutSeconds,
            Parameters = { new NpgsqlParameter<string> { TypedValue = role } }
        };
        var byGrantor = new Dictionary<string, List<(bool, string)>>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) {
            var grantor = reader.GetString(0);
            if (!byGrantor.TryGetValue(grantor, out var relations)) byGrantor[grantor] = relations = [];
            relations.Add((reader.GetBoolean(1), reader.GetString(2)));
        }

        return byGrantor;
    }

    private async Task<IReadOnlyCollection<string>> ExistingRelationsAsync(string schemaName,
        IReadOnlyList<string> names, CancellationToken cancellationToken) {
        if (names.Count == 0) return [];

        await using var command = new NpgsqlCommand(
            """
            SELECT c.relname::text FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = $1 AND c.relname = ANY($2) AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
            """, connection) {
            CommandTimeout = commandTimeoutSeconds,
            Parameters = {
                new NpgsqlParameter<string> { TypedValue = schemaName },
                new NpgsqlParameter<string[]> { TypedValue = [.. names] }
            }
        };
        var found = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) found.Add(reader.GetString(0));

        return found;
    }

    private async Task ExecuteInTransactionAsync(IEnumerable<string> statements, CancellationToken cancellationToken) {
        var list = statements.ToList();
        if (list.Count == 0) return;

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var statement in list) {
            await using var command = new NpgsqlCommand(statement, connection, transaction)
                { CommandTimeout = commandTimeoutSeconds };
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private async Task ExecuteAsync(string statement, CancellationToken cancellationToken) {
        await using var command = new NpgsqlCommand(statement, connection) { CommandTimeout = commandTimeoutSeconds };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<T> ScalarAsync<T>(string sql, CancellationToken cancellationToken, params string?[] parameters) {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = commandTimeoutSeconds };
        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter<string?> { TypedValue = parameter });

        return (T)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
