using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Compile-time lifetime classification for what outlives the work it does, a singleton handler (ADR-0066,
/// ELSG011/ELSG012) and an actor (ADR-0323, ELACT015): what the generator can PROVE about a constructor dependency's
/// registered lifetime. Sources, in order: the curated framework tables below (verified against the actual
/// <c>AddElarion*</c>/<c>TryAdd*</c> registrations), then in-compilation <c>[Service(Scope = …)]</c> facts. Anything
/// else is Unknown. Unknown fails the build of a singleton handler, because a captive scoped dependency there must be
/// impossible to ship; an actor has a scope, so for it unknown is allowed.
/// </summary>
internal static class ServiceLifetimeKnowledge {
    internal enum Classification {
        Singleton,
        ScopedOrTransient,
        Unknown
    }

    // ServiceScope: Scoped = 0, Singleton = 1, Transient = 2. Only Singleton is safe to capture.
    internal const int SingletonScope = 1;

    // Framework services registered singleton (verified registrations). Fully-qualified format WITHOUT the
    // global:: prefix is not used here — entries match ISymbol.ToDisplayString(FullyQualifiedFormat).
    private static readonly string[] SingletonExact = [
        "global::System.TimeProvider",
        "global::Elarion.Abstractions.Serialization.IElarionJsonSerialization",
        "global::Elarion.Abstractions.Resilience.IResiliencePipelineRunner",
        "global::Elarion.Abstractions.Resilience.IResiliencePolicyCatalog",
        "global::Microsoft.Extensions.Logging.ILoggerFactory",
        "global::Microsoft.Extensions.Configuration.IConfiguration",
        "global::System.IServiceProvider"
    ];

    // Open-generic framework singletons, matched on the constructed name's prefix.
    private static readonly string[] SingletonPrefixes = [
        "global::Microsoft.Extensions.Logging.ILogger<",
        "global::Microsoft.Extensions.Options.IOptions<",
        "global::Microsoft.Extensions.Options.IOptionsMonitor<",
        "global::Microsoft.Extensions.Options.IOptionsFactory<"
    ];

    // Framework services registered scoped (or otherwise per-dispatch): a singleton handler or an actor holding one is a
    // captive-dependency bug. ServiceLifetimeKnowledgeTests compares the table with the framework's registrations.
    private static readonly string[] ScopedExact = [
        "global::Elarion.Abstractions.Pipeline.IUnitOfWork",
        "global::Elarion.Abstractions.Pipeline.IAfterCommit",
        "global::Elarion.Abstractions.Identity.ICurrentUser",
        "global::Elarion.Abstractions.Identity.IPeopleDirectory",
        "global::Elarion.Abstractions.Identity.ISignIns",
        "global::Elarion.Abstractions.MultiTenancy.ITenantContext",
        "global::Elarion.Abstractions.Stores.IScopeStore",
        "global::Elarion.Abstractions.MultiTenancy.ITenantResolver",
        "global::Elarion.Abstractions.Idempotency.IIdempotencyKeyAccessor",
        "global::Elarion.Abstractions.Idempotency.IIdempotencyKeySeed",
        "global::Elarion.Abstractions.Idempotency.IIdempotencyStore",
        "global::Elarion.Abstractions.Authorization.IAuthorizer",
        "global::Elarion.Abstractions.Authorization.IPermissionChecker",
        "global::Elarion.Abstractions.Authorization.IResourceAuthorizer",
        "global::Elarion.Abstractions.Authorization.IResourceGrantStore",
        "global::Elarion.Abstractions.Validation.IRequestValidator",
        "global::Elarion.Abstractions.Caching.IHandlerCache",
        "global::Elarion.Abstractions.Features.IFeatureFlagService",
        "global::Elarion.Abstractions.Features.IBackendFeatureFlagEvaluator",
        "global::Elarion.Abstractions.Auditing.IAuditTrail",
        "global::Elarion.Abstractions.Auditing.IAuditTrailReader",
        "global::Elarion.Abstractions.Auditing.IAuditTrailVerifier",
        "global::Elarion.Abstractions.Auditing.IAuditScope",
        "global::Elarion.Auditing.AuditScope",
        "global::Elarion.Authorization.ClaimsAuthorizer",
        "global::Elarion.Authorization.ClaimsPermissionChecker",
        "global::Elarion.Identity.ClaimsPrincipalCurrentUser",
        "global::Elarion.Pipeline.OperationAdmission",
        "global::Elarion.Pipeline.AfterCommitWork",
        "global::Elarion.Abstractions.Features.VariantResolutionCache",
        "global::Elarion.Abstractions.Diagnostics.IHandlerContextEnricher",
        "global::Elarion.Abstractions.Dispatch.IOperationAdmission",
        "global::Elarion.Abstractions.Hosting.IPublicBaseUrl",
        "global::Elarion.Abstractions.IHandlerSender",
        "global::Elarion.Abstractions.IOperationSender",
        "global::Elarion.Abstractions.IUploadedFiles",
        "global::Elarion.Abstractions.IDeclaredUploadConstraints",
        // What is durable: each writes on the scope's session.
        "global::Elarion.Abstractions.Messaging.IDomainEventBus",
        "global::Elarion.Abstractions.Messaging.IIntegrationEventBus",
        "global::Elarion.Abstractions.Queues.IQueueControl",
        "global::Elarion.Abstractions.Queues.IQueueStore",
        "global::Elarion.Abstractions.Queues.IMessageContext",
        "global::Elarion.Abstractions.Journals.IJournalControl",
        "global::Elarion.Abstractions.Journals.IJournalStore",
        "global::Elarion.Abstractions.Jobs.IJobs",
        "global::Elarion.Abstractions.Jobs.ISchedules",
        "global::Elarion.Abstractions.Jobs.IJobContext",
        "global::Elarion.Abstractions.Jobs.IJobStore",
        "global::Elarion.Jobs.JobRun",
        "global::Elarion.Abstractions.DurableObjects.IDurableObjects",
        "global::Elarion.Abstractions.DurableObjects.IDurableObjectCalls",
        "global::Elarion.Abstractions.Workflows.IWorkflows",
        "global::Elarion.Abstractions.Connections.IClientCalls",
        "global::Elarion.Abstractions.Connections.IClientCommands",
        "global::Elarion.Abstractions.Connections.IClientCommandInbox",
        "global::Elarion.Abstractions.Mail.IMailer",
        "global::Elarion.Abstractions.Webhooks.IWebhookPublisher",
        "global::Elarion.Abstractions.Webhooks.IWebhookSources",
        "global::Elarion.Queues.MessageHold",
        "global::Elarion.Queues.MessageRun",
        "global::Elarion.Abstractions.Coordination.ICommitHints",
        // The packages. A store that one provider registers per scope counts as scoped, so changing the provider changes no code.
        // ISqlDatabase and ISqlOwnStoreDatabase are not here: they hold no connection, and an application has them as singletons
        // unless each tenant has a database of its own.
        "global::Elarion.ClientEvents.ClientEventSubscriptionResolver",
        "global::Elarion.Agents.AgentCaller",
        "global::Elarion.Agents.AgentSessions",
        "global::Elarion.Sql.ISqlSession",
        "global::Elarion.Sql.ISqlOwnStoreSession",
        "global::Elarion.Sql.ISqlSessionEnlistment",
        "global::Elarion.Sql.Tenancy.ITenantJobs",
        "global::Elarion.Sql.Tenancy.ITenantLoop",
        "global::Elarion.Settings.ISettingsManager",
        "global::Elarion.Settings.ISettingResolver",
        "global::Elarion.Settings.ISettingNormalizer",
        "global::Elarion.Settings.ISettingReprotector",
        "global::Elarion.Settings.ISettingsStore",
        "global::Elarion.Settings.Sql.ISqlSettingsChangeNotifier",
        "global::Elarion.Authorization.EntityFrameworkCore.IResourceGrantSource",
        "global::Elarion.Blobs.IBlobStore",
        "global::Elarion.Blobs.IBlobLifecycle",
        "global::Elarion.Blobs.IStagedUploadStore",
        "global::Elarion.Devices.IDevices",
        "global::Elarion.Devices.IDeviceCalls",
        "global::Elarion.Devices.IDeviceCommands",
        "global::Elarion.Devices.IDeviceConfigurations",
        "global::Elarion.Devices.IDeviceNotes",
        "global::Elarion.Devices.IDeviceUpdates",
        "global::Elarion.Devices.Updates.IDeviceReleases",
        "global::Elarion.AppPasswords.IAppPasswords",
        "global::Elarion.AppPasswords.IServiceAccounts",
        "global::Elarion.AppPasswords.IServiceAccountPrincipals",
        "global::Elarion.CalDav.ICalDavPublisher",
        "global::Elarion.CardDav.ICardDavPublisher",
        "global::Elarion.WebDav.IDavCollectionStore",
        "global::Elarion.WebPush.IPushSubscriptionStore",
        "global::Elarion.WebPush.IWebPushSender",
        "global::Elarion.WebPush.IWebPushQueue",
        "global::Elarion.WebPush.WebPushSubscriptionService",
        "global::Elarion.Mail.IMailAccounts",
        "global::Elarion.Spreadsheets.SpreadsheetReader"
    ];

    // Scoped per-dispatch open generics (validators, typed handlers resolved mid-chain).
    private static readonly string[] ScopedPrefixes = [
        "global::Elarion.Abstractions.IHandler<",
        "global::Elarion.Abstractions.IStreamHandler<",
        "global::Elarion.Abstractions.IOperation<",
        "global::Elarion.Abstractions.IStreamOperation<",
        "global::Elarion.Abstractions.Queues.IQueue<",
        "global::Elarion.Abstractions.Queues.IOutsideConsumer<",
        "global::Elarion.Abstractions.Journals.IJournal<",
        "global::Elarion.Abstractions.Journals.IJournalReader<",
        "global::Elarion.Sql.ISqlPrincipalDirectory<",
        "global::Microsoft.Extensions.Options.IOptionsSnapshot<"
    ];

    /// <summary>
    /// Classifies one constructor-dependency type. <paramref name="serviceScopeFacts"/> maps contract FQN →
    /// <c>ServiceScope</c> value for unambiguous in-compilation <c>[Service]</c> declarations.
    /// </summary>
    public static Classification Classify(
        ITypeSymbol dependency,
        SymbolDisplayFormat fmt,
        IReadOnlyDictionary<string, int> serviceScopeFacts) {
        // EF DbContext-derived dependencies are per-scope by construction (AddDbContext default), regardless of
        // how the app names them.
        for (var current = dependency as INamedTypeSymbol; current is not null; current = current.BaseType)
            if (current.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ==
                "global::Microsoft.EntityFrameworkCore.DbContext")
                return Classification.ScopedOrTransient;

        var fqn = dependency.ToDisplayString(fmt);
        if (SingletonExact.Contains(fqn, StringComparer.Ordinal))
            return Classification.Singleton;

        foreach (var prefix in SingletonPrefixes)
            if (fqn.StartsWith(prefix, StringComparison.Ordinal))
                return Classification.Singleton;

        if (ScopedExact.Contains(fqn, StringComparer.Ordinal))
            return Classification.ScopedOrTransient;

        foreach (var prefix in ScopedPrefixes)
            if (fqn.StartsWith(prefix, StringComparison.Ordinal))
                return Classification.ScopedOrTransient;

        if (serviceScopeFacts.TryGetValue(fqn, out var scope))
            return scope == SingletonScope ? Classification.Singleton : Classification.ScopedOrTransient;

        return Classification.Unknown;
    }

    /// <summary>Whether a <c>[Service]</c> of the compilation declares the contract, and not as a singleton.</summary>
    public static bool IsDeclaredShorter(string fqn, IReadOnlyDictionary<string, int> serviceScopeFacts) {
        return serviceScopeFacts.TryGetValue(fqn, out var scope) && scope != SingletonScope;
    }
}
