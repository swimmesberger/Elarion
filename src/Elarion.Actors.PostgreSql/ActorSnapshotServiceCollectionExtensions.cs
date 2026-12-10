using Elarion;
using Elarion.Abstractions.Serialization;
using Elarion.Actors;
using Elarion.Actors.PostgreSql;
using Elarion.Actors.PostgreSql.Migrations;
using Elarion.Coordination.PostgreSql;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the PostgreSQL actor snapshot store (ADR-0047) and home lease (ADR-0048).</summary>
public static class ActorSnapshotServiceCollectionExtensions {
    /// <summary>
    /// Registers the PostgreSQL <see cref="IActorSnapshotStore"/> behind every <c>IActorState&lt;TState&gt;</c> (plus
    /// the <see cref="IActorStateReader"/> query-side companion) and its migration stream <c>Elarion.Actors</c>.
    /// </summary>
    /// <remarks>
    /// The store is written once against the SQL session (ADR-0145): the host registers its PostgreSQL database
    /// (<c>AddElarionPostgreSql</c>), with or without EF Core contexts on it, and runs the migration plan
    /// (<c>AddElarionMigrations</c>), which creates <c>elarion_actor_snapshots</c>. Each snapshot read or write runs on
    /// a session of its own, outside any request's unit of work, on the tenant catalog: the stream belongs to the
    /// catalog's set, because an actor has no tenant (ADR-0166). On a host with one database that is the database.
    /// </remarks>
    public static IServiceCollection AddElarionPostgreSqlActorSnapshots(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        services.AddElarionJson();
        services.TryAddSingleton(TimeProvider.System);
        services.RemoveAll<IActorSnapshotStore>();
        services.AddSingleton<IActorSnapshotStore, PostgreSqlActorSnapshotStore>();
        services.TryAddSingleton<IActorStateReader, ActorStateReader>();

        StoreDatabase.AddStream(services, ActorSnapshotMigrations.Stream);
        services.AddCodeMigration<ActorSnapshotsTableMigration>();
        return services;
    }

    /// <summary>
    /// Registers the PostgreSQL actor home (ADR-0048): sugar over the generic role lease (ADR-0049)
    /// — one heartbeat-renewed <c>"actors"</c> role on the app's database elects exactly one
    /// instance as the actor home, enforcing <c>[Actor(Placement = ActorPlacementMode.SingleHome)]</c>.
    /// The lease's table comes from the migration stream <c>Elarion.Coordination</c> (ADR-0145); the host runs the
    /// plan with <c>AddElarionMigrations</c>. Generated actor event consumers record this role on their outbox target group, so
    /// only the current home can claim it (ADR-0062).
    /// </summary>
    public static IServiceCollection AddElarionPostgreSqlActorHome(
        this IServiceCollection services,
        Action<RoleLeaseOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);
        var options = new RoleLeaseOptions { RoleName = "actors" };
        configure?.Invoke(options);
        services.AddElarionPostgreSqlRoleLease(options);
        services.AddElarionActorHome(options.RoleName);
        return services;
    }
}
