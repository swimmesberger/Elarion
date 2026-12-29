using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;

namespace Elarion.Webhooks.Operations;

/// <summary>
/// The Webhooks module (spec 0159, FR-033): the operations with which a person says where the events of the application go, and sees what
/// arrived. A host that references <c>Elarion.Webhooks</c> and names PostgreSQL composes it. Each operation requires the permission of its own
/// name, which no role holds until the host grants it, alone or through the sets <c>webhooks:read</c> and <c>webhooks:operate</c>
/// (<c>ElarionPermissionSets.Webhooks.Read</c>, <c>ElarionPermissionSets.Webhooks.Operate</c>).
/// </summary>
/// <remarks>
/// <para>
/// The permission of the operation is not enough to let an event out: who lets an endpoint get one meets the requirements on its declaration
/// as well. In a tenant the operations reach that tenant's endpoints, in the system scope every one of the store.
/// </para>
/// <para>
/// In a host whose tenants share one store a caller who is in none needs the permission <see cref="AllTenants"/> beside that of the
/// operation, and with it reaches the endpoints of every tenant and creates one that is no tenant's (ADR-0326). It is in the set
/// <c>webhooks:allTenants</c> alone, so neither of the other two gives it. A host without tenants does not ask for it, and
/// <c>webhooks.eventTypes.list</c> asks nobody: the event types are the application's.
/// </para>
/// <para>
/// The operations are on the operation wire, over connections and on MCP; the two that answer a secret are not on MCP, where a model would
/// read it. A host switches the module off by naming it switchable (<c>[assembly: SwitchableModules("Webhooks")]</c>) and setting
/// <c>Modules:Webhooks:Enabled</c> to <see langword="false"/>. The events are sent as before.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// builder.AddElarion(elarion =&gt; elarion.UseAuthorization(grants =&gt; grants
///     .Grant("support", ElarionPermissionSets.Webhooks.Read)
///     .Grant("admin", ElarionPermissionSets.Webhooks.Operate)));
///
/// // Only in a host with tenants, for the people who work for the whole application:
/// //  .Grant("operator", ElarionPermissionSets.Webhooks.Operate, ElarionPermissionSets.Webhooks.AllTenants)
/// </code>
/// </example>
[AppModule("Webhooks")]
[DeclarePermission("webhooks", "allTenants")]
[PermissionSet("read", "Look at webhooks",
    Description = "List the event types, the endpoints and what each of them got. The content of an event needs the permissions of the event as well.",
    Permissions = [
        WebhooksModule.ListEventTypes, WebhooksModule.ListEndpoints, WebhooksModule.GetEndpoint, WebhooksModule.ListDeliveries,
        WebhooksModule.GetDelivery
    ])]
[PermissionSet("operate", "Operate webhooks",
    Description = "Look at the webhooks, create, change, switch, test and delete endpoints, and send events again. An endpoint gets only events whose permissions the caller has.",
    Permissions = [
        WebhooksModule.ListEventTypes, WebhooksModule.ListEndpoints, WebhooksModule.GetEndpoint, WebhooksModule.ListDeliveries,
        WebhooksModule.GetDelivery, WebhooksModule.CreateEndpoint, WebhooksModule.UpdateEndpoint, WebhooksModule.EnableEndpoint,
        WebhooksModule.DisableEndpoint, WebhooksModule.DeleteEndpoint, WebhooksModule.RotateSecret, WebhooksModule.TestEndpoint,
        WebhooksModule.ReplayEndpoint, WebhooksModule.ReplayDelivery
    ])]
[PermissionSet("allTenants", "Reach the webhooks of every tenant",
    Description = "For people who work for the whole application and not in a tenant, beside one of the other sets, which say whether they "
                  + "look or also change. Never for a role that people of a tenant have.",
    Permissions = [WebhooksModule.AllTenants])]
public static partial class WebhooksModule {
    /// <summary>The largest page a list answers. A larger size is clamped to it.</summary>
    public const int MaxPageSize = 100;

    /// <summary>How many deliveries one <c>webhooks.endpoints.replay</c> sends again.</summary>
    public const int MaxReplayed = 1000;

    /// <summary>The operation <c>webhooks.eventTypes.list</c>, and its permission.</summary>
    public const string ListEventTypes = "webhooks.eventTypes.list";

    /// <summary>The operation <c>webhooks.endpoints.list</c>, and its permission.</summary>
    public const string ListEndpoints = "webhooks.endpoints.list";

    /// <summary>The operation <c>webhooks.endpoints.get</c>, and its permission.</summary>
    public const string GetEndpoint = "webhooks.endpoints.get";

    /// <summary>The operation <c>webhooks.endpoints.create</c>, and its permission.</summary>
    public const string CreateEndpoint = "webhooks.endpoints.create";

    /// <summary>The operation <c>webhooks.endpoints.update</c>, and its permission.</summary>
    public const string UpdateEndpoint = "webhooks.endpoints.update";

    /// <summary>The operation <c>webhooks.endpoints.enable</c>, and its permission.</summary>
    public const string EnableEndpoint = "webhooks.endpoints.enable";

    /// <summary>The operation <c>webhooks.endpoints.disable</c>, and its permission.</summary>
    public const string DisableEndpoint = "webhooks.endpoints.disable";

    /// <summary>The operation <c>webhooks.endpoints.delete</c>, and its permission.</summary>
    public const string DeleteEndpoint = "webhooks.endpoints.delete";

    /// <summary>The operation <c>webhooks.endpoints.rotateSecret</c>, and its permission.</summary>
    public const string RotateSecret = "webhooks.endpoints.rotateSecret";

    /// <summary>The operation <c>webhooks.endpoints.test</c>, and its permission.</summary>
    public const string TestEndpoint = "webhooks.endpoints.test";

    /// <summary>The operation <c>webhooks.endpoints.replay</c>, and its permission.</summary>
    public const string ReplayEndpoint = "webhooks.endpoints.replay";

    /// <summary>The operation <c>webhooks.deliveries.list</c>, and its permission.</summary>
    public const string ListDeliveries = "webhooks.deliveries.list";

    /// <summary>The operation <c>webhooks.deliveries.get</c>, and its permission.</summary>
    public const string GetDelivery = "webhooks.deliveries.get";

    /// <summary>The operation <c>webhooks.deliveries.replay</c>, and its permission.</summary>
    public const string ReplayDelivery = "webhooks.deliveries.replay";

    /// <summary>
    /// The permission to reach the webhooks of every tenant, for a person who works for the whole application and is in no tenant. It goes
    /// beside the permission of an operation and allows none by itself. A caller in a tenant reaches that tenant's webhooks, with or
    /// without it, and a host without tenants does not ask for it.
    /// </summary>
    /// <remarks>
    /// A person whose sign-in names no tenant, or two, is in no tenant as well, so a role that people of a tenant have must not hold it.
    /// Under a store per tenant there are no webhooks outside a tenant, and it changes nothing.
    /// </remarks>
    public const string AllTenants = "webhooks.allTenants";

    internal const OperationTransports Transports = SecretTransports | OperationTransports.Mcp;

    /// <summary>For an answer with a secret: a model on MCP would read it, and keep it in its conversation.</summary>
    internal const OperationTransports SecretTransports = OperationTransports.Rpc | OperationTransports.Connection;
}
