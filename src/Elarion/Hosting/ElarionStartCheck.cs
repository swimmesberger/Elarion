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

        var capabilities = requirements
            .Where(static r => r is { Kind: ElarionHostRequirementKind.Capability, IsProvided: false })
            .GroupBy(static r => r.Capability!.Value);
        foreach (var group in capabilities) {
            if (group.Key == ElarionCapability.Transactions && database is null)
                continue;

            if (group.Key == ElarionCapability.Jobs) {
                JobStoreGaps(services, group.ToList(), gaps);
                continue;
            }

            if (group.Key == ElarionCapability.Workflows) {
                WorkflowStoreGaps(services, group.ToList(), gaps);
                continue;
            }

            if (group.Key == ElarionCapability.DurableObjects && database is { Kind: not ElarionDatabaseKind.PostgreSql }) {
                gaps.Add(DurableObjectsOffPostgreSql(group.ToList(), database));
                continue;
            }

            var first = group.First();
            var more = group.Sum(static r => r.Handlers.Count) - 1;
            // A protected column's use names the type that injects the protector, a handler or a service; a durable object's its class.
            var kind = group.Key switch {
                ElarionCapability.ProtectedColumns => "Type",
                ElarionCapability.DurableObjects => "Class",
                _ => "Handler"
            };
            gaps.Add(
                $"{kind} {first.Handlers[0]} of module {first.Module}{(more > 0 ? $" (and {more} more)" : string.Empty)} "
                + $"{ElarionComposition.Describe(group.Key)}, and no {first.Service.Name} is registered: {first.Remedy}.");
        }

        foreach (var port in requirements.Where(r => r is { Kind: ElarionHostRequirementKind.RequiredPort, IsProvided: false }
                                                     && !(withoutPart.Contains(r.Module) && !r.Service.IsVisible)))
            gaps.Add(port.Implementations.Count == 0
                ? $"Module {port.Module} requires {port.Service.Name}, and no implementation is registered."
                : $"Module {port.Module} requires exactly one {port.Service.Name}, and {port.Implementations.Count} "
                  + $"implementations are registered: {string.Join(", ", port.Implementations)}.");

        // A module that declares settings needs the settings subsystem (spec 0057), said once per module.
        foreach (var settings in requirements.Where(static r => r is { Kind: ElarionHostRequirementKind.Settings, IsProvided: false })
                     .OrderBy(static r => r.Module, StringComparer.Ordinal))
            gaps.Add($"Module {settings.Module} declares settings, and the settings subsystem is not registered: {settings.Remedy}.");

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

    // The module of Elarion.Jobs whose operations read and change the job store (spec 0082).
    private const string JobsModule = "Jobs";

    // The module of Elarion.Workflows whose operations read and change the workflow runs (spec 0165).
    private const string WorkflowsModule = "Workflows";

    // The job store's users without it (ADR-0221). The jobs in one sentence, as for any capability, naming the first by
    // its job name as well, which is what its store and its operators know it by. The operations of the module Jobs in
    // a sentence of their own, which names the module and its two ways out, since not naming it is one.
    private static void JobStoreGaps(IServiceCollection services, List<ElarionHostRequirement> requirements, List<string> gaps) {
        var provider = requirements[0];
        var uses = requirements
            .SelectMany(requirement => requirement.Handlers
                .Select(handler => (requirement.Module, Handler: handler, Job: JobNameOf(services, requirement.Module, handler))))
            .ToList();
        var others = uses.Where(static use => !IsOperation(use)).ToList();
        if (others.Count > 0) {
            var (module, handler, job) = others[0];
            var describe = job is null ? ElarionComposition.Describe(ElarionCapability.Jobs) : $"is the job '{job}'";
            gaps.Add(
                $"Handler {handler} of module {module}{(others.Count > 1 ? $" (and {others.Count - 1} more)" : string.Empty)} "
                + $"{describe}, and no {provider.Service.Name} is registered: {provider.Remedy}.");
        }

        if (uses.Any(IsOperation))
            gaps.Add(ModuleWithoutStore(JobsModule, "the job store", "Elarion.Jobs", provider));

        static bool IsOperation((string Module, string Handler, string? Job) use) {
            return use.Job is null && string.Equals(use.Module, JobsModule, StringComparison.Ordinal);
        }
    }

    // The users of the workflow store without it: a workflow by its class, and the operations of the module Workflows
    // (spec 0165) in the sentence of an operator module.
    private static void WorkflowStoreGaps(IServiceCollection services, List<ElarionHostRequirement> requirements, List<string> gaps) {
        var provider = requirements[0];
        var workflows = services
            .Where(static descriptor => !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<WorkflowDescriptor>()
            .ToList();
        var uses = requirements.SelectMany(static r => r.Handlers.Select(handler => (r.Module, Class: handler))).ToList();
        var classes = uses.Where(use => !IsOperation(use)).ToList();
        if (classes.Count > 0)
            gaps.Add(
                $"Class {classes[0].Class} of module {classes[0].Module}{(classes.Count > 1 ? $" (and {classes.Count - 1} more)" : string.Empty)} "
                + $"{ElarionComposition.Describe(ElarionCapability.Workflows)}, and no {provider.Service.Name} is registered: {provider.Remedy}.");

        if (uses.Any(IsOperation))
            gaps.Add(ModuleWithoutStore(WorkflowsModule, "the workflow runs", "Elarion.Workflows", provider));

        // An application may have a module Workflows of its own, whose workflows are workflows.
        bool IsOperation((string Module, string Class) use) {
            return string.Equals(use.Module, WorkflowsModule, StringComparison.Ordinal)
                   && !workflows.Any(workflow => workflow.Module == use.Module && workflow.WorkflowType.Name == use.Class);
        }
    }

    // An operator module (ADR-0317) without the store its operations read and change, and its two ways out.
    private static string ModuleWithoutStore(string module, string store, string package, ElarionHostRequirement provider) {
        return $"Module {module} operates {store}, which {package} registers only on a SQL database, and no "
               + $"{provider.Service.Name} is registered: name a SQL database with UsePostgreSql or UseSqlite, or take "
               + $"\"{module}\" out of [assembly: OptInModules].";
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
