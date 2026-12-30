using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Migrations;

/// <summary>
/// Builds runners of the application's migration plan over a database of the caller's choosing (ADR-0160): the plan
/// <c>AddElarionMigrations</c> configured, with every step source and stream registered, for one set of steps or both. A
/// host with several stores builds a runner for each from it; a host with one database never
/// needs it, because its <see cref="IMigrationRunner"/> runs the whole plan. Registered by <c>AddElarionMigrations</c>.
/// </summary>
public sealed class MigrationRunnerFactory {
    private readonly IServiceProvider _services;

    internal MigrationRunnerFactory(MigrationOptions options, IServiceProvider services) {
        Options = options;
        _services = services;
    }

    /// <summary>The options <c>AddElarionMigrations</c> configured: the history table, the timeouts, the step sources.</summary>
    public MigrationOptions Options { get; }

    /// <summary>
    /// A runner of the plan over <paramref name="database"/>.
    /// </summary>
    /// <param name="database">The database to migrate.</param>
    /// <param name="store">The one set of steps to run; <see langword="null"/> runs both.</param>
    /// <param name="stepServices">
    /// The provider a step's scope comes from: for one of several stores, one whose scopes are in that store, so that
    /// a code step's <c>ISqlSession</c> reaches it. <see langword="null"/> takes the application's.
    /// </param>
    public IMigrationRunner Create(IMigrationDatabase database, MigrationStore? store = null,
        IServiceProvider? stepServices = null) {
        ArgumentNullException.ThrowIfNull(database);
        var logger = _services.GetService<ILogger<MigrationRunner>>();
        var codeMigrations = _services.GetServices<ICodeMigration>().ToList();
        var requiredData = _services.GetServices<IRequiredData>().ToList();
        var sources = _services.GetServices<IMigrationStepSource>().ToList();
        if (codeMigrations.Count > 0) sources.Add(new CodeMigrationStepSource(codeMigrations));
        if (requiredData.Count > 0) sources.Add(new RequiredDataStepSource(requiredData));

        return new MigrationRunner(database, Options, logger, stepServices ?? _services, sources,
            _services.GetServices<MigrationStream>(), store);
    }
}

/// <summary>
/// The stores of a host beside the application's own one (ADR-0160). When one is registered, the <see cref="IMigrationRunner"/>
/// of <c>AddElarionMigrations</c> runs the steps of the application's own store on the configured database and then this, which
/// runs the other steps on every other store. <c>Elarion.Tenancy</c> registers it for its tenants.
/// </summary>
public interface IStoreMigrator {
    /// <summary>
    /// Runs the steps of a store that is not the application's own one on every such store, a few at a time, and records for
    /// each where it stands. Called after the steps of the application's own store ran.
    /// </summary>
    /// <returns>The steps recorded on every store, in no particular order across them.</returns>
    /// <exception cref="MigrationException">The plan failed on at least one store; the message names each.</exception>
    Task<IReadOnlyList<MigrationStepResult>> MigrateStoresAsync(CancellationToken cancellationToken);

    /// <summary>The keys of the active stores, the ones <see cref="MigrateStoresAsync"/> migrates (ADR-0166).</summary>
    Task<IReadOnlyList<string>> ListStoresAsync(CancellationToken cancellationToken);

    /// <summary>
    /// One store, for the database commands and the test fixture to act on (ADR-0166): a runner of its steps, services whose
    /// scopes are in it, its database tools. The caller disposes it.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no store of that key, or no more.</exception>
    Task<StoreTarget> OpenAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Drops every store on record, whatever its state, and leaves the application's own one as it is; whoever calls this drops
    /// that next (<c>db reset</c>). A host that was never migrated has none on record.
    /// </summary>
    Task DropStoresAsync(CancellationToken cancellationToken);
}

/// <summary>
/// One store, opened by <see cref="IStoreMigrator.OpenAsync"/> (ADR-0166): what the database commands and
/// the test fixture need to act on that store and no other.
/// </summary>
public abstract class StoreTarget : IAsyncDisposable {
    /// <summary>Creates the target of <paramref name="key"/>.</summary>
    protected StoreTarget(string key) {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Key = key;
    }

    /// <summary>The key of the store; with <c>Elarion.Tenancy</c> the id of its tenant.</summary>
    public string Key { get; }

    /// <summary>
    /// A runner of the store's steps of the plan. Its <see cref="IMigrationRunner.MigrateAsync"/> records where the store now
    /// stands, as the host's migration does.
    /// </summary>
    public abstract IMigrationRunner Runner { get; }

    /// <summary>
    /// The application's services, whose scopes are in the store, so that a scope's <c>ISqlSession</c> reaches it even while it
    /// is behind the plan.
    /// </summary>
    public abstract IServiceProvider Services { get; }

    /// <summary>The database tools on the store: describe it, empty its tables.</summary>
    public abstract IMigrationDatabaseTools Tools { get; }

    /// <summary>
    /// Drops the store and creates it again, empty; run <see cref="Runner"/> next.
    /// </summary>
    public abstract Task ResetAsync(CancellationToken cancellationToken);

    /// <inheritdoc />
    public abstract ValueTask DisposeAsync();
}

/// <summary>
/// How a host with several stores puts itself back on one database (ADR-0160): the database commands that
/// migrate a throwaway database with the whole plan (<c>db snapshot</c>, <c>db dump</c>) apply it to their copy of the
/// application's services after the provider redirected them, so that both sets of steps, those of the application's own store
/// and the others, run on that one database and a code step's session reaches it. Registered as an instance by the
/// registration that keeps the stores apart.
/// </summary>
/// <param name="apply">Changes the copied services to the shape of a host with one database.</param>
public sealed class OneDatabaseRegistration(Action<IServiceCollection> apply) {
    /// <summary>Changes <paramref name="services"/> to the shape of a host with one database.</summary>
    public void Apply(IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        apply(services);
    }

    /// <summary>Applies every <see cref="OneDatabaseRegistration"/> registered in <paramref name="services"/>.</summary>
    internal static void ApplyAll(IServiceCollection services) {
        foreach (var registration in services
                     .Where(d => d.ServiceType == typeof(OneDatabaseRegistration) && d.ImplementationInstance is not null)
                     .Select(d => (OneDatabaseRegistration)d.ImplementationInstance!)
                     .ToList())
            registration.Apply(services);
    }
}

/// <summary>
/// The <see cref="IMigrationRunner"/> of a host with several stores: everything on the application's own one, and a
/// <see cref="MigrateAsync"/> that goes on to the others.
/// </summary>
internal sealed class OwnStoreFirstMigrationRunner(
    MigrationRunner own,
    IStoreMigrator stores,
    Func<IReadOnlyList<MigrationStreamInfo>> describeWholePlan) : IMigrationRunner {
    /// <summary>The runner of the application's own store.</summary>
    public MigrationRunner Own => own;

    /// <summary>The other stores.</summary>
    public IStoreMigrator Stores => stores;

    /// <summary>The whole plan, both sets of steps, as a schema snapshot records it.</summary>
    public IReadOnlyList<MigrationStreamInfo> DescribeWholePlan() {
        return describeWholePlan();
    }

    public async Task<IReadOnlyList<MigrationStepResult>> MigrateAsync(CancellationToken cancellationToken = default) {
        var applied = await own.MigrateAsync(cancellationToken);
        var others = await stores.MigrateStoresAsync(cancellationToken);
        return [.. applied, .. others];
    }

    public Task<MigrationValidationResult> ValidateAsync(CancellationToken cancellationToken = default) {
        return own.ValidateAsync(cancellationToken);
    }

    public Task<IReadOnlyList<MigrationStepInfo>> GetPendingAsync(CancellationToken cancellationToken = default) {
        return own.GetPendingAsync(cancellationToken);
    }

    public Task BaselineAsync(string version, string? description = null, string? stream = null,
        CancellationToken cancellationToken = default) {
        return own.BaselineAsync(version, description, stream, cancellationToken);
    }

    public Task ResolveFailedAsync(string version, ResolveAction action, string? stream = null,
        CancellationToken cancellationToken = default) {
        return own.ResolveFailedAsync(version, action, stream, cancellationToken);
    }

    public Task<IReadOnlyList<MigrationStepResult>> RunRepeatableStepsAsync(CancellationToken cancellationToken = default) {
        return own.RunRepeatableStepsAsync(cancellationToken);
    }

    public IReadOnlyList<MigrationStreamInfo> DescribePlan() {
        return own.DescribePlan();
    }

    // The application's own store, like ValidateAsync; the database commands visit each other store with its own runner.
    public Task<IReadOnlyList<MigrationHistoryLocation>> FindOrphanedStreamsAsync(
        CancellationToken cancellationToken = default) {
        return own.FindOrphanedStreamsAsync(cancellationToken);
    }

    public Task<bool> DropStreamAsync(string schema, CancellationToken cancellationToken = default) {
        return own.DropStreamAsync(schema, cancellationToken);
    }
}
