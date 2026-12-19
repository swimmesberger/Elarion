using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Jobs;

/// <summary>
/// Which store a job belongs in and a call works on (spec 0070). On a host with one database there is one store, and
/// every job is in it. Where the host keeps stores apart (it registers a loop across stores), a job of the application's
/// own store (<see cref="JobDescriptor.OwnStore"/>) is kept in that store, which the loop supplies, and every other job in
/// the store of the scope that enqueued it.
/// </summary>
/// <remarks>
/// An enqueue goes to the store of its job. A read, a cancel, a retry and a call of <see cref="ISchedules"/> go to the
/// store of the scope: a scope with a label to the scope's store, one without (in no tenant, or in the system scope) to the
/// application's own store, so it answers for the jobs kept there only.
/// </remarks>
internal static class JobStores {
    /// <summary>The key of the application's own store, and of the one store of a host with one database.</summary>
    public const string OwnKey = "";

    /// <summary>
    /// Whether <paramref name="job"/> belongs in a store: on one database (<paramref name="apart"/> false) every job is in
    /// the one store; otherwise the application's own store holds the jobs of <see cref="JobDescriptor.OwnStore"/> and
    /// every other store the rest.
    /// </summary>
    public static bool BelongsIn(JobDescriptor job, bool ownStore, bool apart) {
        return !apart || job.OwnStore == ownStore;
    }

    /// <summary>
    /// Why the application's own store has no tables (spec 0070, FR-009), after <paramref name="what"/> says what cannot
    /// be done: the job store adds them with a migration stream when the host keeps a store per tenant, which it learns
    /// from the stores registered before it. The worker's refusal and a call's say the same.
    /// </summary>
    public static string OwnTablesMissing(string what) {
        return what + " The application's own store has no job tables: the job store adds them when the host keeps a "
               + "store per tenant, and it was added before the stores. Add the stores first (UsePostgreSqlTenantStores, "
               + "UseSqliteTenantStores or AddElarion…TenantStores), then the jobs.";
    }

    /// <summary>
    /// The store a call in the scope of <paramref name="services"/> works on, with <paramref name="session"/> and
    /// <paramref name="database"/> the scope's: the scope's own store, or the application's own store when
    /// <paramref name="ownStore"/> asks for it and the host keeps stores apart. There, a scope whose session holds an open
    /// transaction without a label is on the own store already and works in its transaction; any other scope gets a scope
    /// of its own on the own store, whose statements commit when they return.
    /// </summary>
    /// <param name="services">The services of the caller's scope.</param>
    /// <param name="session">The scope's SQL session.</param>
    /// <param name="database">The scope's database.</param>
    /// <param name="ownStore">Whether the call works on the application's own store.</param>
    /// <param name="refuseIn">
    /// The job of an enqueue, which is refused where it would be written to another store than the caller's: one of the
    /// own store in an open transaction of a tenant's store (spec 0070, FR-005), one of a tenant's store in a scope without
    /// a tenant; <see langword="null"/> for a call that reads or changes jobs.
    /// </param>
    public static JobStoreCall Open(IServiceProvider services, ISqlSession session, ISqlDatabase database, bool ownStore,
        JobDescriptor? refuseIn = null) {
        if (services.GetService(typeof(IStoreLoop)) is not IStoreLoop loop)
            return new JobStoreCall(session, database, JobTables.Default, OwnKey, services, null);

        var label = TenantLabel.Read(services);
        if (ownStore && services.GetService(typeof(JobsOwnStoreTables)) is null)
            throw new InvalidOperationException(OwnTablesMissing(refuseIn is null
                ? "The jobs of the application's own store cannot be read or changed."
                : $"The job '{refuseIn.Name}' cannot be enqueued: it belongs to the application's own store."));

        if (!ownStore) {
            // Without a label the scope has no store of its own, or is on the application's own store, which keeps no such
            // job: the enqueue would fail on a table that is not there, or put the job where no worker looks for it.
            if (label is null && refuseIn is not null)
                throw new InvalidOperationException(
                    $"The job '{refuseIn.Name}' cannot be enqueued in a scope without a tenant or in the system scope: it "
                    + "is kept in the store of the tenant it is enqueued in, and the scope is in none. Enter the tenant "
                    + "first (ITenantContext.Scope, or the scope ITenantLoop hands out).");

            return new JobStoreCall(session, database, JobTables.Default, SqlJobs.StoreKeyOf(services), services, null);
        }

        if (session.CurrentTransaction is not null) {
            if (label is not null && refuseIn is not null)
                throw new InvalidOperationException(
                    $"The job '{refuseIn.Name}' cannot be enqueued in this unit of work: the job belongs to the "
                    + $"application's own store, which is another database than the store of '{label}' that the unit of "
                    + "work writes to, so the job could not commit with it. Enqueue it from a [NoTransaction] handler or "
                    + "after the unit of work committed.");

            if (label is null)
                return new JobStoreCall(session, database, JobTables.Own, OwnKey, services, null);
        }

        var scope = loop.OwnStore.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        return new JobStoreCall(provider.GetRequiredService<ISqlSession>(), provider.GetRequiredService<ISqlDatabase>(),
            JobTables.Own, OwnKey, provider, scope);
    }

    /// <summary>
    /// The store a call that reads or changes jobs works on: the scope's; in a scope without a label, where the host keeps
    /// stores apart, the application's own (spec 0070, FR-006). <see cref="SqlJobs"/> and the Jobs module's reads open it
    /// alike, so the operations see the jobs <see cref="IJobs"/> sees (spec 0082, FR-012).
    /// </summary>
    public static JobStoreCall OpenForCaller(IServiceProvider services, ISqlSession session, ISqlDatabase database) {
        return Open(services, session, database, ReadsOwnStore(services));
    }

    /// <summary>
    /// Whether a change the Jobs module's operations make in the scope of <paramref name="services"/> would reach the jobs
    /// of other tenants (spec 0082, FR-036 and FR-037): the caller is in a tenant, and the host keeps one store for every tenant. A
    /// queue's pause and a schedule are the store's there, not the tenant's: a queue holds the jobs of every tenant, and a
    /// schedule's job runs in no tenant. The operations that pause, resume or run them refuse such a caller; under a store
    /// per tenant a tenant's store has its own, and nothing is refused.
    /// </summary>
    public static bool CrossesTenants(IServiceProvider services) {
        return services.GetService(typeof(IStoreLoop)) is null && TenantLabel.Read(services) is not null;
    }

    /// <summary>Whether the scope of <paramref name="services"/> works on the application's own store when it reads jobs.</summary>
    public static bool ReadsOwnStore(IServiceProvider services) {
        return services.GetService(typeof(IStoreLoop)) is not null && TenantLabel.Read(services) is null;
    }
}

/// <summary>
/// The store one call works on: its session, its database and tables, its key as the worker and the hints name it, and
/// the services of its scope, which a call in a scope of its own disposes at the end.
/// </summary>
internal sealed class JobStoreCall(
    ISqlSession session,
    ISqlDatabase database,
    JobTables tables,
    string key,
    IServiceProvider services,
    AsyncServiceScope? owned) : IAsyncDisposable {
    public ISqlSession Session { get; } = session;

    public ISqlDatabase Database { get; } = database;

    public JobTables Tables { get; } = tables;

    /// <summary>The store's key: its tenant under a store per tenant, empty for the application's own store.</summary>
    public string Key { get; } = key;

    /// <summary>The services of the scope the session belongs to.</summary>
    public IServiceProvider Services { get; } = services;

    /// <inheritdoc />
    public ValueTask DisposeAsync() {
        return owned?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}

/// <summary>
/// What the worker looks for in one kind of store (spec 0070): the names and queues of the jobs kept there, and their
/// tables. A host with one database has one kind, with every job; one that keeps stores apart has the tenants' stores and
/// the application's own, each with its jobs only, so a claim considers only the jobs that belong in its store.
/// </summary>
internal sealed class JobStoreKind {
    private readonly bool? _own;

    /// <param name="jobs">Every job of the application.</param>
    /// <param name="own">
    /// <see langword="null"/> on one database, where the one store keeps every job; otherwise whether this is the
    /// application's own store.
    /// </param>
    public JobStoreKind(IEnumerable<JobDescriptor> jobs, bool? own) {
        _own = own;
        Jobs = [.. jobs.Where(Holds)];
        Known = Jobs.SelectMany(static job => job.Aliases.Prepend(job.Name)).Distinct(StringComparer.Ordinal).ToArray();
        Queues = Jobs.Select(static job => job.Queue).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .ToArray();
        Tables = own == true ? JobTables.Own : JobTables.Default;
    }

    /// <summary>The jobs kept in this kind of store.</summary>
    public IReadOnlyList<JobDescriptor> Jobs { get; }

    /// <summary>Their names and former names.</summary>
    public string[] Known { get; }

    /// <summary>Their queues, in order.</summary>
    public string[] Queues { get; }

    /// <summary>The store's tables.</summary>
    public JobTables Tables { get; }

    /// <summary>Whether no job is kept in this kind of store: the worker then does not look into it.</summary>
    public bool IsEmpty => Jobs.Count == 0;

    /// <summary>Whether <paramref name="job"/> is kept here.</summary>
    public bool Holds(JobDescriptor job) {
        return _own is not { } own || job.OwnStore == own;
    }
}

/// <summary>
/// Present when the host registered the migration stream of the application's own job store (spec 0070): the job worker
/// refuses to start without it on a host with jobs of that store.
/// </summary>
internal sealed class JobsOwnStoreTables;
