using System.Security.Claims;
using Elarion.Abstractions.Authorization;
using Elarion.Agents.Independent.Operations;
using Elarion.AppPasswords;
using Elarion.Sql;

namespace Elarion.Agents.Independent;

/// <summary>How many tasks an agent has.</summary>
[SqlRecord]
internal sealed partial record AgentTaskCounts {
    /// <summary>The agent.</summary>
    public required Guid ServiceAccountId { get; init; }

    /// <summary>Those that started in the last 24 hours.</summary>
    public required long Started { get; init; }

    /// <summary>Those that wait.</summary>
    public required long Waiting { get; init; }

    /// <summary>Those that run.</summary>
    public required long Running { get; init; }
}

/// <summary>What the operations read of the agents (spec 0167, FR-049, FR-050).</summary>
internal sealed class IndependentAgentBrowser(
    ISqlSession session,
    IServiceAccounts accounts,
    AgentAccounts rights,
    AgentToolCatalog catalog,
    AgentsOptions options,
    TimeProvider time,
    IServiceProvider services) {
    /// <summary>
    /// The accounts that are agents of this store or can become one. In a host with several stores the people of one see only its
    /// agents: the accounts are those of all (ADR-0329).
    /// </summary>
    public async ValueTask<IndependentAgentList> ListAsync(CancellationToken ct) {
        var limits = options.Independent!.Limits;
        var purposes = await PurposesAsync(ct).ConfigureAwait(false);
        var everyAccount = AgentStore.MayGiveFirstPurpose(services);
        var counts = (await session.QueryAsync<AgentTaskCounts>(
                $"""
                 SELECT service_account_id, count(*) FILTER (WHERE started_at > {time.GetUtcNow() - TimeSpan.FromDays(1)}) AS started,
                     count(*) FILTER (WHERE state = {AgentTaskStates.Waiting}) AS waiting,
                     count(*) FILTER (WHERE state = {AgentTaskStates.Running}) AS running
                 FROM elarion_agent_tasks
                 WHERE ended_at IS NULL OR started_at > {time.GetUtcNow() - TimeSpan.FromDays(1)}
                 GROUP BY service_account_id
                 """, ct).ConfigureAwait(false))
            .ToDictionary(static count => count.ServiceAccountId);
        var tools = catalog.For(new AgentDefinition { Name = AgentTaskRunner.DefinitionName, Tools = options.Independent.Tools });

        var agents = new List<IndependentAgentView>();
        foreach (var account in await accounts.ListAsync(ct).ConfigureAwait(false)) {
            var purpose = purposes.GetValueOrDefault(account.Id);
            if (account.AllowsAppPasswords || (purpose is null && !everyAccount)) continue;

            var principal = await rights.DescribeAsync(account, ct).ConfigureAwait(false);
            var held = await HeldAsync(principal).ConfigureAwait(false);
            var count = counts.GetValueOrDefault(account.Id);
            agents.Add(new IndependentAgentView {
                ServiceAccountId = account.Id, Name = account.Name, Description = account.Description, IsOn = purpose?.IsOn ?? false,
                Hindrance = !rights.Enabled ? IndependentAgentHindrance.Configuration
                    : account.DisabledAt is not null ? IndependentAgentHindrance.AccountDisabled
                    : string.IsNullOrWhiteSpace(purpose?.Instructions) ? IndependentAgentHindrance.NoInstructions : null,
                ResponsibleUserId = purpose?.ResponsibleUserId, OnSince = purpose?.OnSince, Version = purpose?.Version ?? 0,
                Instructions = purpose?.Instructions ?? "", Schedule = purpose?.Schedule, NextRunAt = purpose?.NextAt,
                MutedOccasions = purpose?.MutedOccasions ?? [],
                Occasions = [
                    .. options.Independent.Occasions.Select(occasion => new HeardOccasionView {
                        Name = occasion.Name, Title = occasion.Title, Permission = occasion.Permission,
                        HoldsPermission = held.Contains(occasion.Permission),
                        IsMuted = purpose?.MutedOccasions.Contains(occasion.Name) ?? false
                    })
                ],
                Operations = [.. (await rights.OfferedAsync(principal, tools, ct).ConfigureAwait(false)).Select(static tool => tool.Operation)],
                TasksStartedInDay = (int)(count?.Started ?? 0), WaitingTasks = (int)(count?.Waiting ?? 0),
                RunningTasks = (int)(count?.Running ?? 0)
            });
        }

        return new IndependentAgentList {
            Agents = agents,
            Limits = new IndependentAgentLimitsView {
                TasksPerDay = limits.TasksPerDay, TasksPerKeyAndDay = limits.TasksPerKeyAndDay, TokensPerTask = limits.TokensPerTask,
                MinutesPerTask = limits.TimePerTask.TotalMinutes
            }
        };
    }

    /// <summary>The occasions, each with the number of agents an announcement would reach now.</summary>
    public async ValueTask<AgentOccasionList> ListOccasionsAsync(CancellationToken ct) {
        var hearing = new Dictionary<string, int>(StringComparer.Ordinal);
        if (rights.Enabled)
            foreach (var agent in (await PurposesAsync(ct).ConfigureAwait(false)).Values.Where(static agent => agent.IsOn)) {
                if (await rights.SignInAsync(agent.ServiceAccountId, null, ct).ConfigureAwait(false) is not { } principal) continue;

                var held = await HeldAsync(principal).ConfigureAwait(false);
                foreach (var occasion in options.Independent!.Occasions)
                    if (held.Contains(occasion.Permission) && !agent.MutedOccasions.Contains(occasion.Name))
                        hearing[occasion.Name] = hearing.GetValueOrDefault(occasion.Name) + 1;
            }

        return new AgentOccasionList {
            Occasions = [
                .. options.Independent!.Occasions.Select(occasion => new AgentOccasionView {
                    Name = occasion.Name, Title = occasion.Title, Permission = occasion.Permission,
                    Hearing = hearing.GetValueOrDefault(occasion.Name)
                })
            ]
        };
    }

    // The permissions of the occasions that the principal holds.
    private ValueTask<HashSet<string>> HeldAsync(ClaimsPrincipal principal) {
        return rights.AskAsync(principal, checker => options.Independent!.Occasions.Select(static occasion => occasion.Permission)
            .Where(checker.Holds).ToHashSet(StringComparer.Ordinal));
    }

    private async ValueTask<Dictionary<Guid, IndependentAgentRow>> PurposesAsync(CancellationToken ct) {
        return (await session.QueryAsync<IndependentAgentRow>(
                $"SELECT {IndependentAgentRow.Columns} FROM elarion_independent_agents", ct).ConfigureAwait(false))
            .ToDictionary(static row => row.ServiceAccountId);
    }
}
