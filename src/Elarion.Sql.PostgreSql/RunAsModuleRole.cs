using System.Text;
using Elarion.Hosting;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// A host that runs as one module (<see cref="PostgreSqlModuleRoleOptions.RunAs"/>, ADR-0248): every connection of the
/// data sources the framework builds starts with the module's role, as the start-up option <c>-c role=…</c>. PostgreSQL
/// then checks each statement as though the role had logged in, and the pool's reset (<c>DISCARD ALL</c>, <c>RESET
/// ROLE</c>) returns a connection to its start-up role, so nothing is set per statement or per rent. The migration
/// database connects by the connection string without the option, as the login, because <c>db migrate</c> creates the
/// role a connection with the option cannot open without. The services of a database command do not serve
/// (<see cref="DatabaseCommandServices"/>), so they do not run as the module: their connections carry no start-up role,
/// and a command runs as on a host that runs as no module.
/// </summary>
internal static class RunAsModuleRole {
    /// <summary>
    /// The module <paramref name="services"/> run as, or <see langword="null"/>: the host runs as no module, or the
    /// services run a database command, which does not serve.
    /// </summary>
    public static string? Module(IServiceProvider services) {
        return services.GetService<DatabaseCommandServices>() is null
            ? services.GetService<PostgreSqlModuleRoleOptions>()?.RunAs
            : null;
    }

    /// <summary>
    /// The role every connection over <paramref name="connectionString"/> starts with, or <see langword="null"/> when
    /// the host runs as no module.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <see cref="PostgreSqlModuleRoleOptions.RunAs"/> names no composed module with a schema, or the role prefix cannot
    /// be resolved.
    /// </exception>
    public static string? Role(IServiceProvider services, string connectionString) {
        if (Module(services) is not { } module) return null;

        var options = services.GetRequiredService<PostgreSqlModuleRoleOptions>();
        var schema = SchemaOf(services, module, out var gap);
        return schema is null
            ? throw new InvalidOperationException(gap)
            : ModuleRoleNames.Module(options.ResolvePrefix(connectionString), schema);
    }

    /// <summary>
    /// What stops a host that runs as a module at start, in one sentence, or <see langword="null"/>: the module is not
    /// composed or declares no schema (spec 0089, FR-015), or the data source is one the application built itself
    /// (FR-016). Builds no connection.
    /// </summary>
    public static string? Gap(IServiceProvider services) {
        if (Module(services) is not { } module) return null;
        if (SchemaOf(services, module, out var gap) is null) return gap;

        // A data source handed to AddElarionPostgreSql is the one the host uses unless a redirect replaced it with one the
        // framework builds (a test database): the registration that wins decides.
        return PostgreSqlHandedDataSource.IsUsed(services, services.GetService<NpgsqlDataSource>())
            ? HandedDataSource(module)
            : null;
    }

    /// <summary>The sentence of a host that runs as a module over a data source the application built itself.</summary>
    public static string HandedDataSource(string module) {
        return $"UseModuleRoles runs the host as module '{module}', and the application handed AddElarionPostgreSql a " +
               "data source it built itself. The module's role is set on the connections of a data source the framework " +
               "builds: pass the connection string to UsePostgreSql or AddElarionPostgreSql, and configure the builder " +
               "through their configure argument.";
    }

    /// <summary>
    /// <paramref name="options"/>, the start-up options the application set, followed by <c>-c role=…</c>. PostgreSQL
    /// splits the options at any whitespace a backslash does not escape, so every whitespace character and a backslash in
    /// the role's name are escaped with a backslash.
    /// </summary>
    public static string WithRole(string? options, string role) {
        var escaped = new StringBuilder(role.Length + 8);
        foreach (var c in role) {
            if (char.IsWhiteSpace(c) || c == '\\') escaped.Append('\\');
            escaped.Append(c);
        }

        var option = "-c role=" + escaped;
        return string.IsNullOrWhiteSpace(options) ? option : options.TrimEnd() + " " + option;
    }

    /// <summary>
    /// Adds the role of <see cref="PostgreSqlModuleRoleOptions.RunAs"/> to the start-up options of
    /// <paramref name="connectionString"/>; leaves it as it is when the host runs as no module.
    /// </summary>
    public static void Apply(IServiceProvider services, NpgsqlConnectionStringBuilder connectionString) {
        if (Role(services, connectionString.ConnectionString) is { } role)
            connectionString.Options = WithRole(connectionString.Options, role);
    }

    // The schema of the composed module named module, as the generated composition describes it; null with the sentence
    // that says why there is none.
    private static string? SchemaOf(IServiceProvider services, string module, out string gap) {
        var composed = services.GetService<ElarionCompositionDescription>()?.Modules ?? [];
        var match = composed.FirstOrDefault(m => string.Equals(m.Name, module, StringComparison.Ordinal));
        if (match is null) {
            gap = $"UseModuleRoles runs the host as module '{module}', and the host composes no module of that name" +
                  (composed.Count == 0
                      ? "."
                      : $"; it composes {string.Join(", ", composed.Select(static m => m.Name).Order(StringComparer.Ordinal))}.");
            return null;
        }

        if (match.Schema is null) {
            gap = $"UseModuleRoles runs the host as module '{module}', which declares no schema and so has no role: " +
                  $"declare one ([AppModule(\"{module}\", Schema = \"…\")]) or run the host as a module that has one.";
            return null;
        }

        gap = "";
        return match.Schema;
    }
}

/// <summary>
/// The data source an application handed to <c>AddElarionPostgreSql</c>, kept so that a host that runs as a module can
/// tell it from one the framework built (spec 0089, FR-016).
/// </summary>
internal sealed record PostgreSqlHandedDataSource(NpgsqlDataSource DataSource) {
    /// <summary>
    /// Whether <paramref name="dataSource"/>, the data source <paramref name="services"/> use, is the one the
    /// application handed over: the registration that wins decides, since a redirect (a test database, a scratch
    /// database) replaces it with one the framework builds.
    /// </summary>
    public static bool IsUsed(IServiceProvider services, NpgsqlDataSource? dataSource) {
        return services.GetService<PostgreSqlHandedDataSource>() is { } handed
               && ReferenceEquals(handed.DataSource, dataSource);
    }
}

/// <summary>
/// The connection string the framework builds the application's data source from, with its password and without a
/// start-up role: what the migration database of a host that runs as a module connects with, as the login (spec 0089,
/// FR-014), and its wait at the start, which comes before the migrations create the role (ADR-0272). A class, not a
/// record, so that nothing prints it: its <see cref="ToString"/> names the type alone.
/// </summary>
internal sealed class PostgreSqlLoginConnection(string connectionString, Action<NpgsqlSlimDataSourceBuilder>? configure) {
    /// <summary>The connection string, password included; read only to connect.</summary>
    public string ConnectionString => connectionString;

    /// <summary>
    /// A data source the caller disposes, built as the application's but without the start-up role. It has the
    /// application's own configuration, which may hold what the server asks for, such as a password provider.
    /// </summary>
    public NpgsqlDataSource BuildDataSource(IServiceProvider services) {
        return SqlPostgreSqlServiceCollectionExtensions.BuildDataSource(services, connectionString, configure, asLogin: true);
    }

    /// <inheritdoc />
    public override string ToString() {
        return nameof(PostgreSqlLoginConnection);
    }
}
