using Elarion.Abstractions.Agents;
using Elarion.Agents.PostgreSql;
using Elarion.Agents.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Wires the durable agent session store on the SQL session (ADR-0145, ADR-0207).</summary>
public static class AgentsPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Registers the durable <see cref="IAgentSessionStore"/> and its migration stream <c>Elarion.Agents</c>, which
    /// creates <c>elarion_agent_sessions</c> and <c>elarion_agent_session_files</c>. A host gets it from
    /// <c>builder.AddElarion()</c> when it references the package and names a PostgreSQL database.
    /// </summary>
    /// <remarks>
    /// The host registers its PostgreSQL database for the SQL session (<c>AddElarionPostgreSql</c>) and runs the
    /// migration plan (<c>AddElarionMigrations</c>). The store works on a session of its own per call, outside the
    /// request's unit of work. Safe to call twice.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlAgentSessions(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.RemoveAll<IAgentSessionStore>();
        services.AddSingleton<IAgentSessionStore, PostgreSqlAgentSessionStore>();
        StoreDatabase.AddStream(services, AgentMigrations.Stream);
        services.AddCodeMigration<AgentSessionTablesMigration>();
        services.AddCodeMigration<AgentSessionAccessModeMigration>();
        services.AddCodeMigration<AgentSessionWithoutTenantMigration>();
        return services;
    }
}
