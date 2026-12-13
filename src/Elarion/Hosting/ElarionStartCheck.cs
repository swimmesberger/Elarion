using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Settings;
using Elarion.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.Hosting;

/// <summary>
/// The composition's checks (ADR-0152, ADR-0153), one sentence per gap. Two run when the service provider is built,
/// reading the service collection only, so they come before the container's own validation and before anything touches
/// infrastructure: the host names a database, every capability a composed module uses has its provider, and every
/// required port of a composed module has exactly one implementation. The rest run when the host starts, as its first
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

        // A capability without its provider is said once, naming the first handler that uses it. A missing unit of
        // work is the database check's to say when the host named no database.
        var uses = services
            .Where(static descriptor => !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<ElarionCapabilityUse>()
            .GroupBy(static use => use.Capability);
        foreach (var group in uses) {
            if (ElarionComposition.ProviderOf(group.Key) is not { } provider || IsRegistered(services, provider.Service))
                continue;

            if (group.Key == ElarionCapability.Transactions && database is null)
                continue;

            var list = group.ToList();
            var first = list[0];
            var more = list.Count > 1 ? $" (and {list.Count - 1} more)" : string.Empty;
            gaps.Add(
                $"Handler {first.Handler} of module {first.Module}{more} {ElarionComposition.Describe(group.Key)}, "
                + $"and no {provider.Service.Name} is registered: {provider.Remedy}.");
        }

        // A required port needs exactly one implementation; an extension point takes any number, none included.
        var ports = services
            .Where(static descriptor => !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<ElarionPort>()
            .Where(static port => port.IsRequired)
            .Distinct();
        foreach (var port in ports) {
            var implementations = services
                .Where(descriptor => descriptor.ServiceType == port.Type && !descriptor.IsKeyedService)
                .Select(DescribeImplementation)
                .ToList();
            if (implementations.Count == 0)
                gaps.Add($"Module {port.Module} requires {port.Type.Name}, and no implementation is registered.");
            else if (implementations.Count > 1)
                gaps.Add(
                    $"Module {port.Module} requires exactly one {port.Type.Name}, and {implementations.Count} "
                    + $"implementations are registered: {string.Join(", ", implementations)}.");
        }

        // A module that declares settings needs the settings subsystem (spec 0057), said once per module.
        if (!IsRegistered(services, typeof(SettingsSubsystem))) {
            var modules = services
                .Where(static descriptor => !descriptor.IsKeyedService)
                .Select(static descriptor => descriptor.ImplementationInstance)
                .OfType<ModuleSettingDefinitions>()
                .Where(static settings => settings.Definitions.Count > 0)
                .Select(static settings => settings.Module)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal);
            foreach (var module in modules)
                gaps.Add(
                    $"Module {module} declares settings, and the settings subsystem is not registered: call "
                    + "AddElarionSettings (Elarion.Settings), and AddElarionSqlSettings (Elarion.Settings.Sql) to keep them "
                    + "in the database.");
        }

        return gaps;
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

    private static bool IsRegistered(IServiceCollection services, Type service) {
        return services.Any(descriptor => !descriptor.IsKeyedService
                                          && (descriptor.ServiceType == service
                                              || (service.IsConstructedGenericType
                                                  && descriptor.ServiceType == service.GetGenericTypeDefinition())));
    }

    private static string DescribeImplementation(ServiceDescriptor descriptor) {
        return (descriptor as ModuleContractServiceDescriptor)?.Implementation.Name
               ?? descriptor.ImplementationType?.Name
               ?? descriptor.ImplementationInstance?.GetType().Name
               ?? "a factory";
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
