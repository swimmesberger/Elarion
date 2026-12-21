using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Elarion.Abstractions.Authorization;
using Elarion.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the transport-neutral authorization runtime: the default <see cref="ClaimsAuthorizer"/> and
/// named <see cref="IAuthorizationPolicy"/> instances.
/// </summary>
public static class ElarionAuthorizationServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="AuthorizationOptions"/>, the default <see cref="IAuthorizer"/>
    /// (<see cref="ClaimsAuthorizer"/>) and the default <see cref="IPermissionChecker"/>
    /// (<see cref="ClaimsPermissionChecker"/>). Required by every host with an operation that is not
    /// <c>[AllowAnonymous]</c>, since every other operation requires its permission (ADR-0141); <c>AddElarionIdentity</c>
    /// calls this for you. <paramref name="configure"/> is where the host grants permissions, in one line:
    /// <c>AddElarionAuthorization(grants =&gt; grants.GrantAll("admin"))</c>. A host that grants nothing logs a warning
    /// at start, unless no operation requires a permission (its permission catalog is empty).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every registration here uses <c>TryAdd</c>, which pins two extension points:
    /// </para>
    /// <list type="bullet">
    /// <item>
    /// <description>
    /// <b>Replacement.</b> A host that registers its own <see cref="IAuthorizer"/> <b>before</b> calling this
    /// method wins — this call then adds nothing for that service.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <b>Decoration.</b> The concrete <see cref="ClaimsAuthorizer"/> is registered as its own service and the
    /// <see cref="IAuthorizer"/> registration resolves it, so a decorating authorizer registered before this call
    /// can inject <see cref="ClaimsAuthorizer"/> as its inner authorizer. No <c>RemoveAll</c>, no
    /// registration-order surgery.
    /// </description>
    /// </item>
    /// </list>
    /// <example>
    /// <code>
    /// // A decorator that adds an audit trail around the shipped decision.
    /// public sealed class AuditingAuthorizer(ClaimsAuthorizer inner, IAuditSink sink) : IAuthorizer {
    ///     public async ValueTask&lt;AppError?&gt; AuthorizeAsync(
    ///         AuthorizationRequirements requirements, object? resource, CancellationToken ct) {
    ///         var error = await inner.AuthorizeAsync(requirements, resource, ct);
    ///         if (error is not null) await sink.RecordDenialAsync(error, ct);
    ///         return error;
    ///     }
    /// }
    ///
    /// builder.Services.AddScoped&lt;IAuthorizer, AuditingAuthorizer&gt;();   // before — TryAdd then defers
    /// builder.Services.AddElarionAuthorization();                        // still registers ClaimsAuthorizer
    /// </code>
    /// </example>
    /// </remarks>
    public static IServiceCollection AddElarionAuthorization(
        this IServiceCollection services,
        Action<AuthorizationOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        var options = new AuthorizationOptions();
        configure?.Invoke(options);
        // A checker registered before this call is the host's own permission decision, so the start check does not
        // second-guess it.
        var hasCustomPermissionChecker = services.Any(static descriptor =>
            descriptor.ServiceType == typeof(IPermissionChecker) && !descriptor.IsKeyedService);

        services.TryAddSingleton(options);
        // The grants as the permission checker, the default current user and the SQL tier's permission gates read them,
        // with the composed modules' permission sets expanded (ADR-0217).
        services.TryAddSingleton<IPermissionGrants>(static sp => new HostPermissionGrants(
            sp.GetRequiredService<AuthorizationOptions>(), sp.GetRequiredService<IPermissionCatalog>()));
        // The concrete type is a first-class service so a host decorator can take it as its inner authorizer;
        // the interface resolves the same scoped instance rather than constructing a second one.
        services.TryAddScoped<ClaimsAuthorizer>();
        services.TryAddScoped<IAuthorizer>(static sp => sp.GetRequiredService<ClaimsAuthorizer>());
        // The one permission decision: the [RequirePermission] gate above, [VisibleWith] members and handler code all
        // ask it, so a host that replaces it (registered before this call) changes all three together.
        services.TryAddScoped<ClaimsPermissionChecker>();
        services.TryAddScoped<IPermissionChecker>(static sp => sp.GetRequiredService<ClaimsPermissionChecker>());
        // Whichever checker that is, the host's or the default, a caller's permission ceiling cuts it (ADR-0237).
        CeilingPermissionChecker.Register(services);
        // Fail-closed default for a resource type without its own check; AddElarionPostgreSqlResourceGrants replaces it
        // with the grants-backed authorizer. Both route to a per-type check (AddElarionResourceFilterCheck) first.
        services.TryAddScoped<IResourceAuthorizer, DenyResourceAuthorizer>();
        // The generated per-module PermissionCatalogModule contributions (registered via ConfigureDefaultServices)
        // aggregate into this catalog, so seeding/admin code can enumerate every [RequirePermission]/[RequireRole].
        services.TryAddSingleton<IPermissionCatalog, PermissionCatalog>();
        // A host that grants no permission refuses every operation that requires one; say so once, at start, when the
        // catalog holds a permission to grant.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, PermissionGrantStartupCheck>(sp =>
            new PermissionGrantStartupCheck(
                sp.GetRequiredService<AuthorizationOptions>(),
                hasCustomPermissionChecker,
                sp.GetRequiredService<IPermissionCatalog>(),
                sp.GetRequiredService<IPermissionGrants>(),
                sp.GetService<IConfiguration>(),
                sp.GetService<ILogger<PermissionGrantStartupCheck>>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PermissionGrantStartupCheck>.Instance)));
        return services;
    }

    /// <summary>
    /// Registers a cross-cutting <see cref="IGlobalAuthorizationRule"/> evaluated for every authorized handler
    /// invocation, after the authenticated gate and before the handler's declared requirements. Additive: call it
    /// once per rule and the rules run in registration order, first denial winning.
    /// </summary>
    /// <remarks>
    /// A rule runs for every caller who reaches an operation: every operation is authorized by default (ADR-0141).
    /// <c>[AllowAnonymous]</c> operations skip authorization entirely, rules included. A handler the application sends in
    /// process, through its handler registration, runs no rule at all (ADR-0245, ADR-0246): the handler an admitted operation sends, an
    /// event consumer, a job, a schedule, a node timer, a workflow step and a durable object.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddElarionAuthorization();
    /// builder.Services.AddElarionGlobalAuthorizationRule&lt;ActiveSubscriptionRule&gt;();
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionGlobalAuthorizationRule<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TRule>(
        this IServiceCollection services)
        where TRule : class, IGlobalAuthorizationRule {
        ArgumentNullException.ThrowIfNull(services);

        // TryAddEnumerable keys on (service, implementation), so registering the same rule twice is a no-op while
        // distinct rules accumulate — the additive-contributor shape used across the framework.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IGlobalAuthorizationRule, TRule>());
        return services;
    }

    /// <summary>
    /// Registers a named <see cref="IAuthorizationPolicy"/> (resolved from DI, so it may inject services),
    /// bound to <paramref name="name"/>. Usually emitted by the generator from <c>[AuthorizationPolicy("name")]</c>.
    /// </summary>
    public static IServiceCollection AddElarionAuthorizationPolicy<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPolicy>(
        this IServiceCollection services, string name)
        where TPolicy : class, IAuthorizationPolicy {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(name);

        services.TryAddScoped<TPolicy>();
        services.AddScoped(sp => new NamedAuthorizationPolicy(name, sp.GetRequiredService<TPolicy>()));
        return services;
    }

    /// <summary>
    /// Registers a named <see cref="IAuthorizationPolicy"/> whose name is read from its
    /// <see cref="AuthorizationPolicyAttribute"/>. Convenience for manual registration of an attributed policy.
    /// </summary>
    public static IServiceCollection AddElarionAuthorizationPolicy<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPolicy>(
        this IServiceCollection services)
        where TPolicy : class, IAuthorizationPolicy {
        ArgumentNullException.ThrowIfNull(services);

        var attribute = typeof(TPolicy).GetCustomAttribute<AuthorizationPolicyAttribute>(false)
                        ?? throw new InvalidOperationException(
                            $"'{typeof(TPolicy)}' has no [AuthorizationPolicy] attribute; pass the policy name explicitly.");
        return services.AddElarionAuthorizationPolicy<TPolicy>(attribute.Name);
    }

    /// <summary>Registers a named authorization policy from an inline delegate, for simple checks.</summary>
    public static IServiceCollection AddElarionAuthorizationPolicy(
        this IServiceCollection services,
        string name,
        Func<AuthorizationContext, CancellationToken, ValueTask<bool>> evaluate) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(evaluate);

        services.AddScoped(_ => new NamedAuthorizationPolicy(name, new DelegateAuthorizationPolicy(evaluate)));
        return services;
    }
}
