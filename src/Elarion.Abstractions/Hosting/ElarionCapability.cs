namespace Elarion.Abstractions.Hosting;

/// <summary>
/// A capability the application uses and a provider must register (ADR-0152, ADR-0306): a handler declares it, the framework
/// attaches it, or a type injects a contract that names it (<see cref="UsesCapabilityAttribute"/>). The generated
/// registration records each use; the composition entry calls the default registration of the packages the host
/// references, which registers a store only for a capability that is used, and the host refuses to start when a used
/// capability has no provider.
/// </summary>
/// <remarks>
/// The values are fixed: a module's generated registration holds them as compiled constants, so a module built against an
/// earlier version must name the same capability on a newer host. A removed member's value is never reused.
/// </remarks>
public enum ElarionCapability {
    /// <summary>A request carries validation attributes: an <c>IRequestValidator</c> (Elarion.Validation).</summary>
    Validation = 0,

    /// <summary>A handler is <c>[Cacheable]</c> or invalidates a cache: an <c>IHandlerCache</c> (Elarion.Caching).</summary>
    Caching = 1,

    /// <summary>A handler is <c>[Resilient]</c>: an <c>IResiliencePipelineRunner</c> (Elarion.Resilience).</summary>
    Resilience = 2,

    /// <summary>A handler is <c>[Idempotent]</c>: an <c>IIdempotencyStore</c>.</summary>
    Idempotency = 3,

    /// <summary>A handler is <c>[Auditable]</c>: an <c>IAuditTrail</c> (Elarion.Auditing).</summary>
    Auditing = 4,

    /// <summary>A handler is behind a <c>[FeatureGate]</c>: an <c>IFeatureFlagService</c>.</summary>
    FeatureFlags = 5,

    /// <summary>A command runs in a transaction: an <c>IUnitOfWork</c>, which the named database provides.</summary>
    Transactions = 6,

    // 7 was the in-memory scheduler's (removed, spec 0069) and is not reused.

    /// <summary>A module has an operation on the operation wire: the routes <c>MapElarionOperations</c> maps in a web host.</summary>
    Rpc = 8,

    /// <summary>
    /// A type of a module injects <c>IColumnProtector</c> to protect a column (spec 0056): an <c>IColumnProtector</c>
    /// (Elarion.DataProtection). The use names the type in <see cref="ElarionCapabilityUse.Handler"/>.
    /// </summary>
    ProtectedColumns = 9,

    /// <summary>
    /// A handler is a job (<c>[Job]</c>, ADR-0221): the job store and its worker, which <c>Elarion.Jobs</c> registers on a
    /// SQL database.
    /// </summary>
    Jobs = 10,

    /// <summary>
    /// A class is a workflow (<c>[Workflow]</c>, spec 0083): <c>IWorkflows</c>, which <c>Elarion.Workflows</c> registers on
    /// a SQL database, on the job store. The use names the workflow's class in <see cref="ElarionCapabilityUse.Handler"/>.
    /// </summary>
    Workflows = 11,

    /// <summary>
    /// A class is a durable object (<c>[DurableObject]</c>, spec 0074): <c>IDurableObjects</c>, which
    /// <c>Elarion.DurableObjects</c> registers on PostgreSQL, on the job store. The use names the object's class in
    /// <see cref="ElarionCapabilityUse.Handler"/>.
    /// </summary>
    DurableObjects = 12,

    /// <summary>
    /// A handler consumes an integration event (<c>[ConsumeEvent]</c>, spec 0104) and is to take effect once per message:
    /// the job store delivers it, or the host's other bus delivers it and an <c>IIdempotencyStore</c> keeps the inbox.
    /// </summary>
    EventConsumers = 13,

    /// <summary>
    /// A handler takes the messages of a queue (<c>[Queue]</c>, ADR-0275): the queue and its worker, which
    /// <c>Elarion.Queues</c> registers on a SQL database.
    /// </summary>
    Queues = 14,

    /// <summary>
    /// A handler consumes a journal (<c>[ConsumeJournal]</c>, ADR-0275): the journals and their worker, which
    /// <c>Elarion.Journals</c> registers on a SQL database.
    /// </summary>
    Journals = 15,

    /// <summary>
    /// An operation names a rate limit policy (<c>[RateLimit]</c>, ADR-0286): an <c>IOperationRateLimiter</c>
    /// (Elarion.RateLimiting). The use names the policy in <see cref="ElarionCapabilityUse.Detail"/>.
    /// </summary>
    RateLimiting = 16,

    /// <summary>
    /// A record is a client command (<c>[ClientCommand]</c>, spec 0144): <c>IClientCommands</c>, which
    /// <c>Elarion.ClientCommands</c> registers on PostgreSQL. The use names the record in
    /// <see cref="ElarionCapabilityUse.Handler"/>.
    /// </summary>
    ClientCommands = 17,

    /// <summary>
    /// A module runs sessions of agents: the runtime and its session store, which <c>Elarion.Agents</c> registers. The
    /// module of the package uses them, so composing it is the use.
    /// </summary>
    Agents = 18,

    /// <summary>
    /// A type calls the devices and applications that are connected (<c>IClientCalls</c>): the relay between nodes, which
    /// <c>Elarion.Connections</c> registers on PostgreSQL.
    /// </summary>
    ClientCalls = 19,

    /// <summary>
    /// A type publishes integration events (<c>IIntegrationEventBus</c>): the durable bus, which
    /// <c>Elarion.Messaging.Journals</c> registers on a SQL database, or the bus the host registers itself. What consumes
    /// one is <see cref="EventConsumers"/>.
    /// </summary>
    IntegrationEvents = 20,

    /// <summary>
    /// A module declares settings (<c>[SettingDefinitions]</c>), or a type reads or writes them (<c>ISettingsManager</c>): the
    /// settings subsystem (<c>Elarion.Settings</c>).
    /// </summary>
    Settings = 21,

    /// <summary>A type manages app passwords or service accounts (<c>IAppPasswords</c>, <c>IServiceAccounts</c>): their store.</summary>
    AppPasswords = 22,

    /// <summary>
    /// A SQL resource filter reads shares (<c>[ResourceFilter(Shared = true)]</c>), or a type writes them
    /// (<c>IResourceGrantStore</c>): the table of grants.
    /// </summary>
    ResourceGrants = 23,

    /// <summary>A type works with the registry of devices (<c>IDevices</c>, <c>IDeviceCommands</c>, …): its store (<c>Elarion.Devices</c>).</summary>
    Devices = 24,

    /// <summary>A type works with releases of device software (<c>IDeviceReleases</c>): their store (<c>Elarion.Devices.Updates</c>).</summary>
    DeviceUpdates = 25,

    /// <summary>
    /// A type sends mails (<c>IMailer</c>, spec 0158), or the module <c>Mail</c> is composed: the mailer and its store, which
    /// <c>Elarion.Mail</c> registers on a SQL database.
    /// </summary>
    Mail = 26,

    /// <summary>
    /// A type sends events to the servers of customers (<c>IWebhookPublisher</c>, spec 0159), or the module <c>Webhooks</c> is
    /// composed: the publisher and its store, which <c>Elarion.Webhooks</c> registers on PostgreSQL.
    /// </summary>
    Webhooks = 27,

    /// <summary>
    /// A record is a receiver of webhooks (<c>[WebhookReceiver]</c>, spec 0160): <c>IWebhookReceivers</c>, which
    /// <c>Elarion.WebhookReceivers.AspNetCore</c> registers on PostgreSQL. The use names the record in
    /// <see cref="ElarionCapabilityUse.Handler"/>.
    /// </summary>
    WebhookReceivers = 28
}

/// <summary>
/// One use of a capability, recorded by the generated registration while the host composes: the capability, the module and
/// the type that uses it. The package defaults read them (<see cref="IElarionBuilder.Uses"/>), and the start check says
/// which type has no provider.
/// </summary>
public sealed record ElarionCapabilityUse {
    /// <summary>
    /// The <see cref="Module"/> of a use outside every module: by a kernel service, by a class of the host's own assembly, or
    /// stated by the host (<see cref="IElarionBuilder.DeclareUse"/>). No module can have this name.
    /// </summary>
    public const string Host = "<Host>";

    /// <summary>The capability used.</summary>
    public required ElarionCapability Capability { get; init; }

    /// <summary>The module the type belongs to, or <see cref="Host"/>.</summary>
    public required string Module { get; init; }

    /// <summary>
    /// The class name of the handler that declares the capability, or of the type that injects a contract of it, a handler or
    /// a service.
    /// </summary>
    public required string Handler { get; init; }

    /// <summary>
    /// What the handler needs from the provider by name: the policy of <see cref="ElarionCapability.RateLimiting"/>;
    /// <see langword="null"/> for every other capability.
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>
    /// The contract the type injects (<c>typeof(IJobs)</c>, <c>typeof(IQueue&lt;&gt;)</c>), when the use is a constructor
    /// parameter whose type names its capability; <see langword="null"/> when the type declares the capability or the host
    /// states the use. A host that implements the contract itself is not refused for the rest of the capability.
    /// </summary>
    public Type? Contract { get; init; }

    /// <summary>
    /// Whether the type works without the capability's provider, and uses it only where the host has one: an
    /// <c>[Auditable(RequiresTrail = false)]</c> handler of a module a package ships, which cannot know whether its host
    /// keeps an audit trail, or a constructor parameter that may be missing (<c>IJobs? jobs = null</c>). The start check
    /// refuses no host for an optional use; a package's default registration still counts it
    /// (<see cref="IElarionBuilder.Uses"/>), so a host that references the provider's package gets the provider.
    /// </summary>
    public bool IsOptional { get; init; }

    /// <summary>
    /// Whether configuration switches the use's module off. Such a use counts for what is registered, because the tables
    /// follow the build and two nodes of one database may be configured differently (ADR-0143, ADR-0306), and not for what
    /// the host is refused for. A module compiled before this member existed records its uses only while it is on, for
    /// which <see langword="false"/> is right.
    /// </summary>
    public bool IsModuleSwitchedOff { get; init; }

    /// <summary>
    /// Whether the host is refused when the capability has no provider, or its provider lacks an option: the type runs here and
    /// cannot do without. A package's start check asks it (<see cref="IElarionBuilder.CheckAtStart"/>).
    /// </summary>
    public bool IsRequired => !IsOptional && !IsModuleSwitchedOff;
}
