namespace Elarion.Abstractions.Authorization;

/// <summary>
/// A cross-cutting authorization rule evaluated for <b>every</b> authorized handler invocation, independently of
/// the requirements a handler declares. It is the seam for deployment-wide conditions that are not expressible as
/// a per-handler <c>[Require*]</c>: a suspended tenant, an expired subscription, a maintenance lockdown, a
/// device/session posture check.
/// </summary>
/// <remarks>
/// <para>
/// Registered rules run <b>in registration order</b>, after the authenticated gate and <b>before</b> the declared
/// permission, role, claim, policy, and resource checks. The first rule returning a non-null
/// <see cref="AppError"/> denies, and that error is returned to the caller <b>unchanged</b> — a rule that must not
/// disclose the existence of a resource returns <see cref="AppError.NotFound"/>, one that states the
/// denial plainly returns <see cref="AppError.Forbidden(string, string, object)"/>. Returning <see langword="null"/> passes.
/// </para>
/// <para>
/// A handler marked <c>[AllowAnonymous]</c> short-circuits the whole authorizer, so rules are <b>not</b> evaluated
/// for it — that attribute means "this operation is deliberately outside authorization", and a global rule must
/// not resurrect a gate the handler opted out of. Put a check that must also cover anonymous traffic in the
/// handler or a host middleware instead.
/// </para>
/// <para>
/// Rules always run behind the authentication gate: a handler declaring any requirement rejects an unauthenticated
/// caller with <see cref="AppError.Unauthorized(string, string, object)"/> before rules are reached, so
/// <see cref="AuthorizationContext.User"/> is an authenticated principal. <see cref="AuthorizationContext.Resource"/>
/// is the handler request, or <see langword="null"/> on the client-event subscription path, which has no request —
/// a rule that branches on the request shape falls through to its denial there (fail-closed), so handle
/// <see langword="null"/> explicitly when subscribes should be treated differently from commands.
/// </para>
/// <para>
/// <see cref="AuthorizationContext.HandlerType"/> names the concrete handler being authorized (also
/// <see langword="null"/> on the subscription path), so a rule can key off the handler's own markers through
/// <see cref="AuthorizationContext.GetHandlerAttribute{TAttribute}"/> — for example a rule that refuses every write
/// that does not declare itself allowed in some session mode, failing closed on an undeclared one.
/// </para>
/// <para>
/// <b>A rule runs where a caller enters the application, and only there</b> (ADR-0245). Every operation a caller
/// reaches is authorized — by its declared requirements, or by the implicit one (an authenticated caller holding the
/// operation's permission, ADR-0141) — so a rule covers every caller except one who reaches an <c>[AllowAnonymous]</c>
/// operation. It never runs for a handler the application sends in process, through its handler registration: the handler an
/// admitted operation sends, an event consumer, a job, a schedule, a node timer, a workflow step or a durable object.
/// The call that entered was already authorized, rules included, and work the application starts by itself has no
/// caller. A condition that must also hold for that work belongs in the handler, or in the code that starts the work.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class ActiveSubscriptionRule(ITenantContext tenant, ITenantDirectory directory) : IGlobalAuthorizationRule {
///     public async ValueTask&lt;AppError?&gt; EvaluateAsync(AuthorizationContext context, CancellationToken ct) {
///         // ITenantDirectory is app-owned; ITenantContext only carries the ambient TenantId.
///         var suspended = tenant.TenantId is { } id &amp;&amp; await directory.IsSuspendedAsync(id, ct);
///         return suspended ? AppError.Forbidden("This workspace is suspended.") : null;
///     }
/// }
///
/// // Program.cs
/// builder.Services.AddElarionGlobalAuthorizationRule&lt;ActiveSubscriptionRule&gt;();
/// </code>
/// </example>
public interface IGlobalAuthorizationRule {
    /// <summary>
    /// Evaluates the rule for the current principal and handler request. Returns <see langword="null"/> to pass,
    /// or the <see cref="AppError"/> the caller should receive — returned as-is, so the rule chooses the outcome
    /// kind (forbidden, not-found, conflict, …) and the message.
    /// </summary>
    ValueTask<AppError?> EvaluateAsync(AuthorizationContext context, CancellationToken ct);
}
