using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Messaging;
using Elarion.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Hosting;

/// <summary>
/// What a host requirement is: a required port, the provider of a capability the module uses, or the database a module or its
/// part is written for.
/// </summary>
public enum ElarionHostRequirementKind {
    /// <summary>A <c>[RequiredPort]</c> of the module: exactly one implementation (ADR-0153).</summary>
    RequiredPort,

    /// <summary>
    /// The provider of a capability the module uses (ADR-0152, ADR-0306), such as the audit trail of an <c>[Auditable]</c> handler,
    /// the job store of a type that injects <c>IJobs</c>, or the settings subsystem of a module that declares settings.
    /// </summary>
    Capability,

    /// <summary>
    /// The database a module is written for (<c>[AppModule(…, Database = …)]</c>), or its part per database
    /// (<c>[ModuleDatabasePart]</c>, ADR-0209): a host on a SQL database the module is not written for, or without the
    /// module's part for it at the module's version, refuses to start before it migrates.
    /// </summary>
    Database
}

/// <summary>
/// What a composed module needs from every host that composes it (spec 0055): one of its required ports, the provider of
/// a capability it uses, or the database it or one of its parts is written for (ADR-0209). Listed by <see cref="ElarionHostRequirements"/>, from the registrations
/// the start check refuses on.
/// </summary>
public sealed record ElarionHostRequirement {
    /// <summary>The module that needs the service, or <see cref="ElarionCapabilityUse.Host"/> for a type outside every module.</summary>
    public required string Module { get; init; }

    /// <summary>Whether it is a required port, a capability's provider or a database.</summary>
    public required ElarionHostRequirementKind Kind { get; init; }

    /// <summary>The capability, for a <see cref="ElarionHostRequirementKind.Capability"/>; otherwise <see langword="null"/>.</summary>
    public ElarionCapability? Capability { get; init; }

    /// <summary>
    /// The service the host registers, by its type's name: the port's interface (<c>IWorkerDirectory</c>), the contract of the
    /// capability's provider (<c>IAuditTrail</c>), or <c>ElarionDatabase</c> for a database. It is a name because the
    /// contracts of some capabilities are in packages the host may not reference.
    /// </summary>
    public required string Service { get; init; }

    /// <summary>The service's name with its namespace.</summary>
    internal string ServiceFullName { get; init; } = "";

    /// <summary>Whether the host can name the service: a module's internal port it cannot.</summary>
    internal bool IsServiceVisible { get; init; } = true;

    /// <summary>The database the module is written for, for the <see cref="ElarionHostRequirementKind.Database"/> of a module that names one; otherwise <see langword="null"/>.</summary>
    public ElarionDatabaseKind? Database { get; init; }

    /// <summary>
    /// The part the module declares for each database it supports (<c>[ModuleDatabasePart]</c>), for the
    /// <see cref="ElarionHostRequirementKind.Database"/> of a module with a part per database; otherwise empty, and
    /// <see cref="Database"/> names the one database the module is written for.
    /// </summary>
    public IReadOnlyList<ElarionModuleDatabasePart> DatabaseParts { get; init; } = [];

    /// <summary>
    /// The module's types that use the capability, in registration order: the handlers that declare it, and the types that
    /// inject a contract of it; empty for a required port.
    /// </summary>
    public IReadOnlyList<string> Handlers { get; init; } = [];

    /// <summary>The first use of the capability, which the start check names.</summary>
    internal ElarionCapabilityUse? FirstUse { get; init; }

    /// <summary>The contracts of the capability the module's types inject, by their full names.</summary>
    internal IReadOnlyList<string> Contracts { get; init; } = [];

    /// <summary>
    /// Why the module needs it: <c>required port</c>, the types that use the capability (<c>[Auditable] handlers: AddItem,
    /// RemoveItem</c>, <c>types that inject IJobs: ImportOrders</c>), or <c>written for PostgreSQL</c>.
    /// </summary>
    public required string Reason { get; init; }

    /// <summary>What the host does to provide it, as the start check says it (<c>reference Elarion.Auditing</c>).</summary>
    public required string Remedy { get; init; }

    /// <summary>What the host's registrations give the service: the names of its implementations, or the database the host names.</summary>
    public required IReadOnlyList<string> Implementations { get; init; }

    /// <summary>
    /// Whether the registrations provide it: exactly one implementation of a required port, at least one provider of a
    /// capability, the database the host names (or no SQL database: a host without one runs no migrations). A host refuses to start while a requirement of a module that is switched on is not provided;
    /// a database requirement holds for a module that is switched off too, since its migration stream runs either way.
    /// </summary>
    public required bool IsProvided { get; init; }

    /// <summary>The start check's sentence for a database requirement that is not provided, which names what is wrong.</summary>
    internal string? Gap { get; init; }
}

/// <summary>
/// The host requirements of the composed modules (spec 0055): every required port, the provider of every capability
/// they use, and the database a module or a composed part is written for (ADR-0209), read from the host's registrations
/// without building a provider. The start check refuses the requirements that are not provided, so a list written from it before start says what the
/// host will refuse.
/// </summary>
/// <example>
/// <code>
/// var builder = ReferenceHost.Compose("Host=unused");     // builder.AddElarion(…) called, not built
/// foreach (var requirement in ElarionHostRequirements.Of(builder.Services, "TimeTracking"))
///     Console.WriteLine($"{requirement.Service} ({requirement.Reason}): {requirement.Remedy}.");
/// // IOwnerDirectory (required port): register exactly one implementation.
/// // IAuditTrail ([Auditable] handlers: AddItem): reference Elarion.Auditing.
/// // ElarionDatabase (written for PostgreSQL): compose it into a host on PostgreSQL.
/// </code>
/// </example>
public static class ElarionHostRequirements {
    private const string PortRemedy = "register exactly one implementation";

    /// <summary>
    /// The host requirements of <paramref name="module"/>: its required ports by interface name, then the providers of
    /// its capabilities by capability, then its database and its parts' by part. A module that is not composed has none;
    /// one that is switched off has only its database, since its migrations run anyway.
    /// </summary>
    /// <param name="services">The host's registrations, after <c>AddElarion</c>.</param>
    /// <param name="module">
    /// The module's name, or <see cref="ElarionCapabilityUse.Host"/> for what the kernel services and the host's own classes use.
    /// </param>
    public static IReadOnlyList<ElarionHostRequirement> Of(IServiceCollection services, string module) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(module);
        return Listed(services)
            .Where(requirement => string.Equals(requirement.Module, module, StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>
    /// The host requirements of the host's own types and of every composed module that is switched on, by module, then as
    /// <see cref="Of(IServiceCollection, string)"/> orders them.
    /// </summary>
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
                ElarionHostRequirementKind.RequiredPort => requirement.Service,
                ElarionHostRequirementKind.Database => string.Empty,
                _ => requirement.Capability.ToString()
            }, StringComparer.Ordinal);
    }

    /// <summary>
    /// Every requirement the start check checks, in registration order: the required ports, then the capabilities in
    /// the order a module first used them, each with its types in registration order, then the database of each module and
    /// part that names one, in composition order.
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
                Service = port.Type.Name,
                ServiceFullName = port.Type.FullName ?? port.Type.Name,
                IsServiceVisible = port.Type.IsVisible,
                Reason = "required port",
                Remedy = PortRemedy,
                Implementations = implementations,
                IsProvided = implementations.Count == 1
            });
        }

        var uses = ElarionCapabilityUses.Of(services)
            // An optional use runs without the provider (an audit that does not require a trail), and a module that is
            // switched off does not run: neither is a requirement.
            .Where(static use => use.IsRequired)
            .GroupBy(static use => (use.Capability, use.Module));
        foreach (var group in uses) {
            if (ElarionComposition.ProviderOf(group.Key.Capability) is not { } provider)
                continue;

            var handlers = group.Select(static use => use.Handler).Distinct(StringComparer.Ordinal).ToList();
            var implementations = services
                .Where(descriptor => !descriptor.IsKeyedService
                                     && string.Equals(descriptor.ServiceType.FullName, provider.Contract, StringComparison.Ordinal))
                .Select(DescribeImplementation)
                .ToList();
            // A host may implement just what its modules inject, such as a scheduler of its own.
            if (implementations.Count == 0) implementations = OwnImplementations(services, group);
            // A delivery that ends in its consumer's transaction needs no inbox (spec 0127).
            if (group.Key.Capability == ElarionCapability.EventConsumers && TransactionalEventBus(services) is { } bus)
                implementations = [bus];
            requirements.Add(new ElarionHostRequirement {
                Module = group.Key.Module,
                Kind = ElarionHostRequirementKind.Capability,
                Capability = group.Key.Capability,
                Service = provider.Contract[(provider.Contract.LastIndexOf('.') + 1)..],
                ServiceFullName = provider.Contract,
                Handlers = handlers,
                FirstUse = group.First(),
                Contracts = [.. group.Select(static use => use.Contract?.FullName).OfType<string>().Distinct(StringComparer.Ordinal)],
                Reason = ReasonOf(group.Key.Capability, group),
                Remedy = provider.Remedy,
                Implementations = implementations,
                IsProvided = implementations.Count > 0
            });
        }

        AddDatabases(services, requirements);
        return requirements;
    }

    // What implements the contracts the uses inject, when there is one for each of them and no use declares the capability.
    private static List<string> OwnImplementations(IServiceCollection services, IEnumerable<ElarionCapabilityUse> uses) {
        var implementations = new List<string>();
        foreach (var contract in uses.Select(static use => use.Contract).Distinct()) {
            var own = contract is null ? null : services.LastOrDefault(descriptor =>
                !descriptor.IsKeyedService
                && (descriptor.ServiceType == contract
                    || (descriptor.ServiceType.IsConstructedGenericType && descriptor.ServiceType.GetGenericTypeDefinition() == contract)));
            if (own is null) return [];

            implementations.Add(DescribeImplementation(own));
        }

        return implementations;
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

        foreach (var module in description.Modules) {
            if (module.DatabaseParts.Count > 0)
                requirements.Add(DatabasePartsRequirement(module, description.Database));
            else if (module.Database is { } database)
                requirements.Add(DatabaseRequirement(module.Name, database, description.Database));
        }
    }

    // Whether the host runs a module's migration stream: on a SQL database. A host without one runs no migrations, and
    // one that names no database is refused for that alone.
    private static bool Migrates(ElarionDatabaseKind? host) {
        return host is ElarionDatabaseKind.PostgreSql or ElarionDatabaseKind.Sqlite;
    }

    private static ElarionHostRequirement DatabaseRequirement(string module, ElarionDatabaseKind database, ElarionDatabaseKind? host) {
        var name = ElarionDatabases.Display(database);
        var remedy = $"compose it into a host on {name}";
        var gap = Migrates(host) && host != database
            ? $"Module {module} is written for {name}, and the host's database is {ElarionDatabases.Display(host!.Value)}: {remedy}."
            : null;
        return new ElarionHostRequirement {
            Module = module,
            Kind = ElarionHostRequirementKind.Database,
            Service = nameof(ElarionDatabase),
            ServiceFullName = typeof(ElarionDatabase).FullName!,
            Database = database,
            Reason = $"written for {name}",
            Remedy = remedy,
            Implementations = host is { } kind ? [ElarionDatabases.Display(kind)] : [],
            Gap = gap,
            IsProvided = gap is null
        };
    }

    // A module with a part per database (ADR-0209): the host composes the part for its own database, only that one, at
    // the module's version. One sentence says the first thing wrong, since each later one follows from it.
    private static ElarionHostRequirement DatabasePartsRequirement(ElarionComposedModule module, ElarionDatabaseKind? host) {
        var declared = module.DatabaseParts.OrderBy(static p => p.Database).ToList();
        var names = declared.Select(static p => ElarionDatabases.Display(p.Database)).ToList();
        var composed = module.Parts
            .Select(part => (Part: part, Declared: declared.FirstOrDefault(d =>
                string.Equals(d.Assembly, part.Name, StringComparison.OrdinalIgnoreCase))))
            .Where(static p => p.Declared is not null)
            .Select(static p => (p.Part, Database: p.Declared!.Database))
            .OrderBy(static p => p.Database)
            .ToList();
        var gap = Migrates(host) ? DatabasePartsGap(module, declared, composed, host!.Value) : null;
        return new ElarionHostRequirement {
            Module = module.Name,
            Kind = ElarionHostRequirementKind.Database,
            Service = nameof(ElarionDatabase),
            ServiceFullName = typeof(ElarionDatabase).FullName!,
            DatabaseParts = declared,
            Reason = declared.Count == 1
                ? $"written for {names[0]}, in its part {declared[0].Assembly}"
                : $"written for {Join(names)}, a part for each",
            Remedy = string.Join(", ", declared.Select(static p => $"reference {p.Assembly} on {ElarionDatabases.Display(p.Database)}")),
            Implementations = composed.Select(static p => p.Part.Name).ToList(),
            Gap = gap,
            IsProvided = gap is null
        };
    }

    private static string? DatabasePartsGap(ElarionComposedModule module, List<ElarionModuleDatabasePart> declared,
        List<(ElarionComposedAssembly Part, ElarionDatabaseKind Database)> composed, ElarionDatabaseKind host) {
        var hostName = ElarionDatabases.Display(host);
        var databases = composed.Select(static p => p.Database).Distinct().ToList();
        if (databases.Count > 1) {
            var named = databases.Select(kind => $"{ElarionDatabases.Display(kind)} ("
                                                + string.Join(", ", composed.Where(p => p.Database == kind).Select(static p => p.Part.Name))
                                                + ")").ToList();
            return $"Module {module.Name} has parts for {Join(named)}: reference only the part for the host's database.";
        }

        if (declared.FirstOrDefault(p => p.Database == host) is not { } own) {
            var supported = Join(declared.Select(static p => ElarionDatabases.Display(p.Database)).ToList());
            return $"Module {module.Name} has no part for {hostName}, only for {supported}: compose it into a host on {supported}.";
        }

        if (composed.FirstOrDefault(p => p.Database != host) is { Part: not null } other)
            return $"Module {module.Name}'s part {other.Part.Name} is written for {ElarionDatabases.Display(other.Database)}, and the "
                   + $"host's database is {hostName}: reference {own.Assembly} instead.";

        if (composed.Count == 0)
            return $"Module {module.Name}'s part for {hostName} is not referenced: reference {own.Assembly}.";

        // The part implements the module's internal store, which changes with the module: built against another version,
        // it fails at run time instead.
        var part = composed[0].Part;
        if (!SameVersion(part.Version, module.Assembly.Version))
            return $"Module {module.Name}'s part {part.Name} is version {part.Version}, and the module is version "
                   + $"{module.Assembly.Version}: reference {part.Name} of the module's version.";

        return null;
    }

    // Versions compare without their build metadata (the commit SemVer appends after '+').
    private static bool SameVersion(string left, string right) {
        static string Core(string version) {
            var plus = version.IndexOf('+');
            return plus < 0 ? version : version[..plus];
        }

        return string.Equals(Core(left), Core(right), StringComparison.OrdinalIgnoreCase);
    }

    private static string Join(IReadOnlyList<string> items) {
        return items.Count == 1 ? items[0] : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];
    }

    /// <summary>The name of a contract as a sentence says it: <c>IQueue</c> for <c>IQueue&lt;T&gt;</c>.</summary>
    internal static string NameOf(Type contract) {
        var arity = contract.Name.IndexOf('`');
        return arity < 0 ? contract.Name : contract.Name[..arity];
    }

    internal static string DescribeImplementation(ServiceDescriptor descriptor) {
        return descriptor.ImplementationType?.Name
               ?? descriptor.ImplementationInstance?.GetType().Name
               ?? "a factory";
    }

    /// <summary>The host's bus of integration events when it is an <see cref="ITransactionalEventBus"/>.</summary>
    internal static string? TransactionalEventBus(IServiceCollection services) {
        var bus = services.LastOrDefault(static descriptor =>
            !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IIntegrationEventBus))?.ImplementationType;
        return bus is not null && typeof(ITransactionalEventBus).IsAssignableFrom(bus) ? bus.Name : null;
    }

    // What declares the capability, then what injects a contract of it, by contract.
    private static string ReasonOf(ElarionCapability capability, IEnumerable<ElarionCapabilityUse> uses) {
        return string.Join("; ", uses
            .GroupBy(static use => use.Contract is { } contract ? NameOf(contract) : null)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(group => (group.Key is null ? HandlersThat(capability) : $"types that inject {group.Key}") + ": "
                             + string.Join(", ", group.Select(static use => use.Handler).Distinct(StringComparer.Ordinal))));
    }

    private static string HandlersThat(ElarionCapability capability) {
        return capability switch {
            ElarionCapability.Validation => "handlers that validate their request",
            ElarionCapability.Resilience => "[Resilient] handlers",
            ElarionCapability.Idempotency => "idempotent handlers",
            ElarionCapability.EventConsumers => "handlers that consume an integration event",
            ElarionCapability.Auditing => "[Auditable] handlers",
            ElarionCapability.FeatureFlags => "handlers behind a feature gate",
            ElarionCapability.Transactions => "handlers that run in a transaction",
            ElarionCapability.ProtectedColumns => "types that protect columns",
            ElarionCapability.Jobs => "jobs",
            ElarionCapability.Queues => "handlers of a queue's messages",
            ElarionCapability.Journals => "consumers of a journal",
            ElarionCapability.Workflows => "workflows",
            ElarionCapability.DurableObjects => "durable objects",
            ElarionCapability.RateLimiting => "[RateLimit] operations",
            ElarionCapability.ClientCommands => "client commands",
            ElarionCapability.Devices => "commands to devices",
            ElarionCapability.Settings => "classes that declare settings",
            ElarionCapability.ResourceGrants => "resource filters with shares",
            ElarionCapability.Mail => "types that send mails",
            ElarionCapability.Webhooks => "types that send webhooks",
            ElarionCapability.WebhookReceivers => "receivers of webhooks",
            _ => $"handlers that use {capability}"
        };
    }
}
