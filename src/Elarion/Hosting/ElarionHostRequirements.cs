using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Settings;
using Elarion.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Hosting;

/// <summary>
/// What a host requirement is: a required port, the provider of a capability a module's handlers use, the settings
/// subsystem, or the database a module or its part is written for.
/// </summary>
public enum ElarionHostRequirementKind {
    /// <summary>A <c>[RequiredPort]</c> of the module: exactly one implementation (ADR-0153).</summary>
    RequiredPort,

    /// <summary>The provider of a capability the module's handlers use, such as the audit trail of an <c>[Auditable]</c> handler (ADR-0152).</summary>
    Capability,

    /// <summary>The settings subsystem, for a module that declares settings (spec 0057): <c>AddElarionSettings</c>.</summary>
    Settings,

    /// <summary>
    /// The database a module or one of its composed parts names (<c>Database = …</c> on <c>[AppModule]</c> or
    /// <c>[assembly: ModulePart]</c>, ADR-0209): a host on another SQL database refuses to start before it migrates.
    /// </summary>
    Database
}

/// <summary>
/// What a composed module needs from every host that composes it (spec 0055): one of its required ports, the provider of
/// a capability its handlers use, the settings subsystem when it declares settings (spec 0057), or the database it or
/// one of its parts is written for (ADR-0209). Listed by <see cref="ElarionHostRequirements"/>, from the registrations
/// the start check refuses on.
/// </summary>
public sealed record ElarionHostRequirement {
    /// <summary>The module that needs the service.</summary>
    public required string Module { get; init; }

    /// <summary>Whether it is a required port, a capability's provider, the settings subsystem or a database.</summary>
    public required ElarionHostRequirementKind Kind { get; init; }

    /// <summary>The capability, for a <see cref="ElarionHostRequirementKind.Capability"/>; otherwise <see langword="null"/>.</summary>
    public ElarionCapability? Capability { get; init; }

    /// <summary>
    /// The service the host registers: the port's interface, the capability's provider, <see cref="SettingsSubsystem"/>,
    /// or <see cref="ElarionDatabase"/> for a database.
    /// </summary>
    public required Type Service { get; init; }

    /// <summary>The database the module or its part is written for, for a <see cref="ElarionHostRequirementKind.Database"/>; otherwise <see langword="null"/>.</summary>
    public ElarionDatabaseKind? Database { get; init; }

    /// <summary>The part that names the database, for a part's <see cref="ElarionHostRequirementKind.Database"/>; <see langword="null"/> when the module names it.</summary>
    public string? Part { get; init; }

    /// <summary>The module's handlers that use the capability, in registration order; empty for a required port.</summary>
    public IReadOnlyList<string> Handlers { get; init; } = [];

    /// <summary>
    /// Why the module needs it: <c>required port</c>, the capability's handlers (<c>[Auditable] handlers: AddItem,
    /// RemoveItem</c>), <c>declares settings</c>, or <c>written for PostgreSQL</c>.
    /// </summary>
    public required string Reason { get; init; }

    /// <summary>What the host does to provide it, as the start check says it (<c>reference Elarion.Auditing.PostgreSql</c>).</summary>
    public required string Remedy { get; init; }

    /// <summary>What the host's registrations give the service: the names of its implementations, or the database the host names.</summary>
    public required IReadOnlyList<string> Implementations { get; init; }

    /// <summary>
    /// Whether the registrations provide it: exactly one implementation of a required port, at least one provider of a
    /// capability, the settings subsystem registered, the database the host names (or no SQL database: a host without one
    /// runs no migrations). A host refuses to start while a requirement of a module that is switched on is not provided;
    /// a database requirement holds for a module that is switched off too, since its migration stream runs either way.
    /// </summary>
    public required bool IsProvided { get; init; }
}

/// <summary>
/// The host requirements of the composed modules (spec 0055): every required port, the provider of every capability
/// their handlers use, the settings subsystem for a module that declares settings (spec 0057), and the database a module
/// or a composed part is written for (ADR-0209), read from the host's registrations without building a provider. The
/// start check refuses the requirements that are not provided, so a list written from it before start says what the
/// host will refuse.
/// </summary>
/// <example>
/// <code>
/// var builder = ReferenceHost.Compose("Host=unused");     // builder.AddElarion(…) called, not built
/// foreach (var requirement in ElarionHostRequirements.Of(builder.Services, "TimeTracking"))
///     Console.WriteLine($"{requirement.Service.Name} ({requirement.Reason}): {requirement.Remedy}.");
/// // IOwnerDirectory (required port): register exactly one implementation.
/// // IAuditTrail ([Auditable] handlers: AddItem): reference Elarion.Auditing.PostgreSql.
/// // ElarionDatabase (written for PostgreSQL): compose it into a host on PostgreSQL.
/// </code>
/// </example>
public static class ElarionHostRequirements {
    private const string PortRemedy = "register exactly one implementation";

    private const string SettingsRemedy =
        "call AddElarionSettings (Elarion.Settings), and AddElarionSqlSettings (Elarion.Settings.Sql) to keep them in the database";

    /// <summary>
    /// The host requirements of <paramref name="module"/>: its required ports by interface name, then the providers of
    /// its capabilities by capability, then the settings subsystem, then its database and its parts' by part. A module
    /// that is not composed has none; one that is switched off has only its database, since its migrations run anyway.
    /// </summary>
    /// <param name="services">The host's registrations, after <c>AddElarion</c>.</param>
    /// <param name="module">The module's name.</param>
    public static IReadOnlyList<ElarionHostRequirement> Of(IServiceCollection services, string module) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(module);
        return Listed(services)
            .Where(requirement => string.Equals(requirement.Module, module, StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>The host requirements of every composed module that is switched on, by module, then as <see cref="Of(IServiceCollection, string)"/> orders them.</summary>
    /// <param name="services">The host's registrations, after <c>AddElarion</c>.</param>
    public static IReadOnlyList<ElarionHostRequirement> Of(IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        return Listed(services)
            .OrderBy(static requirement => requirement.Module, StringComparer.Ordinal)
            .ToList();
    }

    // The listed requirements, sorted for a document: a module's ports, then its capabilities. The capabilities whose
    // provider is not the host's to choose are left out: a transaction needs the database the host names (a requirement
    // of every host), and a feature gate's flag is declared by a module, so it is listed only when no module declares it.
    private static IEnumerable<ElarionHostRequirement> Listed(IServiceCollection services) {
        return All(services)
            .Where(static requirement => requirement.Capability switch {
                ElarionCapability.Transactions => false,
                ElarionCapability.FeatureFlags => !requirement.IsProvided,
                _ => true
            })
            .OrderBy(static requirement => requirement.Kind)
            .ThenBy(static requirement => requirement.Kind switch {
                ElarionHostRequirementKind.RequiredPort => requirement.Service.Name,
                ElarionHostRequirementKind.Database => requirement.Part ?? string.Empty,
                _ => requirement.Capability.ToString()
            }, StringComparer.Ordinal);
    }

    /// <summary>
    /// Every requirement the start check checks, in registration order: the required ports, then the capabilities in
    /// the order a module first used them, each with its handlers in registration order, then the settings subsystem of
    /// each module that declares settings, then the database of each module and part that names one, in composition order.
    /// </summary>
    internal static List<ElarionHostRequirement> All(IServiceCollection services) {
        var requirements = new List<ElarionHostRequirement>();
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
            requirements.Add(new ElarionHostRequirement {
                Module = port.Module,
                Kind = ElarionHostRequirementKind.RequiredPort,
                Service = port.Type,
                Reason = "required port",
                Remedy = PortRemedy,
                Implementations = implementations,
                IsProvided = implementations.Count == 1
            });
        }

        var uses = services
            .Where(static descriptor => !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<ElarionCapabilityUse>()
            .GroupBy(static use => (use.Capability, use.Module));
        foreach (var group in uses) {
            if (ElarionComposition.ProviderOf(group.Key.Capability) is not { } provider)
                continue;

            var handlers = group.Select(static use => use.Handler).Distinct(StringComparer.Ordinal).ToList();
            var implementations = services
                .Where(descriptor => !descriptor.IsKeyedService && Provides(descriptor, provider.Service))
                .Select(DescribeImplementation)
                .ToList();
            requirements.Add(new ElarionHostRequirement {
                Module = group.Key.Module,
                Kind = ElarionHostRequirementKind.Capability,
                Capability = group.Key.Capability,
                Service = provider.Service,
                Handlers = handlers,
                Reason = $"{HandlersThat(group.Key.Capability)}: {string.Join(", ", handlers)}",
                Remedy = provider.Remedy,
                Implementations = implementations,
                IsProvided = implementations.Count > 0
            });
        }

        // A module's settings come with the module (spec 0057), and resolve only through the settings subsystem.
        var settingModules = services
            .Where(static descriptor => !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<ModuleSettingDefinitions>()
            .Where(static settings => settings.Definitions.Count > 0)
            .Select(static settings => settings.Module)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (settingModules.Count > 0) {
            var subsystem = services
                .Where(static descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(SettingsSubsystem))
                .Select(DescribeImplementation)
                .ToList();
            foreach (var module in settingModules)
                requirements.Add(new ElarionHostRequirement {
                    Module = module,
                    Kind = ElarionHostRequirementKind.Settings,
                    Service = typeof(SettingsSubsystem),
                    Reason = "declares settings",
                    Remedy = SettingsRemedy,
                    Implementations = subsystem,
                    IsProvided = subsystem.Count > 0
                });
        }

        AddDatabases(services, requirements);
        return requirements;
    }

    // The database a module or a composed part is written for (ADR-0209), from what the build knows of the composition:
    // switched off or not, since a module's migration stream runs either way. The host's database kind is what the
    // composition entry recorded on the description.
    private static void AddDatabases(IServiceCollection services, List<ElarionHostRequirement> requirements) {
        var description = services
            .Where(static descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(ElarionCompositionDescription))
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<ElarionCompositionDescription>()
            .LastOrDefault();
        if (description is null)
            return;

        var host = description.Database;
        foreach (var module in description.Modules) {
            if (module.Database is { } database)
                requirements.Add(DatabaseRequirement(module.Name, null, database, host));

            foreach (var part in module.Parts.OrderBy(static p => p.Name, StringComparer.Ordinal))
                if (part.Database is { } partDatabase)
                    requirements.Add(DatabaseRequirement(module.Name, part.Name, partDatabase, host));
        }
    }

    private static ElarionHostRequirement DatabaseRequirement(string module, string? part, ElarionDatabaseKind database,
        ElarionDatabaseKind? host) {
        var name = ElarionDatabases.Display(database);
        return new ElarionHostRequirement {
            Module = module,
            Kind = ElarionHostRequirementKind.Database,
            Service = typeof(ElarionDatabase),
            Database = database,
            Part = part,
            Reason = part is null ? $"written for {name}" : $"part {part} is written for {name}",
            Remedy = $"compose it into a host on {name}",
            Implementations = host is { } kind ? [ElarionDatabases.Display(kind)] : [],
            // A host without a SQL database runs no migrations; one that names no database is refused for that alone.
            IsProvided = host is not (ElarionDatabaseKind.PostgreSql or ElarionDatabaseKind.Sqlite) || host == database
        };
    }

    internal static string DescribeImplementation(ServiceDescriptor descriptor) {
        return (descriptor as ModuleContractServiceDescriptor)?.Implementation.Name
               ?? descriptor.ImplementationType?.Name
               ?? descriptor.ImplementationInstance?.GetType().Name
               ?? "a factory";
    }

    // An open generic registration provides every constructed form of its service.
    private static bool Provides(ServiceDescriptor descriptor, Type service) {
        return descriptor.ServiceType == service
               || (service.IsConstructedGenericType && descriptor.ServiceType == service.GetGenericTypeDefinition());
    }

    private static string HandlersThat(ElarionCapability capability) {
        return capability switch {
            ElarionCapability.Validation => "handlers that validate their request",
            ElarionCapability.Caching => "handlers that cache their results",
            ElarionCapability.Resilience => "[Resilient] handlers",
            ElarionCapability.Idempotency => "idempotent handlers",
            ElarionCapability.Auditing => "[Auditable] handlers",
            ElarionCapability.FeatureFlags => "handlers behind a feature gate",
            ElarionCapability.Transactions => "handlers that run in a transaction",
            // A protected column's users are the types that inject the protector, a handler or a service (a DbContext).
            ElarionCapability.ProtectedColumns => "types that protect columns",
            _ => $"handlers that use {capability}"
        };
    }
}
