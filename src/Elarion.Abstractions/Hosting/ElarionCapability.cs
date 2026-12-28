namespace Elarion.Abstractions.Hosting;

/// <summary>
/// A capability a handler declares or the framework attaches to it, and that a provider must register (ADR-0152). The
/// generated registration of a module records each capability its handlers use; the composition entry calls the
/// default registration of the packages the host references, and the host refuses to start when a used capability
/// has no provider.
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

    /// <summary>A handler is <c>[Auditable]</c>: an <c>IAuditTrail</c> (Elarion.Auditing.PostgreSql).</summary>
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

    // 18 to 25 are given to changes that are on their way. The numbers are in compiled packages, so none is ever used for another meaning.

    /// <summary>
    /// A type of a module injects <c>IMailer</c> to send mails (spec 0158): <c>Elarion.Mail</c>, which registers it on a SQL
    /// database. The use names the type in <see cref="ElarionCapabilityUse.Handler"/>.
    /// </summary>
    Mail = 26,

    /// <summary>
    /// A type of a module injects <c>IWebhookPublisher</c> to send events to the servers of customers (spec 0159):
    /// <c>Elarion.Webhooks</c>, which registers it on PostgreSQL. The use names the type in <see cref="ElarionCapabilityUse.Handler"/>.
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
/// One use of a capability, recorded by the generated registration of a module while it composes: the capability,
/// the module and the handler that uses it. The composition entry reads them to call the package defaults and to say,
/// at start, which handler has no provider.
/// </summary>
public sealed record ElarionCapabilityUse {
    /// <summary>The capability used.</summary>
    public required ElarionCapability Capability { get; init; }

    /// <summary>The module the handler belongs to.</summary>
    public required string Module { get; init; }

    /// <summary>
    /// The handler's class name; for <see cref="ElarionCapability.ProtectedColumns"/>, the name of the type that injects the
    /// protector, a handler or a service.
    /// </summary>
    public required string Handler { get; init; }

    /// <summary>
    /// What the handler needs from the provider by name: the policy of <see cref="ElarionCapability.RateLimiting"/>;
    /// <see langword="null"/> for every other capability.
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>
    /// Whether the handler works without the capability's provider, and uses it only where the host has one: an
    /// <c>[Auditable(RequiresTrail = false)]</c> handler of a module a package ships, which cannot know whether its host
    /// keeps an audit trail. The start check refuses no host for an optional use; a package's default registration still
    /// counts it (<see cref="IElarionBuilder.Uses"/>), so a host that references the provider's package gets the provider.
    /// </summary>
    public bool IsOptional { get; init; }
}
