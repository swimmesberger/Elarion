using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Agents.Independent.Migrations;
using Elarion.AppPasswords;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Elarion.Agents.Independent;

/// <summary>Registers the independent agents, only on a host that turned them on (FR-010).</summary>
internal static class IndependentAgentsRegistration {
    public static void Add(IServiceCollection services) {
        if (services.Any(static d => d.ServiceType == typeof(AgentTaskQueue))) return;

        services.ConfigureElarionJson(static json => json.TypeInfoResolvers.Add(IndependentAgentsJsonContext.Default));
        services.AddElarionQueues();
        services.AddElarionAppPasswords();
        services.AddElarionPostgreSqlAppPasswords();
        services.AddSingleton<AgentTaskQueue>();
        services.AddSingleton<IQueueHandlerSource>(static sp => sp.GetRequiredService<AgentTaskQueue>());
        services.AddScoped<AgentAccounts>();
        services.AddScoped<AgentTaskMessages>();
        services.AddScoped<AgentTaskStore>();
        services.AddScoped<AgentTaskConversations>();
        services.AddScoped<AgentTaskRunner>();
        services.AddScoped<IndependentAgentBrowser>();
        services.AddScoped<AgentTaskBrowser>();
        services.AddScoped<AgentScheduleRunner>();
        services.AddSingleton<AgentTaskUpkeep>();
        services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<AgentTaskUpkeep>());
        services.TryAddScoped<IAgentOccasions, SqlAgentOccasions>();
        services.AddScoped(static sp => new IndependentAgents(sp, sp.GetRequiredService<ISqlSession>(),
            sp.GetRequiredService<IUnitOfWork>(), sp.GetRequiredService<AgentTaskStore>(),
            sp.GetRequiredService<AgentTaskMessages>(), sp.GetRequiredService<IServiceAccounts>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetService<ICurrentUser>(), sp.GetService<IAuditScope>()));
        StoreDatabase.AddStream(services, AgentTaskMigrations.Stream);
        services.AddCodeMigration<AgentTaskTablesMigration>();
    }
}
