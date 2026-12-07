using Elarion.Sql.PostgreSql;
using Elarion.Abstractions.Hosting;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

// The composition entry's options live beside IHostApplicationBuilder, so they are in scope wherever the host composes.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>The PostgreSQL database of the composition entry (ADR-0152).</summary>
public static class PostgreSqlElarionBuilderExtensions {
    /// <summary>
    /// Names the host's database: PostgreSQL, at <paramref name="connectionString"/>. Registers the data source and the
    /// scoped SQL session that is the unit of work of every request (ADR-0142), and every referenced package whose
    /// store lives in the database registers it on this one (the outbox, idempotency, the audit trail, the handler
    /// cache, actor snapshots). Nothing opens a connection before the first request.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="connectionString">
    /// The connection string. <see langword="null"/> is accepted so a host whose connection string is injected at run
    /// time can be built without it (the schema export builds the host and never connects); such a host refuses to
    /// start.
    /// </param>
    /// <param name="configure">Optional extra configuration of the data source builder.</param>
    /// <param name="schema">Optional schema the application lives in, applied as the connection's search path.</param>
    /// <param name="advisoryLockKey">The advisory lock key serializing concurrent migration runners.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UsePostgreSql(
        this IElarionBuilder elarion,
        string? connectionString,
        Action<NpgsqlSlimDataSourceBuilder>? configure = null,
        string? schema = null,
        long advisoryLockKey = PostgreSqlMigrationRunner.DefaultAdvisoryLockKey) {
        ArgumentNullException.ThrowIfNull(elarion);
        elarion.UseDatabase(new ElarionDatabase {
            Kind = ElarionDatabaseKind.PostgreSql,
            ConnectionString = string.IsNullOrWhiteSpace(connectionString) ? null : connectionString
        });

        if (string.IsNullOrWhiteSpace(connectionString)) {
            // Built, never connected: the start check names the missing connection string before anything resolves this.
            elarion.Services.TryAddSingleton<NpgsqlDataSource>(static _ => throw new InvalidOperationException(
                "The host names a PostgreSQL database without a connection string."));
            elarion.Services.AddProviderOverDataSource(advisoryLockKey);
            return elarion;
        }

        elarion.Services.AddElarionPostgreSql(connectionString, configure, schema, advisoryLockKey);
        return elarion;
    }
}
