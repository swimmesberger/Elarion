namespace Elarion.Abstractions.MultiTenancy;

/// <summary>
/// The ambient tenant the current unit of work belongs to. A scoped service: every read filter and every
/// insert stamp in the scope answers to this one value, so per-tenant isolation is a property of the scope
/// rather than something each query and each <c>Add</c> has to remember.
/// </summary>
/// <remarks>
/// <para>
/// The value is produced by the <see cref="ITenantResolver"/> seam — a claim by default, a membership lookup
/// or anything else in an application that replaces it. Once found it is kept for the scope, until a different
/// principal is seeded into the scope; a read that finds none asks again next time, because an HTTP operation shares
/// its request scope with the application's middleware, which may read before the principal is seeded. It can also
/// be set explicitly with <see cref="Scope"/>, which is what an application does when its own resolution is
/// asynchronous (a database lookup cannot run inside a query filter) or when a background worker iterates
/// tenants.
/// </para>
/// <para>
/// <b>Unresolved fails closed.</b> A <see langword="null"/> <see cref="TenantId"/> outside a system scope
/// matches no rows on read and throws on write, rather than silently reading or writing tenant-less data.
/// </para>
/// <para>
/// <b>The innermost scope wins.</b> <see cref="Scope"/> inside <see cref="SystemScope"/> is work of that one tenant, and
/// <see cref="SystemScope"/> inside <see cref="Scope"/> spans every tenant. Disposing a handle ends its own scope only, so
/// what was in force around it holds again.
/// </para>
/// </remarks>
public interface ITenantContext {
    /// <summary>
    /// The current tenant's id as text, or <see langword="null"/> when none is resolved. Keys of other shapes
    /// (<see cref="System.Guid"/>, <see cref="int"/>, <see cref="long"/>) are converted per entity, so this one
    /// contract serves every tenant key type.
    /// </summary>
    string? TenantId { get; }

    /// <summary>
    /// Whether the scope is currently declared to span every tenant: the scope entered last is a
    /// <see cref="SystemScope"/>, not a tenant entered inside one.
    /// </summary>
    bool IsSystemScope { get; }

    /// <summary>
    /// Declares that the work inside spans <b>every</b> tenant: read filters are satisfied unconditionally and
    /// writes are not stamped or checked. A <see cref="Scope"/> entered inside it is work of that tenant alone until it is
    /// disposed. Disposing the returned handle restores the previous state.
    /// </summary>
    /// <remarks>
    /// This exists so "spans all tenants" is something a reviewer can <i>see</i>. Without it the only way out of
    /// a per-call-site filter is to not write the call — textually indistinguishable from having forgotten it.
    /// Restrict it to work that genuinely has no tenant: a cross-tenant maintenance job, a migration, an
    /// operator report.
    /// </remarks>
    /// <example>
    /// <code>
    /// [Job("sessions.purgeExpired")]
    /// [Schedule(Cron = "0 3 * * *")]
    /// public sealed class PurgeExpired(AppDbContext db, ITenantContext tenant, TimeProvider clock)
    ///     : IHandler&lt;PurgeExpired.Command&gt; {
    ///     public sealed record Command : ICommand;
    ///
    ///     public async ValueTask&lt;Result&gt; HandleAsync(Command command, CancellationToken ct) {
    ///         using var _ = tenant.SystemScope();          // deliberately every tenant
    ///         var now = clock.GetUtcNow();
    ///         await db.Sessions.Where(s =&gt; s.ExpiresAt &lt; now).ExecuteDeleteAsync(ct);
    ///         return Result.Success();
    ///     }
    /// }
    /// </code>
    /// </example>
    /// <returns>A handle that restores the previous scope state when disposed.</returns>
    IDisposable SystemScope();

    /// <summary>
    /// Enters <paramref name="tenantId"/> explicitly, overriding whatever the resolver would produce and a
    /// <see cref="SystemScope"/> around it. This is the entry point for asynchronous resolution (resolve first, then
    /// enter the scope) and for a worker that processes one tenant at a time. Disposing the returned handle restores what
    /// was in force before: the previous tenant, or the system scope.
    /// </summary>
    /// <remarks>
    /// An EF Core context stamps and checks a row when it saves, so save what belongs to the scope around before entering
    /// a tenant, and what belongs to the tenant before leaving it.
    /// </remarks>
    /// <param name="tenantId">The tenant to enter. Must not be empty.</param>
    /// <returns>A handle that restores the previous scope state when disposed.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="tenantId"/> is empty or whitespace.</exception>
    IDisposable Scope(string tenantId);
}
