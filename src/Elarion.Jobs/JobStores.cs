using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Stores;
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
               + "store per tenant, and it was added before the stores. Add the stores first (UseTenantStores or "
               + "AddElarionTenantStores), then the jobs.";
    }

    /// <summary>
    /// The store a call in the scope of <paramref name="services"/> works on: the scope's own store, or the application's own
    /// store when <paramref name="ownStore"/> asks for it and the host keeps stores apart. There, a scope whose session holds an open
    /// transaction without a label is on the own store already and works in its transaction; any other scope gets a scope
    /// of its own on the own store, whose statements commit when they return.
    /// </summary>
    /// <param name="services">The services of the caller's scope.</param>
    /// <param name="ownStore">Whether the call works on the application's own store.</param>
    /// <param name="refuseIn">
    /// The job of an enqueue, which is refused where it would be written to another store than the caller's: one of the
    /// own store in an open transaction of a tenant's store (spec 0070, FR-005), one of a tenant's store in a scope without
    /// a tenant; <see langword="null"/> for a call that reads or changes jobs.
    /// </param>
    /// <param name="noTenant">
    /// Whether what the call writes belongs to no tenant where the host has one database, as the schedules do: the call then
    /// works in the system scope there. A job of the application's own store always does. Called in a tenant and outside a
    /// transaction, it gets a scope of its own, because its commit would save what the caller has not saved yet, in no tenant.
    /// </param>
    public static JobStoreCall Open(IServiceProvider services, bool ownStore, JobDescriptor? refuseIn = null, bool noTenant = false) {
        var label = TenantLabel.Read(services);
        if (services.GetService(typeof(IStoreLoop)) is not IStoreLoop loop) {
            if (label is null || !(ownStore || noTenant)) return new JobStoreCall(services, JobTables.Default, OwnKey, null);

            if (services.GetRequiredService<ISqlSession>().CurrentTransaction is not null)
                return new JobStoreCall(services, JobTables.Default, OwnKey, services.GetRequiredService<ITenantContext>().SystemScope());

            var apart = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            // Never left: it ends with the scope.
            _ = apart.ServiceProvider.GetRequiredService<ITenantContext>().SystemScope();
            return new JobStoreCall(apart.ServiceProvider, JobTables.Default, OwnKey, apart);
        }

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

            return new JobStoreCall(services, JobTables.Default, label ?? OwnKey, null);
        }

        if (services.GetRequiredService<ISqlSession>().CurrentTransaction is not null) {
            if (label is not null && refuseIn is not null)
                throw new InvalidOperationException(
                    $"The job '{refuseIn.Name}' cannot be enqueued in this unit of work: the job belongs to the "
                    + $"application's own store, which is another database than the store of '{label}' that the unit of "
                    + "work writes to, so the job could not commit with it. Enqueue it from a [NoTransaction] handler or "
                    + "after the unit of work committed.");

            if (label is null) return new JobStoreCall(services, JobTables.Own, OwnKey, null);
        }

        var scope = loop.OwnStore.CreateAsyncScope();
        return new JobStoreCall(scope.ServiceProvider, JobTables.Own, OwnKey, scope);
    }

    /// <summary>
    /// <see cref="Open"/> for a call that writes. In a transaction of a caller in a tenant, what the EF Core contexts of the
    /// scope have not saved is written first, still in that tenant: every commit on the session saves them, one of a savepoint
    /// too, and in the system scope they would be neither stamped nor checked (ADR-0294).
    /// </summary>
    public static async ValueTask<JobStoreCall> OpenToWriteAsync(IServiceProvider services, bool ownStore, CancellationToken ct,
        JobDescriptor? refuseIn = null, bool noTenant = false) {
        if ((ownStore || noTenant) && CrossesTenants(services)
            && services.GetRequiredService<ISqlSession>() is { CurrentTransaction: not null } and ISqlSessionEnlistment session)
            await session.FlushAsync(ct).ConfigureAwait(false);
        return Open(services, ownStore, refuseIn, noTenant);
    }

    /// <summary>
    /// The store of the scope a job runs or ends in: the queue opened it on the store its message is in, and entered the
    /// job's tenant.
    /// </summary>
    public static JobStoreCall OpenForRun(IServiceProvider services) {
        if (services.GetService(typeof(IStoreLoop)) is null) return new JobStoreCall(services, JobTables.Default, OwnKey, null);

        var label = TenantLabel.Read(services);
        return new JobStoreCall(services, label is null ? JobTables.Own : JobTables.Default, label ?? OwnKey, null);
    }

    /// <summary>
    /// The store a call that reads or changes jobs works on: the scope's; in a scope without a label, where the host keeps
    /// stores apart, the application's own (spec 0070, FR-006). <see cref="SqlJobs"/> and the Jobs module's reads open it
    /// alike, so the operations see the jobs <see cref="IJobs"/> sees (spec 0082, FR-012).
    /// </summary>
    public static JobStoreCall OpenForCaller(IServiceProvider services) {
        return Open(services, ReadsOwnStore(services));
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
/// The store one call works on: the services of its scope, with their session and their queue, and its tables and key.
/// </summary>
/// <param name="services">The services of the scope the call works in.</param>
/// <param name="tables">The store's tables.</param>
/// <param name="key">The store's key: its tenant under a store per tenant, empty otherwise.</param>
/// <param name="owned">What the call entered and leaves at its end: a scope of its own, or the system scope.</param>
internal sealed class JobStoreCall(IServiceProvider services, JobTables tables, string key, object? owned) : IAsyncDisposable {
    public IServiceProvider Services { get; } = services;

    public ISqlSession Session { get; } = services.GetRequiredService<ISqlSession>();

    public IQueueStore Queue => field ??= Services.GetRequiredService<IQueueStore>();

    public JobTables Tables { get; } = tables;

    /// <summary>The store's key: its tenant under a store per tenant, empty for the application's own store.</summary>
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
        switch (owned) {
            case IAsyncDisposable scope:
                return scope.DisposeAsync();
            case IDisposable entered:
                entered.Dispose();
                break;
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>The transaction of <see cref="JobStoreCall.BeginAsync"/>.</summary>
internal readonly struct JobStoreUnit(IUnitOfWorkScope? owned) : IAsyncDisposable {
    public ValueTask CommitAsync(CancellationToken ct) => owned?.CommitAsync(ct) ?? ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => owned?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>
/// The jobs of one kind of store (spec 0070). A host with one database has one kind, with every job; one that keeps stores
/// apart has the tenants' stores and the application's own, each with its jobs only.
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
