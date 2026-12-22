using Elarion.Hosting;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// The database roles of a migration plan and the grants between them (ADR-0172), derived from the plan alone: every
/// stream with a schema has a module role, and the application has one role for its own stream and the framework's
/// stores. A module role owns its schema's objects and may do anything there; every other role of the plan gets
/// <c>USAGE</c> on the schema and <c>SELECT</c> on the relations of its read surface, nothing else. A stream the plan no
/// longer has (a removed module) is not in it: its role and grants stay as they were until <c>db drop-stream</c>.
/// </summary>
internal sealed class ModuleRolePlan {
    private ModuleRolePlan(string login, string applicationRole, IReadOnlyList<ModuleRole> modules, string? defaultSchema,
        string historyTableName) {
        Login = login;
        ApplicationRole = applicationRole;
        Modules = modules;
        DefaultSchema = defaultSchema;
        HistoryTableName = historyTableName;
    }

    /// <summary>The login the roles are granted to, unquoted.</summary>
    public string Login { get; }

    /// <summary>The application's role, unquoted.</summary>
    public string ApplicationRole { get; }

    /// <summary>The module roles, one per stream with a schema, in the plan's run order.</summary>
    public IReadOnlyList<ModuleRole> Modules { get; }

    /// <summary>The schema the application's stream and the framework's stores live in; <see langword="null"/> when unknown.</summary>
    public string? DefaultSchema { get; }

    /// <summary>The name of the application stream's history table.</summary>
    public string HistoryTableName { get; }

    /// <summary>Every role of the plan: the application's, then each module's.</summary>
    public IEnumerable<string> AllRoles => Modules.Select(static m => m.Role).Prepend(ApplicationRole);

    /// <summary>Derives the roles of <paramref name="plan"/>.</summary>
    public static ModuleRolePlan Derive(string prefix, string login, MigrationSessionPlan plan, string? defaultSchema,
        string historyTableName) {
        var modules = plan.Streams
            .Where(static stream => stream.Name is not null && stream.Schema is not null)
            .Select(stream => new ModuleRole(
                stream.Name!,
                stream.Schema!,
                ModuleRoleNames.Module(prefix, stream.Schema!),
                SurfaceIn(stream.Schema!, stream.ReadSurface),
                stream.Runs))
            .ToList();
        return new ModuleRolePlan(login, ModuleRoleNames.Application(prefix), modules, defaultSchema, historyTableName);
    }

    /// <summary>
    /// The composed modules that declare no schema, by name, as the generated composition describes them: they have no
    /// stream and no role, so what they write is the application role's. Empty for a host composed without the entry.
    /// </summary>
    public static IReadOnlyList<string> ModulesWithoutSchema(IServiceProvider services) {
        return services.GetService<ElarionCompositionDescription>() is { } composition
            ? [.. composition.Modules.Where(static module => module.Schema is null).Select(static module => module.Name)]
            : [];
    }

    /// <summary>The role a stream's history and steps run as: its module's, or the application's.</summary>
    public string RoleOf(string? stream) {
        return stream is not null && Modules.FirstOrDefault(m => m.Stream == stream) is { } module
            ? module.Role
            : ApplicationRole;
    }

    /// <summary>Every role of the plan but <paramref name="module"/>'s: those that may read its surface.</summary>
    public IReadOnlyList<string> ReadersOf(ModuleRole module) {
        return [.. AllRoles.Where(role => role != module.Role).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The membership of the login in each role: the login inherits every role and may <c>SET ROLE</c> to each, so a
    /// statement that sets no role runs with the privileges of every module and of the application (ADR-0248), and the
    /// login can hand a role the objects it created in the role's schema. The same statement changes a membership that
    /// did not inherit, so a database migrated before keeps its roles and its login inherits them from then on. The
    /// grant's <c>INHERIT</c> and <c>SET</c> options need PostgreSQL 16, the minimum (ADR-0177).
    /// </summary>
    public IEnumerable<string> MembershipStatements() {
        var login = ModuleRoleNames.Quote(Login);
        foreach (var role in AllRoles.Distinct(StringComparer.Ordinal))
            yield return $"GRANT {ModuleRoleNames.Quote(role)} TO {login} WITH INHERIT TRUE, SET TRUE";
    }

    /// <summary>
    /// What a running module's schema grants, run as the login, which owns the schema: everything to the module's role,
    /// <c>USAGE</c> to every other role of the plan.
    /// </summary>
    public IEnumerable<string> SchemaStatements(ModuleRole module) {
        var schema = ModuleRoleNames.Quote(module.Schema);
        yield return $"GRANT USAGE, CREATE ON SCHEMA {schema} TO {ModuleRoleNames.Quote(module.Role)}";
        var readers = ReadersOf(module);
        if (readers.Count > 0)
            yield return $"GRANT USAGE ON SCHEMA {schema} TO {QuoteAll(readers)}";
    }

    /// <summary>
    /// The read surface of a module, run as the module's role, which owns its relations, in one transaction: every other
    /// role loses whatever it held on the schema's relations, then gets <c>SELECT</c> on the surface relations that exist.
    /// A relation that left the surface is revoked that way.
    /// </summary>
    public IEnumerable<string> SurfaceStatements(ModuleRole module, IReadOnlyCollection<string> existingSurface) {
        var readers = ReadersOf(module);
        if (readers.Count == 0) yield break;

        var schema = ModuleRoleNames.Quote(module.Schema);
        var to = QuoteAll(readers);
        yield return $"REVOKE ALL ON ALL TABLES IN SCHEMA {schema} FROM {to}";
        yield return $"REVOKE ALL ON ALL SEQUENCES IN SCHEMA {schema} FROM {to}";
        var surface = module.Surface.Where(existingSurface.Contains).ToList();
        if (surface.Count > 0)
            yield return
                $"GRANT SELECT ON {string.Join(", ", surface.Select(r => $"{schema}.{ModuleRoleNames.Quote(r)}"))} TO {to}";
    }

    /// <summary>
    /// What the application's schema grants the application's role, run as the login: everything, as the owner of the
    /// application's stream and the framework's stores.
    /// </summary>
    public IEnumerable<string> ApplicationSchemaStatements() {
        if (DefaultSchema is null) yield break;

        var schema = ModuleRoleNames.Quote(DefaultSchema);
        yield return $"GRANT USAGE, CREATE ON SCHEMA {schema} TO {ModuleRoleNames.Quote(ApplicationRole)}";
        if (Modules.Count > 0)
            yield return $"GRANT USAGE ON SCHEMA {schema} TO {QuoteAll(Modules.Select(static m => m.Role))}";
    }

    /// <summary>
    /// What the application's role shares with the module roles, run as the application's role, which owns the objects:
    /// the framework's stores are written in every module's transaction (the outbox, the idempotency record, the audit
    /// trail), so every module may read and write the tables of the application's schema and use its sequences, those
    /// created later included; the application stream's history stays the application's.
    /// </summary>
    public IEnumerable<string> SharedStatements(bool historyExists) {
        if (DefaultSchema is null || Modules.Count == 0) yield break;

        var schema = ModuleRoleNames.Quote(DefaultSchema);
        var application = ModuleRoleNames.Quote(ApplicationRole);
        var modules = QuoteAll(Modules.Select(static m => m.Role));
        yield return $"GRANT SELECT, INSERT, UPDATE, DELETE, REFERENCES ON ALL TABLES IN SCHEMA {schema} TO {modules}";
        yield return $"GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA {schema} TO {modules}";
        yield return $"ALTER DEFAULT PRIVILEGES FOR ROLE {application} IN SCHEMA {schema} "
                     + $"GRANT SELECT, INSERT, UPDATE, DELETE, REFERENCES ON TABLES TO {modules}";
        yield return $"ALTER DEFAULT PRIVILEGES FOR ROLE {application} IN SCHEMA {schema} "
                     + $"GRANT USAGE, SELECT, UPDATE ON SEQUENCES TO {modules}";
        if (historyExists)
            yield return $"REVOKE ALL ON TABLE {schema}.{ModuleRoleNames.Quote(HistoryTableName)} FROM {modules}";
    }

    private static string QuoteAll(IEnumerable<string> roles) {
        return string.Join(", ", roles.Distinct(StringComparer.Ordinal).Select(ModuleRoleNames.Quote));
    }

    // The relation names of the surface that lie in the module's own schema; [ReadSurface] names them schema.name.
    private static IReadOnlyList<string> SurfaceIn(string schema, IReadOnlyList<string> surface) {
        var names = new List<string>();
        foreach (var qualified in surface) {
            var dot = qualified.IndexOf('.', StringComparison.Ordinal);
            if (dot <= 0 || dot == qualified.Length - 1) continue;
            if (!string.Equals(qualified[..dot], schema, StringComparison.Ordinal)) continue;

            var name = qualified[(dot + 1)..];
            if (!names.Contains(name, StringComparer.Ordinal)) names.Add(name);
        }

        return names;
    }
}

/// <summary>A module's role in a <see cref="ModuleRolePlan"/>.</summary>
/// <param name="Stream">The module's stream name.</param>
/// <param name="Schema">The module's schema.</param>
/// <param name="Role">The role, unquoted.</param>
/// <param name="Surface">The names of the relations of its read surface, in its schema.</param>
/// <param name="Runs">Whether this operation runs the stream on this database, so its schema is here.</param>
internal sealed record ModuleRole(string Stream, string Schema, string Role, IReadOnlyList<string> Surface, bool Runs);
