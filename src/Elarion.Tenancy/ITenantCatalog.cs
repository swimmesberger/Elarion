using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;

namespace Elarion.Sql.Tenancy;

/// <summary>
/// The tenant catalog (ADR-0160): the store that belongs to no tenant, read and written for what cannot belong to one.
/// Which tenants exist and their state, where each store is, and which tenants a login may enter. A singleton; each
/// call runs on a one-shot session of the catalog, outside any unit of work. The catalog's lifecycle writes (provision,
/// suspend, erase) are on <see cref="ITenantStores"/>.
/// </summary>
/// <remarks>
/// What an administrative view shows often about every tenant (a count, a last activity, a usage figure) the application
/// writes into tables of its own in the catalog as it happens, in a migration stream with
/// <c>Store = MigrationStore.Own</c>: there is no SQL across stores, and a view that asks every store on every request
/// does not scale past a handful.
/// </remarks>
public interface ITenantCatalog {
    /// <summary>The tenant, or <see langword="null"/> when the catalog knows none of that id.</summary>
    Task<TenantInfo?> FindAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Every tenant the catalog knows, erased ones included, by id; or those in <paramref name="state"/>.</summary>
    Task<IReadOnlyList<TenantInfo>> ListAsync(TenantState? state = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that <paramref name="loginId"/> may enter <paramref name="tenantId"/>. A login is the application's id of
    /// a person's sign-in (a user id, a subject claim); one login may enter several tenants. Recording it twice is no
    /// error.
    /// </summary>
    /// <exception cref="InvalidOperationException">The catalog knows no such tenant, or it is erased.</exception>
    Task AddLoginAsync(string loginId, string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Removes the record that <paramref name="loginId"/> may enter <paramref name="tenantId"/>.</summary>
    /// <returns>Whether there was one.</returns>
    Task<bool> RemoveLoginAsync(string loginId, string tenantId, CancellationToken cancellationToken = default);

    /// <summary>The tenants <paramref name="loginId"/> may enter, by id, erased tenants left out.</summary>
    Task<IReadOnlyList<string>> GetTenantsOfLoginAsync(string loginId, CancellationToken cancellationToken = default);
}

/// <summary>
/// The operations on one tenant's store (ADR-0160): provisioning, the migration plan, suspend, export and erase. A
/// singleton for operators and administrative code; none of it runs inside a request's unit of work.
/// </summary>
public interface ITenantStores {
    /// <summary>
    /// Provisions <paramref name="tenantId"/> as one operation: records the tenant as provisioning, creates its
    /// database or file, runs the tenant's steps of the migration plan on it (its required data included), records
    /// where the store stands and marks the tenant active. Each part checks whether it is done, so calling it again
    /// after a failure resumes; an active tenant is returned as it is.
    /// </summary>
    /// <param name="tenantId">The new tenant's id (<see cref="TenantIds"/>).</param>
    /// <param name="displayName">A name for people, kept until erasure.</param>
    /// <param name="cancellationToken">Cancels the operation; calling it again resumes.</param>
    /// <returns>The active tenant.</returns>
    /// <exception cref="InvalidOperationException">
    /// The tenant is suspended or erased, or the host is an instance for another tenant.
    /// </exception>
    Task<TenantInfo> ProvisionAsync(string tenantId, string? displayName = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the tenant's steps of the migration plan on the tenant's store and records where it stands. The host runs
    /// this for every active tenant after the catalog's steps (<see cref="MigrateAllAsync"/>).
    /// </summary>
    Task<IReadOnlyList<Elarion.Migrations.MigrationStepResult>> MigrateAsync(string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the tenant's steps on the store of every active tenant, a few at a time
    /// (<see cref="TenantStoreOptions.MigrationConcurrency"/>), and returns one result per tenant. A tenant whose run
    /// failed stays behind and is refused until it is migrated. Suspended tenants are migrated when they are activated.
    /// </summary>
    Task<IReadOnlyList<TenantRunResult>> MigrateAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Suspends an active tenant: its store is kept and no longer served.</summary>
    /// <exception cref="InvalidOperationException">The tenant is not active or suspended.</exception>
    Task SuspendAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Serves a suspended tenant again: runs the tenant's steps on its store first, so that it is not behind, then marks
    /// it active.
    /// </summary>
    /// <exception cref="InvalidOperationException">The tenant is not suspended or active.</exception>
    Task ActivateAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the tenant's whole store to <paramref name="destination"/> with the database's own tool: PostgreSQL's
    /// <c>pg_dump</c> as a plain SQL script, SQLite's <c>VACUUM INTO</c> as a database file. The export of one tenant's
    /// data, for data protection or to move it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The tenant is unknown or erased.</exception>
    Task ExportAsync(string tenantId, Stream destination, CancellationToken cancellationToken = default);

    /// <summary>
    /// Erases the tenant: marks it erased, so that no node serves it, drops its database or deletes its file, and removes
    /// what the catalog holds about it beyond its id and dates (its location, its name, the logins that may enter it).
    /// Calling it again after a failure completes it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The tenant is unknown, or the host is an instance for one tenant.</exception>
    Task EraseAsync(string tenantId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Work across tenants (ADR-0160): there is no SQL across stores, so the work enters each tenant in turn. Each tenant gets
/// a scope of its own, inside that tenant, so its <c>ISqlSession</c> is that tenant's store and its unit of work commits
/// there; a few tenants run at a time, and every tenant gets a result, whether its work completed or failed.
/// </summary>
/// <remarks>
/// <para>
/// A scoped service: resolve it in the scope of the code that loops (a handler, a job, a scope a hosted service creates).
/// A singleton that loops creates a scope first and resolves the loop there.
/// </para>
/// <para>
/// In a job the loop belongs to a job across tenants (<c>[Job]</c> with <c>[OwnStore]</c>) that only reads, or that
/// builds one result over all tenants; inside a job of a tenant it throws, since that job already runs in every tenant.
/// A job that dies in the loop starts again from the first tenant, so a job that changes each tenant's data hands the
/// work out with <see cref="ITenantJobs.EnqueueInEachAsync{TCommand}"/> instead, and the build warns about a loop in a
/// job (<c>ELTEN003</c>).
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Job("usage.monthlyReport")]
/// [Schedule(Cron = "0 4 1 * *")]
/// [OwnStore]                                           // once, in no tenant, where the loop works
/// [NoTransaction]
/// [SuppressMessage("Elarion.Generators", "ELTEN003", Justification = "It only reads, and builds one report.")]
/// public sealed class BuildUsageReport(ITenantLoop tenants, IUsageReports reports)
///     : IHandler&lt;BuildUsageReport.Command&gt; {
///     public sealed record Command : ICommand;
///
///     public async ValueTask&lt;Result&gt; HandleAsync(Command command, CancellationToken ct) {
///         var invoices = new ConcurrentDictionary&lt;string, long&gt;();
///         var results = await tenants.ForEachTenantAsync(async (services, token) =&gt; {
///             var tenant = services.GetRequiredService&lt;ITenantContext&gt;().TenantId!;
///             invoices[tenant] = await services.GetRequiredService&lt;ISqlSession&gt;()
///                 .QueryValueAsync&lt;long&gt;($"SELECT count(*) FROM invoices", token);
///         }, cancellationToken: ct);
///         // results: one per active tenant, with the exception of each that failed
///         await reports.SaveAsync(invoices, results, ct);
///         return Result.Success();
///     }
/// }
/// </code>
/// </example>
public interface ITenantLoop {
    /// <summary>
    /// Runs <paramref name="work"/> once for every active tenant, each in a scope of its own inside the tenant.
    /// </summary>
    /// <param name="work">The work, given the tenant's scoped services.</param>
    /// <param name="options">How many tenants run at a time; the default is four.</param>
    /// <param name="cancellationToken">Cancels the loop: no further tenant starts, and the call throws.</param>
    /// <returns>One result per tenant, by tenant id.</returns>
    Task<IReadOnlyList<TenantRunResult>> ForEachTenantAsync(Func<IServiceProvider, CancellationToken, Task> work,
        TenantLoopOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary>How the loop across tenants runs.</summary>
public sealed record TenantLoopOptions {
    /// <summary>How many tenants run at a time. At least one; the default is four.</summary>
    public int MaxConcurrency { get; init; } = 4;
}

/// <summary>What the work of one tenant came to in <see cref="ITenantLoop.ForEachTenantAsync"/> or a migration of every store (ADR-0160).</summary>
public sealed record TenantRunResult {
    /// <summary>The tenant.</summary>
    public required string TenantId { get; init; }

    /// <summary>The exception the work ended with; <see langword="null"/> when it completed.</summary>
    public Exception? Error { get; init; }

    /// <summary>Whether the work completed for the tenant.</summary>
    public bool Succeeded => Error is null;
}
