using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.Hosting;

/// <summary>
/// The composition's checks (ADR-0152, ADR-0153), one sentence per gap. Two run when the service provider is built,
/// reading the service collection only, so they come before the container's own validation and before anything touches
/// infrastructure: the host names a database, every composed module and part is written for it (ADR-0209), every
/// capability a composed module uses has its provider, every required port of a composed module has exactly one
/// implementation, and no two composed jobs share a name or a former name (ADR-0221). The rest run when the host starts, as its first
/// hosted service: the database's connection string, which a host that only builds (the schema export) may lack, every
/// route by name has a way in (spec 0088, FR-013), and the checks packages added that read the built provider.
/// </summary>
internal sealed class ElarionStartCheck(
    IServiceProvider provider,
    IServiceCollection services,
    ElarionDatabase? database,
    IReadOnlyList<Func<IServiceProvider, string?>> checks) : IHostedService {
    /// <summary>The gaps the service collection shows: what the provider factory refuses to build.</summary>
    public static List<string> CompositionGaps(IServiceCollection services, ElarionDatabase? database) {
        var gaps = new List<string>();
        if (database is null)
            gaps.Add("The host names no database: call UsePostgreSql, UseSqlite or UseInMemory in AddElarion.");

        // The host requirements the registrations do not provide (spec 0055): what ElarionHostRequirements lists is
        // what the host refuses. A capability without its provider is said once, naming the first handler that uses it;
        // a missing unit of work is the database check's to say when the host named no database. A required port is
        // said per module.
        var requirements = ElarionHostRequirements.All(services);
        if (database is { IsSql: true })
            DatabaseGaps(requirements, gaps);

        // A module whose part for the host's database is missing or wrong has its internal store unprovided: that is the
        // part's sentence to say, since the host can neither see nor implement the port.
        var withoutPart = requirements
            .Where(static r => r is { Kind: ElarionHostRequirementKind.Database, IsProvided: false, DatabaseParts.Count: > 0 })
            .Select(static r => r.Module)
            .ToHashSet(StringComparer.Ordinal);

        // The host that named no database is told that; a missing unit of work follows from it.
        var missing = requirements
            .Where(r => r is { Kind: ElarionHostRequirementKind.Capability, IsProvided: false }
                        && !(database is null && r.Capability == ElarionCapability.Transactions))
            .ToList();
        // A module the host opted into (ADR-0317) gets a sentence of its own, since it has a second way out: not to name it.
        var optIns = OptIns(services);
        gaps.AddRange(missing
            .Where(requirement => optIns.Contains(requirement.Module))
            .GroupBy(static requirement => requirement.Module, StringComparer.Ordinal)
            .Select(OptInGap));
        var capabilities = missing
            .Where(requirement => !optIns.Contains(requirement.Module))
            .GroupBy(static r => r.Capability!.Value);
        foreach (var group in capabilities) {
            if (group.Key == ElarionCapability.Jobs) {
                gaps.Add(JobStoreGap(services, group.ToList()));
                continue;
            }

            if (group.Key == ElarionCapability.DurableObjects && database is { Kind: not ElarionDatabaseKind.PostgreSql }) {
                gaps.Add(DurableObjectsOffPostgreSql(group.ToList(), database));
                continue;
            }

            var uses = group.ToList();
            var more = uses.Sum(static r => r.Handlers.Count) - 1;
            gaps.Add($"{Who(uses[0].FirstUse!, more)}, and no {uses[0].Service} is registered: {uses[0].Remedy}.");
        }

        // A port that is a contract of a capability the host lacks, such as the reader of the audit trail, is said with it.
        foreach (var port in requirements.Where(r => r is { Kind: ElarionHostRequirementKind.RequiredPort, IsProvided: false }
                                                     && !(withoutPart.Contains(r.Module) && !r.IsServiceVisible)
                                                     && !missing.Any(use => use.Module == r.Module && use.Contracts.Contains(r.ServiceFullName))))
            gaps.Add(port.Implementations.Count == 0
                ? $"Module {port.Module} requires {port.Service}, and no implementation is registered."
                : $"Module {port.Module} requires exactly one {port.Service}, and {port.Implementations.Count} "
                  + $"implementations are registered: {string.Join(", ", port.Implementations)}.");

        // Two composed jobs with one name or former name (ADR-0221): a stored job of it would run with either.
        var jobs = services
            .Where(static descriptor => !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<JobDescriptor>()
            .Distinct()
            .ToList();
        gaps.AddRange(JobCatalog.Conflicts(jobs));
        // A workflow's runs are jobs stored under its name (spec 0083): a name it shares with a job or another workflow
        // would advance a stored run with either.
        var workflows = services
            .Where(static descriptor => !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<WorkflowDescriptor>()
            .Distinct()
            .ToList();
        gaps.AddRange(WorkflowConflicts(jobs, workflows));
        // The durable bus stores a consumer's position and deliveries under its name (spec 0127, FR-003).
        if (ElarionHostRequirements.TransactionalEventBus(services) is not null)
            gaps.AddRange(ConsumerConflicts(services
                .Where(static descriptor => !descriptor.IsKeyedService)
                .Select(static descriptor => descriptor.ImplementationInstance)
                .OfType<EventSubscriptionDescriptor>()
                .Where(static subscription => subscription.Plane == EventPlane.Integration)
                .Distinct()
                .ToList()));

        return gaps;
    }

    // The first use of a capability without its provider, as the subject and verb of a sentence: a type of a module, a type
    // outside every module, or the host's own statement.
    private static string Who(ElarionCapabilityUse use, int more) {
        var others = more > 0 ? $" (and {more} more)" : string.Empty;
        var isHost = use.Module == ElarionCapabilityUse.Host;
        if (isHost && use is { Contract: null, Handler: nameof(IElarionBuilder.DeclareUse) })
            return $"The host{others} states that it uses {use.Capability} (DeclareUse)";

        var kind = use switch {
            { Contract: not null } or { Capability: ElarionCapability.ProtectedColumns } => "Type",
            {
                Capability: ElarionCapability.Workflows or ElarionCapability.DurableObjects or ElarionCapability.Settings
                or ElarionCapability.ResourceGrants or ElarionCapability.ClientCommands or ElarionCapability.Devices
            } => "Class",
            _ => "Handler"
        };
        var does = use.Contract is { } contract ? $"injects {ElarionHostRequirements.NameOf(contract)}" : ElarionComposition.Describe(use.Capability);
        return isHost
            ? $"The host: {char.ToLowerInvariant(kind[0])}{kind[1..]} {use.Handler}{others} {does}"
            : $"{kind} {use.Handler} of module {use.Module}{others} {does}";
    }

    // A durable object on a host that is not on PostgreSQL (spec 0074, FR-028): Elarion.DurableObjects registers nothing
    // there, and referencing it would not help, so the sentence names the database instead of the package.
    private static string DurableObjectsOffPostgreSql(List<ElarionHostRequirement> uses, ElarionDatabase database) {
        var first = uses[0];
        var more = uses.Sum(static r => r.Handlers.Count) - 1;
        var name = database.Kind switch {
            ElarionDatabaseKind.Sqlite => "SQLite",
            ElarionDatabaseKind.InMemory => "no SQL database (UseInMemory)",
            _ => database.Kind.ToString()
        };
        return $"Class {first.Handlers[0]} of module {first.Module}{(more > 0 ? $" (and {more} more)" : string.Empty)} is a "
               + $"durable object, which needs PostgreSQL, but the host runs on {name}: durable objects keep their state and "
               + "lock their rows on PostgreSQL only (spec 0074, FR-028). Run the host on PostgreSQL (UsePostgreSql), or "
               + "leave the object's module out of this host.";
    }

    private static List<string> WorkflowConflicts(List<JobDescriptor> jobs, List<WorkflowDescriptor> workflows) {
        var conflicts = new List<string>();
        if (workflows.Count == 0) return conflicts;

        var taken = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var job in jobs)
            foreach (var name in job.Aliases.Prepend(job.Name))
                taken.TryAdd(name, $"job '{job.Name}' ({job.HandlerType.Name} of module {job.Module})");

        foreach (var workflow in workflows) {
            var describe = $"workflow '{workflow.Name}' ({workflow.WorkflowType.Name} of module {workflow.Module})";
            foreach (var name in workflow.Aliases.Prepend(workflow.Name).Distinct(StringComparer.Ordinal)) {
                if (taken.TryGetValue(name, out var other)) {
                    conflicts.Add(
                        $"The {describe} and the {other} share the name '{name}': a workflow's runs are jobs stored under "
                        + "its name, so a stored one would run with either. Rename one, and list a former name in the "
                        + "Aliases of one of them only.");
                    continue;
                }

                taken[name] = describe;
            }
        }

        return conflicts;
    }

    private static List<string> ConsumerConflicts(List<EventSubscriptionDescriptor> consumers) {
        var conflicts = new List<string>();
        var taken = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var consumer in consumers) {
            var type = consumer.ConsumerType ?? consumer.ServiceType;
            if (string.IsNullOrWhiteSpace(consumer.Name)) {
                conflicts.Add(
                    $"The consumer {type.Name} of the integration event {consumer.EventType.Name} has no name its deliveries "
                    + "could be stored under. The build names every [ConsumeEvent]; set the Name of a subscription written by hand.");
                continue;
            }

            var describe = $"event consumer '{consumer.Name}' ({type.Name} of module {consumer.Module})";
            foreach (var name in consumer.Aliases.Prepend(consumer.Name).Distinct(StringComparer.Ordinal))
                if (!taken.TryAdd(name, describe))
                    conflicts.Add(
                        $"The {describe} and the {taken[name]} share the name '{name}': the events a consumer has handled are "
                        + "remembered under its name, so one would miss what the other got. Rename one, and list a former "
                        + "name in the Aliases of one of them only.");
        }

        return conflicts;
    }

    // The modules the host composes because it names them in [assembly: OptInModules] (ADR-0317).
    private static HashSet<string> OptIns(IServiceCollection services) {
        return services
            .Where(static descriptor => !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<ElarionCompositionDescription>()
            .SelectMany(static description => description.Modules)
            .Where(static module => module.IsOptIn)
            .Select(static module => module.Name)
            .ToHashSet(StringComparer.Ordinal);
    }

    // What an opt-in module needs and the host has not. Its operations may use several stores, which are missing for one
    // reason, so the sentence names the one that most of them use: the store the module is there to operate.
    private static string OptInGap(IGrouping<string, ElarionHostRequirement> module) {
        var need = module.MaxBy(static requirement => requirement.Handlers.Count)!;
        return $"Module {module.Key} needs {need.Service}, and none is registered: {need.Remedy}, or take \"{module.Key}\" out of "
               + "[assembly: OptInModules].";
    }

    // The job store's users without it (ADR-0221), in one sentence as for any capability, naming the first by its job name as
    // well, which is what its store and its operators know it by.
    private static string JobStoreGap(IServiceCollection services, List<ElarionHostRequirement> requirements) {
        var first = requirements[0];
        var use = first.FirstUse!;
        var more = requirements.Sum(static requirement => requirement.Handlers.Count) - 1;
        var job = use.Contract is null ? JobNameOf(services, use.Module, use.Handler) : null;
        var who = job is null
            ? Who(use, more)
            : $"Handler {use.Handler} of module {use.Module}{(more > 0 ? $" (and {more} more)" : string.Empty)} is the job '{job}'";
        return $"{who}, and no {first.Service} is registered: {first.Remedy}.";
    }

    private static string? JobNameOf(IServiceCollection services, string module, string handler) {
        return services
            .Where(static descriptor => !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<JobDescriptor>()
            .FirstOrDefault(job => job.Module == module && job.HandlerType.Name == handler)?.Name;
    }

    // A module, or a part, written for another database (ADR-0209), said before anything migrates: one sentence per
    // module, which the requirement words.
    private static void DatabaseGaps(List<ElarionHostRequirement> requirements, List<string> gaps) {
        foreach (var requirement in requirements.Where(static r => r is { Kind: ElarionHostRequirementKind.Database, IsProvided: false }))
            gaps.Add(requirement.Gap!);
    }

    /// <summary>Throws with every gap, or returns.</summary>
    public static void Refuse(IReadOnlyList<string> gaps) {
        if (gaps.Count > 0)
            throw new InvalidOperationException(
                "The host cannot start:" + string.Concat(gaps.Select(static gap => System.Environment.NewLine + "- " + gap)));
    }

    /// <summary>Every gap: the composition's (again, for a host that builds its provider with another factory) and
    /// the start's.</summary>
    public List<string> Gaps() {
        var gaps = CompositionGaps(services, database);
        if (database is { IsSql: true, ConnectionString: null or "" })
            gaps.Add(database.IsTenantCatalog
                ? $"The host keeps a store per tenant on {database.Kind} without the tenant catalog's connection string."
                : $"The host names a {database.Kind} database without a connection string.");

        gaps.AddRange(RouteGaps(provider));
        foreach (var check in checks)
            if (check(provider) is { Length: > 0 } gap)
                gaps.Add(gap);

        return gaps;
    }

    /// <summary>
    /// A route by name whose handler is no operation (spec 0088, FR-013): the route calls the operation's way in, which
    /// a handler without <c>[Operation]</c> has not, so it could serve no call. The generated registration maps only
    /// operations; a route mapped by hand, or a handler registered by hand, can name one.
    /// </summary>
    internal static IEnumerable<string> RouteGaps(IServiceProvider provider) {
        if (provider.GetService<OperationDispatcher>() is not { } dispatcher)
            yield break;

        foreach (var route in dispatcher.AllRoutes.OrderBy(static route => route.Name, StringComparer.Ordinal))
            if (route.ServiceType is { } wayIn
                && HandlerWayIn.Refusal(provider, route.RequestType, wayIn, $"the route '{route.Name}'") is { } gap)
                yield return gap;
    }

    public Task StartAsync(CancellationToken cancellationToken) {
        Refuse(Gaps());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}

/// <summary>
/// The provider factory of a composed host (ADR-0152): it refuses to build a provider for a composition with a gap,
/// before the container's own validation would report the first missing service in its own words, and otherwise builds
/// the default provider with the host's validation (scopes and services validated in development, as the host's default
/// factory does). The provider itself comes from the host: Elarion core references the container's contracts only. A
/// host that sets another container factory replaces this one; the start check then says the same at start.
/// </summary>
internal sealed class ElarionServiceProviderFactory(
    ElarionDatabase? database,
    bool validate,
    Func<IServiceCollection, bool, IServiceProvider> buildProvider)
    : IServiceProviderFactory<IServiceCollection> {
    public IServiceCollection CreateBuilder(IServiceCollection services) {
        return services;
    }

    public IServiceProvider CreateServiceProvider(IServiceCollection containerBuilder) {
        ElarionStartCheck.Refuse(ElarionStartCheck.CompositionGaps(containerBuilder, database));
        return buildProvider(containerBuilder, validate);
    }
}
