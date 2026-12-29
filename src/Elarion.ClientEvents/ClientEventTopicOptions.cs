using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;

namespace Elarion.ClientEvents;

/// <summary>
/// Subscribe-time requirements for one topic. Every topic requires an authenticated user; permissions and
/// roles AND on top, and named policies, mirroring the handler-side <c>[RequirePermission]</c>, <c>[RequireRole]</c> and
/// <c>[RequirePolicy]</c> semantics.
/// </summary>
public sealed class ClientEventTopicOptions {
    private readonly List<PermissionRequirement> _permissions = [];
    private readonly List<string> _roles = [];
    private readonly List<string> _policies = [];

    /// <summary>Requires the <c>{resource}.{verb}</c> permission to subscribe (the handler-side
    /// <c>[RequirePermission(resource, verb)]</c> shape), or any one of <paramref name="anyOf"/>. Each call adds a
    /// requirement, and all of them must be satisfied.</summary>
    /// <param name="resource">The resource the permission applies to.</param>
    /// <param name="verb">The verb the permission grants.</param>
    /// <param name="anyOf">Permissions (<c>{resource}.{verb}</c> each) any one of which is enough instead.</param>
    public ClientEventTopicOptions RequirePermission(string resource, string verb, params ReadOnlySpan<string> anyOf) {
        ArgumentException.ThrowIfNullOrEmpty(resource);
        ArgumentException.ThrowIfNullOrEmpty(verb);
        foreach (var alternative in anyOf) ArgumentException.ThrowIfNullOrEmpty(alternative, nameof(anyOf));

        _permissions.Add(new PermissionRequirement(resource + RequirePermissionAttribute.Separator + verb) {
            AnyOf = [.. anyOf]
        });
        return this;
    }

    /// <summary>Requires the role to subscribe.</summary>
    public ClientEventTopicOptions RequireRole(string role) {
        ArgumentException.ThrowIfNullOrEmpty(role);
        _roles.Add(role);
        return this;
    }

    /// <summary>
    /// Requires the named <see cref="IAuthorizationPolicy"/> to pass when a client subscribes; the policy sees the user and
    /// no request.
    /// </summary>
    public ClientEventTopicOptions RequirePolicy(string policy) {
        ArgumentException.ThrowIfNullOrEmpty(policy);
        _policies.Add(policy);
        return this;
    }

    /// <summary>
    /// Declares the resource segment of this topic a routing key, not an entitlement: any caller passing the
    /// topic's requirements may subscribe to any resource, without consulting the
    /// <c>IClientEventSubscriptionAuthorizer</c> seam. Without it, resource-scoped subscriptions stay
    /// fail-closed. Declarative form: <c>[AllowAnyResource]</c> on the contract.
    /// </summary>
    public ClientEventTopicOptions AllowAnyResource() {
        AllowsAnyResource = true;
        return this;
    }

    /// <summary>
    /// Cuts the topic per tenant: a subscriber receives what was published for the tenant its stream was opened
    /// in (<see cref="ClientEventScope.Tenant"/>), or for no tenant (<see cref="ClientEventScope.NoTenant"/>) when
    /// it is in none, and the publisher refuses <see cref="ClientEventScope.Global"/>. Cannot be combined with
    /// <see cref="AllowAnyResource"/>: the pair is refused when the topic is registered. Declarative form:
    /// <c>[PerTenant]</c> on the contract.
    /// </summary>
    /// <param name="allTenantsPermission">The permission a subscriber in no tenant needs, in a host with tenants, to receive what is
    /// published for <see cref="ClientEventScope.NoTenant"/>; <see langword="null"/> when nobody needs one. Without it the subscription
    /// is accepted and silent (<see cref="PerTenantAttribute.AllTenantsPermission"/>).</param>
    public ClientEventTopicOptions PerTenant(string? allTenantsPermission = null) {
        if (allTenantsPermission is not null) ArgumentException.ThrowIfNullOrWhiteSpace(allTenantsPermission);

        IsPerTenant = true;
        AllTenantsPermission = allTenantsPermission;
        return this;
    }

    /// <summary>
    /// Declares that every node publishes the events of this topic itself, each for its own subscribers, such as the prices each
    /// node reads from the same feed. An event then stays on the node that published it, where it otherwise goes to every node of a
    /// host with <c>Elarion:SeveralNodes</c>. Declarative form: <c>[PublishedOnEveryNode]</c> on the contract.
    /// </summary>
    public ClientEventTopicOptions PublishedOnEveryNode() {
        IsPublishedOnEveryNode = true;
        return this;
    }

    /// <summary>
    /// Declares the topic's <see cref="IClientEventSubscriptionObserver"/>: called with a per-subscriber sink
    /// when a client subscribes (producer-controlled initial value) and on debounced first/last interest
    /// transitions (lazy compute). Resolved from a fresh DI scope per callback. Declarative form:
    /// <c>[SubscriptionObserver&lt;TObserver&gt;]</c> on the contract.
    /// </summary>
    /// <typeparam name="TObserver">The observer implementation.</typeparam>
    public ClientEventTopicOptions ObserveSubscriptions<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TObserver>()
        where TObserver : class, IClientEventSubscriptionObserver {
        ObserverType = typeof(TObserver);
        return this;
    }

    /// <summary>
    /// How long the last subscriber's departure lingers before the observer sees interest go inactive — the
    /// reload-debounce (default 5 seconds). A resubscribe within the linger keeps interest active.
    /// </summary>
    /// <param name="linger">The linger duration; must not be negative.</param>
    public ClientEventTopicOptions WithInterestLinger(TimeSpan linger) {
        ArgumentOutOfRangeException.ThrowIfLessThan(linger, TimeSpan.Zero);
        InterestLinger = linger;
        return this;
    }

    internal bool AllowsAnyResource { get; private set; }

    internal bool IsPerTenant { get; private set; }

    internal string? AllTenantsPermission { get; private set; }

    internal bool IsPublishedOnEveryNode { get; private set; }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    internal Type? ObserverType { get; private set; }

    internal TimeSpan? InterestLinger { get; private set; }

    internal AuthorizationRequirements BuildRequirements() {
        return new AuthorizationRequirements(false,
            true,
            [.. _permissions],
            [.. _roles],
            [],
            [.. _policies],
            []);
    }
}
