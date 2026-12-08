using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// How a PostgreSQL host enforces its module boundaries in the database (ADR-0172), set with
/// <c>UsePostgreSql(…).EnforceModuleBoundaries(…)</c>.
/// </summary>
public sealed class PostgreSqlModuleBoundaryOptions {
    /// <summary>
    /// What the names of the application's roles start with: <c>{prefix}_{schema}</c> for a module, <c>{prefix}$app</c>
    /// for the application. <see langword="null"/>, the default, takes the login of the connection string
    /// (<c>Username</c>), so two applications with their own logins on one server never share a role. Set it when the
    /// connection string names no login (the login comes from the environment), or when the login that migrates is not
    /// the login that serves: both must then use the same prefix, and the serving login needs the roles granted.
    /// </summary>
    public string? RolePrefix { get; set; }

    /// <summary>The prefix for a database reached through <paramref name="connectionString"/>.</summary>
    /// <exception cref="InvalidOperationException">No prefix is set and the connection string names no login.</exception>
    internal string ResolvePrefix(string connectionString) {
        var prefix = RolePrefix ?? new NpgsqlConnectionStringBuilder(connectionString).Username;
        return string.IsNullOrWhiteSpace(prefix)
            ? throw new InvalidOperationException(
                "EnforceModuleBoundaries names its roles after the login of the connection string, which names none; " +
                "set PostgreSqlModuleBoundaryOptions.RolePrefix.")
            : prefix;
    }
}
