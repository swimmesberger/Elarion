using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Paging;

namespace Elarion.Abstractions.Auditing;

/// <summary>
/// Reads the audit trail (ADR-0318): the entries that match a filter, one entry, and the state of the trail. The operations
/// of the module <c>AuditTrail</c> are built on it, and so is a history an application shows beside its own records.
/// Registered with the durable trail (<c>Elarion.Auditing</c>); scoped.
/// </summary>
/// <remarks>
/// <para>
/// <b>It checks no permission.</b> Whoever calls it guards their own handler. A read through it leaves no entry either: mark
/// the handler <c>[Auditable]</c> where who read the history matters.
/// </para>
/// <para>
/// <b>It keeps tenants apart.</b> A caller in a tenant sees the entries made in that tenant and no other. Work that spans every
/// tenant declares it with <see cref="ITenantContext.SystemScope"/> and sees every entry of the store, those from before the
/// trail kept the tenant among them. A read in no tenant throws <see cref="TenantScopeViolationException"/>, since it is also
/// that of a person whose tenant could not be told; <see cref="StatusAsync"/> alone answers there, without the trail's extent.
/// Under a store per tenant a caller in a tenant sees the trail of its store, and the system scope that of the application's
/// own. A host without tenants has one trail, which every caller sees.
/// </para>
/// <para>
/// Injecting it uses the audit trail (ADR-0306), so a host on PostgreSQL registers the durable one. It is a shared port
/// (ADR-0204) as well: the host refuses to start when a module injects it and the audit trail has no reader, which an
/// <see cref="IAuditTrail"/> of an application's own has not until the application registers one.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // The history of an invoice, guarded by the application's own permission.
/// [Operation("invoices.history")]
/// public sealed class InvoiceHistoryHandler(IAuditTrailReader trail) : IHandler&lt;InvoiceHistory, Result&lt;AuditTrailPage&gt;&gt; {
///     public async ValueTask&lt;Result&lt;AuditTrailPage&gt;&gt; HandleAsync(InvoiceHistory query, CancellationToken ct) {
///         return await trail.ListAsync(new AuditTrailFilter { Resource = "invoices", ResourceId = query.Id }, query, ct);
///     }
/// }
/// </code>
/// </example>
[RequiredPort]
[UsesCapability(ElarionCapability.Auditing)]
public interface IAuditTrailReader {
    /// <summary>
    /// One page of the entries that match <paramref name="filter"/>, newest first: at most 100, and 20 where
    /// <paramref name="page"/> names no size. A filter that names neither a time from which to look, nor one record, a person
    /// or a trace, looks thirty days back, from now or from <see cref="AuditTrailFilter.Before"/>;
    /// <see cref="AuditTrailPage.From"/> says from when on.
    /// </summary>
    /// <returns>
    /// The page, or an error of <see cref="AuditTrailErrors"/>: the filter contradicts itself, or the cursor is not one this
    /// list answered.
    /// </returns>
    ValueTask<Result<AuditTrailPage>> ListAsync(AuditTrailFilter filter, IKeysetPageRequest page,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The entry with <paramref name="id"/>, its changes and details, and whether its seal holds; <see langword="null"/> when
    /// there is none the caller may see.
    /// </summary>
    ValueTask<AuditTrailEntry?> FindAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every entry that matches <paramref name="filter"/>, oldest first and one at a time, for an export or another system: a
    /// trail of any length needs no more memory than one entry. Nothing is left out, so
    /// <see cref="AuditTrailFilter.IncludeReads"/> has no effect, and without <see cref="AuditTrailFilter.From"/> it begins with
    /// the first entry of the trail.
    /// </summary>
    /// <remarks>
    /// The entries are read while they are enumerated: until the enumeration ends nothing else can run on the scope's SQL
    /// session. A record whose stored changes or details cannot be read carries their text in its details, as
    /// <c>unreadable.changes</c> and <c>unreadable.details</c>.
    /// </remarks>
    /// <exception cref="ArgumentException">The filter names the id of a record without its resource.</exception>
    IAsyncEnumerable<AuditRecord> ReadAsync(AuditTrailFilter filter, CancellationToken cancellationToken = default);

    /// <summary>Whether the trail is sealed, how long it is kept and, for a caller who sees the whole of it, how far it reaches.</summary>
    ValueTask<AuditTrailStatus> StatusAsync(CancellationToken cancellationToken = default);
}

/// <summary>The error codes of reading the audit trail.</summary>
public static class AuditTrailErrors {
    /// <summary>The caller sees no entry with the id.</summary>
    public const string NotFound = "audit_trail.not_found";

    /// <summary>The filter contradicts itself: the id of a record without its resource, or a time that ends before it begins.</summary>
    public const string InvalidFilter = "audit_trail.invalid_filter";

    /// <summary>A cursor that this list did not answer.</summary>
    public const string MalformedCursor = "audit_trail.malformed_cursor";

    /// <summary>An export without a time range, or with one of more than 366 days.</summary>
    public const string InvalidRange = "audit_trail.invalid_range";

    /// <summary>
    /// The host has tenants, the call is in none, and the caller does not hold <c>auditTrail.allTenants</c>, with which a person
    /// reads the entries of every tenant.
    /// </summary>
    public const string TenantRequired = "audit_trail.tenant_required";
}
