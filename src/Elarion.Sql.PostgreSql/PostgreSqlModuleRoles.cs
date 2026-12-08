using System.Collections.Concurrent;
using Elarion.Abstractions.Modules;
using Elarion.Migrations;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// The role the SQL session takes on for the module code that runs now (ADR-0172): the role of the module whose migration
/// stream's scopes contain the type of <see cref="ModuleCode.Current"/>, by the rule that assigns a step to a stream (the
/// module's assembly under its namespace, each of its parts whole, the longest namespace winning). Code that is in no
/// module with a schema (no module code at all, the application's own code, a framework store, a module without a
/// schema) runs as the application's role, named explicitly: it never runs as the bare login, which may be a superuser
/// or own the module schemas, so it reads every module's read surface and the application's schema, never a module's
/// private tables.
/// </summary>
internal sealed class PostgreSqlModuleRoles : ISqlSessionRoles {
    private readonly IReadOnlyList<(MigrationStreamScope Scope, string Role)> _scopes;
    private readonly ConcurrentDictionary<Type, string?> _byType = new();
    private readonly string _applicationRole;

    public PostgreSqlModuleRoles(string prefix, IEnumerable<MigrationStream> streams) {
        _applicationRole = ModuleRoleNames.Quote(ModuleRoleNames.Application(prefix));
        _scopes = [
            .. streams
                .Where(static stream => stream.Schema is not null)
                .SelectMany(stream => stream.Scopes.Select(scope =>
                    (scope, ModuleRoleNames.Quote(ModuleRoleNames.Module(prefix, stream.Schema!)))))
        ];
    }

    public string CurrentRole() {
        return ModuleCode.Current is { } code && RoleOf(code) is { } role ? role : _applicationRole;
    }

    /// <summary>The quoted role of the module <paramref name="code"/> belongs to, or <see langword="null"/>.</summary>
    internal string? RoleOf(Type code) {
        return _byType.GetOrAdd(code, Resolve);
    }

    private string? Resolve(Type code) {
        var name = code.FullName ?? code.Name;
        string? best = null;
        var bestLength = int.MinValue;
        foreach (var (scope, role) in _scopes) {
            if (scope.Assembly != code.Assembly) continue;
            if (scope.Namespace is { } ns && !name.StartsWith(ns + ".", StringComparison.Ordinal)) continue;

            var length = scope.Namespace?.Length ?? -1;
            if (length <= bestLength) continue;

            best = role;
            bestLength = length;
        }

        return best;
    }
}
