using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Stores;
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
/// store of the scope, and in a scope that is in none of the stores to the application's own, so it answers for the jobs kept
/// there only.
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
    /// be done: the job store adds them with a migration stream when the host keeps several stores, which it learns
    /// from the stores registered before it. The worker's refusal and a call's say the same.
    /// </summary>
    public static string OwnTablesMissing(string what) {
        return what + " The application's own store has no job tables: the job store adds them when the host keeps "
               + "several stores, and it was added before the stores. Add the stores first (UseTenantStores or "
               + "AddElarionTenantStores), then the jobs.";
    }

    /// <summary>
    /// The store a call in the scope of <paramref name="services"/> works on: the scope's own store, or the application's own
    /// store when <paramref name="ownStore"/> asks for it and the host keeps stores apart. There, a scope whose session holds an open
    /// transaction and is in none of the others is on the own store already and works in its transaction; any other scope gets a scope
    /// of its own on the own store, whose statements commit when they return.
    /// </summary>
    /// <param name="services">The services of the caller's scope.</param>
    /// <param name="ownStore">Whether the call works on the application's own store.</param>
    /// <param name="refuseIn">
    /// The job of an enqueue, which is refused where it would be written to another store than the caller's: one of the
    /// own store in an open transaction of another store (spec 0070, FR-005), one of the other stores in a scope that is in none
    /// of them; <see langword="null"/> for a call that reads or changes jobs.
    /// </param>
    public static JobStoreCall Open(IServiceProvider services, bool ownStore, JobDescriptor? refuseIn = null) {
        if (services.GetService(typeof(IStoreLoop)) is not IStoreLoop loop)
            return new JobStoreCall(services, JobTables.Default, OwnKey, null);

        var key = StoreScope.In(services).Key;
        if (ownStore && services.GetService(typeof(JobsOwnStoreTables)) is null)
            throw new InvalidOperationException(OwnTablesMissing(refuseIn is null
                ? "The jobs of the application's own store cannot be read or changed."
                : $"The job '{refuseIn.Name}' cannot be enqueued: it belongs to the application's own store."));

        if (!ownStore) {
            // The application's own store keeps no such job: the enqueue would fail on a table that is not there, or put the job
            // where no worker looks for it.
            if (key is null && refuseIn is not null)
                throw new InvalidOperationException(
                    $"The job '{refuseIn.Name}' cannot be enqueued in a scope that is in none of the host's stores, or in the "
                    + "application's own: it is kept in the store it is enqueued in. Open the scope in that store first "
                    + "(IStoreLoop.Store; with Elarion.Tenancy also ITenantContext.Scope or ITenantLoop).");

            return new JobStoreCall(services, JobTables.Default, key ?? OwnKey, null);
        }

        if (services.GetRequiredService<ISqlSession>().CurrentTransaction is not null) {
            if (key is not null && refuseIn is not null)
                throw new InvalidOperationException(
                    $"The job '{refuseIn.Name}' cannot be enqueued in this unit of work: the job belongs to the "
                    + $"application's own store, which is another database than the store '{key}' that the unit of "
                    + "work writes to, so the job could not commit with it. Enqueue it from a [NoTransaction] handler or "
                    + "after the unit of work committed.");

            if (key is null) return new JobStoreCall(services, JobTables.Own, OwnKey, null);
        }

        var scope = loop.OwnStore.CreateAsyncScope();
        return new JobStoreCall(scope.ServiceProvider, JobTables.Own, OwnKey, scope);
    }

    /// <summary>
    /// The store of the scope a job runs or ends in: the queue opened it on the store its message is in.
    /// </summary>
    public static JobStoreCall OpenForRun(IServiceProvider services) {
        if (services.GetService(typeof(IStoreLoop)) is null) return new JobStoreCall(services, JobTables.Default, OwnKey, null);

        var key = StoreScope.In(services).Key;
        return new JobStoreCall(services, key is null ? JobTables.Own : JobTables.Default, key ?? OwnKey, null);
    }

    /// <summary>
    /// The store a call that reads or changes jobs works on: the scope's; in a scope that is in none of the stores,
    /// where the host keeps them apart, the application's own (spec 0070, FR-006). <see cref="SqlJobs"/> and the Jobs module's reads open it
    /// alike, so the operations see the jobs <see cref="IJobs"/> sees (spec 0082, FR-012).
    /// </summary>
    public static JobStoreCall OpenForCaller(IServiceProvider services) {
        return Open(services, ReadsOwnStore(services));
    }

    /// <summary>Whether the scope of <paramref name="services"/> works on the application's own store when it reads jobs.</summary>
    public static bool ReadsOwnStore(IServiceProvider services) {
        return services.GetService(typeof(IStoreLoop)) is not null && StoreScope.In(services).Key is null;
    }
}

/// <summary>
/// The store one call works on: the services of its scope, with their session and their queue, and its tables and key.
/// </summary>
/// <param name="services">The services of the scope the call works in.</param>
/// <param name="tables">The store's tables.</param>
/// <param name="key">The store's key, empty for the application's own and on one database.</param>
/// <param name="owned">A scope of the call's own, which ends with it.</param>
internal sealed class JobStoreCall(IServiceProvider services, JobTables tables, string key, AsyncServiceScope? owned) : IAsyncDisposable {
    public IServiceProvider Services { get; } = services;

    public ISqlSession Session { get; } = services.GetRequiredService<ISqlSession>();

    public IQueueStore Queue => field ??= Services.GetRequiredService<IQueueStore>();

    public JobTables Tables { get; } = tables;

    /// <summary>The store's key, empty for the application's own store.</summary>
    public string Key { get; } = key;

    /// <summary>
    /// The transaction a change of a job's message and its record commits in: the one that is open, with nothing to pay for a
    /// savepoint, or one of its own.
    /// </summary>
    public async ValueTask<JobStoreUnit> BeginAsync(CancellationToken ct) {
        return new JobStoreUnit(Session.CurrentTransaction is not null
            ? null
            : await Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false));
    }

    /// <summary>Tells the client event of a change once it committed.</summary>
    public void Changed(JobChange change) {
        JobsCommitted.Changed(Session, Services, change);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() {
        return owned?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}

/// <summary>The transaction of <see cref="JobStoreCall.BeginAsync"/>.</summary>
internal readonly struct JobStoreUnit(IUnitOfWorkScope? owned) : IAsyncDisposable {
    public ValueTask CommitAsync(CancellationToken ct) => owned?.CommitAsync(ct) ?? ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => owned?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>
/// The jobs of one kind of store (spec 0070). A host with one database has one kind, with every job; one that keeps stores
/// apart has those and the application's own, each with its jobs only.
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
    }

    /// <summary>The jobs kept in this kind of store.</summary>
    public IReadOnlyList<JobDescriptor> Jobs { get; }

    /// <summary>Their names and former names.</summary>
    public string[] Known { get; }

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
