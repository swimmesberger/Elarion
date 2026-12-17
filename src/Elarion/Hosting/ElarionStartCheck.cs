using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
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
/// hosted service: the database's connection string, which a host that only builds (the schema export) may lack, and
/// the checks packages added that read the built provider.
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

            var first = group.First();
            var more = group.Sum(static r => r.Handlers.Count) - 1;
            // A protected column's use names the type that injects the protector, a handler or a service.
            var kind = group.Key == ElarionCapability.ProtectedColumns ? "Type" : "Handler";
            // A job is named by its job name as well, which is what its store and its operators know it by.
            var describe = group.Key == ElarionCapability.Jobs && JobNameOf(services, first.Module, first.Handlers[0]) is { } job
                ? $"is the job '{job}'"
                : ElarionComposition.Describe(group.Key);
            gaps.Add(
                $"{kind} {first.Handlers[0]} of module {first.Module}{(more > 0 ? $" (and {more} more)" : string.Empty)} "
                + $"{describe}, and no {first.Service.Name} is registered: {first.Remedy}.");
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

        return gaps;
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

        foreach (var check in checks)
            if (check(provider) is { Length: > 0 } gap)
                gaps.Add(gap);

        return gaps;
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
