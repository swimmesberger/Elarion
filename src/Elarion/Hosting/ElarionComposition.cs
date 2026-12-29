using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Features;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Workflows;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Protection;
using Elarion.Abstractions.Resilience;
using Elarion.Abstractions.Scheduling;
using Elarion.Abstractions.Validation;
using Elarion.Abstractions.Webhooks;
using Elarion.Authorization;
using Elarion.Diagnostics;
using Elarion.Identity;
using Elarion.Idempotency;
using Elarion.Pipeline;
using Elarion.Scheduling;
using Elarion.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Hosting;

/// <summary>
/// The composition entry (ADR-0152). The host's generated <c>AddElarion</c> calls <see cref="Compose"/>: the host's
/// choices first, then the generated composition of every module, kernel service and package default, then the
/// framework's own defaults, and last the start check, which refuses to start a host with a gap before any other
/// hosted service touches infrastructure.
/// </summary>
/// <remarks>Called by generated code; an application calls <c>builder.AddElarion(…)</c>.</remarks>
public static class ElarionComposition {
    /// <summary>
    /// Composes the host: runs <paramref name="configure"/> (the host's <c>Use…</c> calls), then
    /// <paramref name="compose"/> (the generated composition), then the framework defaults, and registers the start
    /// check. A host composes once; a second call throws.
    /// </summary>
    /// <param name="builder">The host's application builder.</param>
    /// <param name="configure">The host's choices: its database, and the options of the packages it uses.</param>
    /// <param name="compose">The generated composition of the host's bootstrapper.</param>
    /// <param name="buildProvider">
    /// Builds the host's default service provider, validating it when the flag is set: the generated entry passes the
    /// container's own, which the host references and Elarion core does not.
    /// </param>
    /// <returns>The composition's builder.</returns>
    public static IElarionBuilder Compose(
        IHostApplicationBuilder builder,
        Action<IElarionBuilder>? configure,
        Action<IElarionBuilder> compose,
        Func<IServiceCollection, bool, IServiceProvider> buildProvider) {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(compose);
        ArgumentNullException.ThrowIfNull(buildProvider);

        if (builder.Services.Any(static descriptor => descriptor.ServiceType == typeof(ElarionStartCheck)))
            throw new InvalidOperationException("AddElarion composes the host once; it was called twice.");

        var elarion = new ElarionBuilder(builder.Services, builder.Configuration, builder.Environment);
        configure?.Invoke(elarion);
        compose(elarion);
        AddCompositionDocument(elarion);
        AddFrameworkDefaults(elarion);
        AddChecks(builder, elarion, buildProvider);
        return elarion;
    }

    /// <summary>
    /// Declares that <paramref name="module"/> requires <paramref name="port"/> (ADR-0153): the host refuses to start
    /// unless exactly one implementation is registered. Called by the generated composition for every
    /// <c>[RequiredPort]</c> of a composed module that is switched on.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="module">The module that requires the port.</param>
    /// <param name="port">The port's interface.</param>
    public static void RequirePort(this IElarionBuilder elarion, string module, Type port) {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentException.ThrowIfNullOrWhiteSpace(module);
        ArgumentNullException.ThrowIfNull(port);

        elarion.Services.AddSingleton(new ElarionPort { Module = module, Type = port, IsRequired = true });
    }

    /// <summary>
    /// Declares that <paramref name="module"/> owns the extension point <paramref name="point"/> (ADR-0153): any number
    /// of contributions, consumed as a set; none is a designed empty state, not a gap. Called by the generated
    /// composition for every <c>[ExtensionPoint]</c> of a composed module that is switched on.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="module">The module that owns the point.</param>
    /// <param name="point">The point's interface.</param>
    public static void DeclareExtensionPoint(this IElarionBuilder elarion, string module, Type point) {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentException.ThrowIfNullOrWhiteSpace(module);
        ArgumentNullException.ThrowIfNull(point);
        elarion.Services.AddSingleton(new ElarionPort { Module = module, Type = point, IsRequired = false });
    }

    /// <summary>
    /// Registers what the build knows of the composition (ADR-0163): the host's assembly and every composed module with
    /// its assemblies, dependencies, switch, schema and ports, switched off or not. Called once by the generated
    /// composition; the <c>composition</c> command writes it as the composition document.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="description">The build's description of the composition.</param>
    public static void Describe(this IElarionBuilder elarion, ElarionCompositionDescription description) {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentNullException.ThrowIfNull(description);
        elarion.Services.AddSingleton(description);
    }

    // The composition document's command, and the database kind the host named, which only the composition knows.
    private static void AddCompositionDocument(ElarionBuilder elarion) {
        var services = elarion.Services;
        for (var i = services.Count - 1; i >= 0; i--)
            if (services[i].ServiceType == typeof(ElarionCompositionDescription) &&
                services[i].ImplementationInstance is ElarionCompositionDescription description) {
                services[i] = ServiceDescriptor.Singleton(description with { Database = elarion.Database?.Kind });
                break;
            }

        services.AddSingleton<IElarionCommand>(CompositionCommand.Instance);
    }

    // The framework's own defaults, after the modules and packages: every TryAdd defers to what the host or a package
    // registered first.
    private static void AddFrameworkDefaults(ElarionBuilder elarion) {
        var services = elarion.Services;
        services.AddElarionHandlerSender();
        services.AddElarionOperationSender();
        services.AddElarionOperationAdmission();
        services.AddElarionAfterCommit();
        services.AddElarionJobContext();
        services.AddElarionErrorContractMonitor();
        services.AddElarionClaimsCurrentUser();
        services.AddElarionSignIns();
        services.AddElarionAuthorization();
        services.AddElarionIdempotency();
        services.TryAddTimeProvider();
        services.TryAddPublicBaseUrl();
        elarion.CheckAtStart(ConfiguredPublicBaseUrl.StartCheck);
        // A node timer is module content (spec 0069): its service runs when a composed module that is switched on has one,
        // and needs no capability, provider or database.
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(NodeTimerDescriptor)))
            services.AddElarionNodeTimers();
    }

    // Scoped, so an application's replacement may read the scope's tenant (ADR-0205); the configured value is read once.
    private static void TryAddPublicBaseUrl(this IServiceCollection services) {
        services.TryAddSingleton<ConfiguredPublicBaseUrl>();
        services.TryAddScoped<IPublicBaseUrl>(static sp => sp.GetRequiredService<ConfiguredPublicBaseUrl>());
    }

    private static void TryAddTimeProvider(this IServiceCollection services) {
        if (services.All(static descriptor => descriptor.ServiceType != typeof(TimeProvider)))
            services.AddSingleton(TimeProvider.System);
    }

    // The checks every composition runs (ADR-0152): the provider factory refuses to build a provider for a composition
    // with a gap (no database, a capability without its provider, a required port without exactly one implementation),
    // and the start check, the first hosted service, refuses to start without the database's connection string or with
    // a gap a package's check finds in the built provider.
    private static void AddChecks(
        IHostApplicationBuilder builder,
        ElarionBuilder elarion,
        Func<IServiceCollection, bool, IServiceProvider> buildProvider) {
        var services = elarion.Services;
        var database = elarion.Database;
        var checks = elarion.StartChecks.ToArray();
        builder.ConfigureContainer(
            new ElarionServiceProviderFactory(database, elarion.Environment.IsDevelopment(), buildProvider));
        // First, so it runs before every hosted service the host or a package registered, migrations included.
        services.Insert(0, ServiceDescriptor.Singleton<IHostedService, ElarionStartCheck>(
            sp => new ElarionStartCheck(sp, services, database, checks)));
        services.AddSingleton<ElarionStartCheck>(static sp =>
            sp.GetServices<IHostedService>().OfType<ElarionStartCheck>().First());

        // Second, before everything that needs the database (ADR-0272). SQLite is a file, which is there or not.
        var limit = elarion.Options<DatabaseStartWaitOptions>().Limit;
        if (database is { Kind: ElarionDatabaseKind.PostgreSql, ConnectionString: not null } && limit > TimeSpan.Zero)
            services.Insert(1, ServiceDescriptor.Singleton<IHostedService, DatabaseStartWait>(
                sp => new DatabaseStartWait(sp.GetService<IDatabaseProbe>(), limit, sp.GetRequiredService<TimeProvider>(),
                    sp.GetService<ILogger<DatabaseStartWait>>() ?? NullLogger<DatabaseStartWait>.Instance)));
    }

    /// <summary>The service each capability needs, and what the host does when it is missing.</summary>
    internal static (string Contract, string Remedy)? ProviderOf(ElarionCapability capability) {
        return capability switch {
            ElarionCapability.Validation => (Name<IRequestValidator>(), "reference Elarion.Validation"),
            ElarionCapability.Caching => (Name<IHandlerCache>(),
                "reference Elarion.Caching, or Elarion.Caching.PostgreSql"),
            ElarionCapability.Resilience => (Name<IResiliencePipelineRunner>(), "reference Elarion.Resilience"),
            ElarionCapability.Idempotency => (Name<IIdempotencyStore>(),
                "run the host on PostgreSQL (UsePostgreSql), or call UseInMemory()"),
            // With the durable bus no inbox is needed; ElarionHostRequirements asks for that first.
            ElarionCapability.EventConsumers => (Name<IIdempotencyStore>(),
                "reference Elarion.Messaging.Journals and name a SQL database for durable events, or give the host's "
                + "other event bus an inbox: run it on PostgreSQL (UsePostgreSql), or call UseInMemory()"),
            ElarionCapability.Auditing => (Name<IAuditTrail>(), "reference Elarion.Auditing, and run the host on PostgreSQL (UsePostgreSql)"),
            ElarionCapability.FeatureFlags => (Name<IFeatureFlagService>(), "declare the flag in a composed module"),
            ElarionCapability.Transactions => (Name<IUnitOfWork>(),
                "name the database with UsePostgreSql, UseSqlite or UseInMemory"),
            ElarionCapability.ProtectedColumns => (Name<IColumnProtector>(),
                "reference Elarion.DataProtection, or register an IColumnProtector"),
            // Elarion.Jobs registers its store only on a SQL database (ADR-0221): without either, a job is refused.
            ElarionCapability.Jobs => (Name<IJobs>(),
                "reference Elarion.Jobs, and name a SQL database with UsePostgreSql or UseSqlite"),
            ElarionCapability.Queues => (Name<IQueueStore>(),
                "reference Elarion.Queues, and name a SQL database with UsePostgreSql or UseSqlite"),
            ElarionCapability.Journals => (Name<IJournalStore>(),
                "reference Elarion.Journals, and name a SQL database with UsePostgreSql or UseSqlite"),
            // Elarion.Workflows registers IWorkflows only on a SQL database, on the job store (spec 0083, FR-002).
            ElarionCapability.Workflows => (Name<IWorkflows>(),
                "reference Elarion.Workflows, and name a SQL database with UsePostgreSql or UseSqlite"),
            // Elarion.DurableObjects registers IDurableObjects on PostgreSQL only (spec 0074, FR-028).
            ElarionCapability.DurableObjects => (Name<IDurableObjects>(),
                "reference Elarion.DurableObjects, and run the host on PostgreSQL (UsePostgreSql)"),
            ElarionCapability.RateLimiting => (Name<IOperationRateLimiter>(),
                "reference Elarion.RateLimiting, and register each policy with AddElarionRateLimit"),
            // Elarion.ClientCommands registers IClientCommands on PostgreSQL only (spec 0144, FR-021).
            ElarionCapability.ClientCommands => (Name<IClientCommands>(),
                "reference Elarion.ClientCommands, and run the host on PostgreSQL (UsePostgreSql); a test host calls "
                + "AddElarionInMemoryClientCommands()"),
            ElarionCapability.ClientCalls => (Name<IClientCalls>(),
                "reference Elarion.Connections"),
            ElarionCapability.IntegrationEvents => (Name<IIntegrationEventBus>(),
                "reference Elarion.Messaging.Journals, and name a SQL database with UsePostgreSql or UseSqlite; a host without "
                + "one calls AddElarionInMemoryEventBus()"),
            ElarionCapability.ResourceGrants => (Name<IResourceGrantStore>(),
                "run the host on PostgreSQL (UsePostgreSql)"),
            // The contracts of packages this one does not reference.
            ElarionCapability.Agents => ("Elarion.Agents.AgentSessions", "reference Elarion.Agents"),
            ElarionCapability.Settings => ("Elarion.Settings.ISettingsManager",
                "reference Elarion.Settings, and name the database with UsePostgreSql, UseSqlite or UseInMemory"),
            ElarionCapability.AppPasswords => ("Elarion.AppPasswords.IAppPasswords",
                "reference Elarion.AppPasswords, and run the host on PostgreSQL (UsePostgreSql); a test host calls "
                + "AddElarionAppPasswords() and AddElarionInMemoryAppPasswordStore()"),
            ElarionCapability.Devices => ("Elarion.Devices.IDevices",
                "reference Elarion.Devices, and run the host on PostgreSQL (UsePostgreSql); a test host calls "
                + "AddElarionInMemoryDevices()"),
            ElarionCapability.DeviceUpdates => ("Elarion.Devices.Updates.IDeviceReleases",
                "reference Elarion.Devices.Updates, and run the host on PostgreSQL (UsePostgreSql)"),
            // Elarion.Mail registers IMailer on a SQL database (spec 0158, FR-056).
            ElarionCapability.Mail => (Name<IMailer>(),
                "reference Elarion.Mail, and run the host on PostgreSQL or SQLite (UsePostgreSql, UseSqlite)"),
            // Elarion.Webhooks registers IWebhookPublisher on PostgreSQL only (spec 0159, FR-038).
            ElarionCapability.Webhooks => (Name<IWebhookPublisher>(),
                "reference Elarion.Webhooks, and run the host on PostgreSQL (UsePostgreSql); it does not run on SQLite"),
            // Elarion.WebhookReceivers.AspNetCore registers IWebhookReceivers on PostgreSQL only (spec 0160, FR-020).
            ElarionCapability.WebhookReceivers => (Name<IWebhookReceivers>(),
                "reference Elarion.WebhookReceivers.AspNetCore, and run the host on PostgreSQL (UsePostgreSql); it does not run on SQLite"),
            _ => null
        };

        static string Name<TContract>() {
            return typeof(TContract).FullName!;
        }
    }

    internal static string Describe(ElarionCapability capability) {
        return capability switch {
            ElarionCapability.Validation => "validates its request",
            ElarionCapability.Caching => "caches its results",
            ElarionCapability.Resilience => "is [Resilient]",
            ElarionCapability.Idempotency => "is idempotent",
            ElarionCapability.EventConsumers => "consumes an integration event",
            ElarionCapability.Auditing => "is [Auditable]",
            ElarionCapability.FeatureFlags => "is behind a feature gate",
            ElarionCapability.Transactions => "runs in a transaction",
            ElarionCapability.ProtectedColumns => "protects columns",
            ElarionCapability.Jobs => "is a job",
            ElarionCapability.Queues => "takes the messages of a queue",
            ElarionCapability.Journals => "consumes a journal",
            ElarionCapability.Workflows => "is a workflow",
            ElarionCapability.DurableObjects => "is a durable object",
            ElarionCapability.RateLimiting => "names a rate limit policy ([RateLimit])",
            ElarionCapability.ClientCommands => "is a client command",
            ElarionCapability.Settings => "declares settings",
            ElarionCapability.ResourceGrants => "reads shares ([ResourceFilter(Shared = true)])",
            ElarionCapability.Mail => "sends mails",
            ElarionCapability.Webhooks => "sends webhooks",
            ElarionCapability.WebhookReceivers => "receives webhooks",
            _ => "uses " + capability
        };
    }
}
