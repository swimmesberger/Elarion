using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// How a PostgreSQL host names the database roles of its modules (ADR-0172, ADR-0248), set with
/// <c>UsePostgreSql(…).UseModuleRoles(…)</c>.
/// </summary>
public sealed class PostgreSqlModuleRoleOptions {
    /// <summary>
    /// What the names of the application's roles start with: <c>{prefix}_{schema}</c> for a module, <c>{prefix}$app</c>
    /// for the application. <see langword="null"/>, the default, takes the login of the connection string
    /// (<c>Username</c>), so two applications with their own logins on one server never share a role. Set it when the
    /// connection string names no login (the login comes from the environment), or when the login that migrates is not
    /// the login that serves: both must then use the same prefix, and the serving login needs the roles granted.
    /// </summary>
    public string? RolePrefix { get; set; }

    /// <summary>
    /// The module the host runs as, by its name as <c>[AppModule("Name")]</c> declares it; <see langword="null"/>, the
    /// default, runs the host as the login. Every connection of the application's database, and of each tenant's store,
    /// then starts with that module's role (the start-up option <c>-c role=…</c>), so the database refuses whatever lies
    /// outside the module: another module's private relations, with SQLSTATE <c>42501</c>, whatever the login may do.
    /// The module's own schema, the read surfaces it may read and the framework's stores stay open to it. For a module's
    /// own test host, the reference host of a packaged module, or a process that serves one module.
    /// </summary>
    /// <remarks>
    /// The role exists once <c>db migrate</c> ran, which connects as the login, as <c>db drop-stream</c> does. The host
    /// refuses to start when the name is no composed module with a schema, or when the application handed
    /// <c>AddElarionPostgreSql</c> a data source of its own: the role is set on the data source the framework builds.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.AddElarion(elarion =&gt; elarion
    ///     .UsePostgreSql(builder.Configuration.GetConnectionString("app"))
    ///     .UseModuleRoles(roles =&gt; roles.RunAs = "Statistics"));
    /// </code>
    /// </example>
    public string? RunAs { get; set; }

    /// <summary>The prefix for a database reached through <paramref name="connectionString"/>.</summary>
    /// <exception cref="InvalidOperationException">No prefix is set and the connection string names no login.</exception>
    internal string ResolvePrefix(string connectionString) {
        var prefix = RolePrefix ?? new NpgsqlConnectionStringBuilder(connectionString).Username;
        return string.IsNullOrWhiteSpace(prefix)
            ? throw new InvalidOperationException(
                "UseModuleRoles names its roles after the login of the connection string, which names none; " +
                "set PostgreSqlModuleRoleOptions.RolePrefix.")
            : prefix;
    }
}
