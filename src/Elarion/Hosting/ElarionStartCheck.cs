using Elarion.Abstractions.Hosting;
using Elarion.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.Hosting;

/// <summary>
/// The composition's checks (ADR-0152, ADR-0153), one sentence per gap. Two run when the service provider is built,
/// reading the service collection only, so they come before the container's own validation and before anything touches
/// infrastructure: the host names a database, every composed module and part is written for it (ADR-0209), every
/// capability a composed module uses has its provider, and every required port of a composed module has exactly one
/// implementation. The rest run when the host starts, as its first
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
            DatabaseGaps(requirements, database.Kind, gaps);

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
            gaps.Add(
                $"{kind} {first.Handlers[0]} of module {first.Module}{(more > 0 ? $" (and {more} more)" : string.Empty)} "
                + $"{ElarionComposition.Describe(group.Key)}, and no {first.Service.Name} is registered: {first.Remedy}.");
        }

        foreach (var port in requirements.Where(static r => r is { Kind: ElarionHostRequirementKind.RequiredPort, IsProvided: false }))
            gaps.Add(port.Implementations.Count == 0
                ? $"Module {port.Module} requires {port.Service.Name}, and no implementation is registered."
                : $"Module {port.Module} requires exactly one {port.Service.Name}, and {port.Implementations.Count} "
                  + $"implementations are registered: {string.Join(", ", port.Implementations)}.");

        // A module that declares settings needs the settings subsystem (spec 0057), said once per module.
        foreach (var settings in requirements.Where(static r => r is { Kind: ElarionHostRequirementKind.Settings, IsProvided: false })
                     .OrderBy(static r => r.Module, StringComparer.Ordinal))
            gaps.Add($"Module {settings.Module} declares settings, and the settings subsystem is not registered: {settings.Remedy}.");

        return gaps;
    }

    // A module or a composed part written for another database (ADR-0209), said before anything migrates. Parts of one
    // module for two databases are said once, as one gap, instead of a gap for the part that does not fit.
    private static void DatabaseGaps(List<ElarionHostRequirement> requirements, ElarionDatabaseKind host, List<string> gaps) {
        var hostName = ElarionDatabases.Display(host);
        foreach (var module in requirements.Where(static r => r.Kind == ElarionHostRequirementKind.Database)
                     .GroupBy(static r => r.Module, StringComparer.Ordinal)) {
            if (module.FirstOrDefault(static r => r is { Part: null, IsProvided: false }) is { } own)
                gaps.Add($"Module {own.Module} is written for {ElarionDatabases.Display(own.Database!.Value)}, and the host's "
                         + $"database is {hostName}: {own.Remedy}.");

            var parts = module.Where(static r => r.Part is not null).ToList();
            var databases = parts.Select(static r => r.Database!.Value).Distinct().Order().ToList();
            if (databases.Count > 1) {
                var named = databases.Select(kind => $"{ElarionDatabases.Display(kind)} ("
                                                    + string.Join(", ", parts.Where(r => r.Database == kind).Select(static r => r.Part))
                                                    + ")").ToList();
                gaps.Add($"Module {module.Key} has parts for {string.Join(", ", named[..^1])} and {named[^1]}: "
                         + "reference only the part for the host's database.");
                continue;
            }

            foreach (var part in parts.Where(static r => !r.IsProvided))
                gaps.Add($"Module {part.Module}'s part {part.Part} is written for {ElarionDatabases.Display(part.Database!.Value)}, "
                         + $"and the host's database is {hostName}: reference the module's part for {hostName} instead.");
        }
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
