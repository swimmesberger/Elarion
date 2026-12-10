using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Actors.PostgreSql.Migrations;

/// <summary>
/// The actor snapshots' migration stream (ADR-0143, ADR-0145): the steps that create and change the snapshot table,
/// with a version sequence and a history of their own, <c>elarion_actor_schema_history</c>, where the connection
/// points. The table sits beside it, in the application's schema. It belongs to the catalog's set of steps
/// (ADR-0166): an actor's identity has no tenant, so under a store per tenant its snapshot is the application's and
/// lives in the tenant catalog; on a host with one database the catalog is that database.
/// </summary>
internal static class ActorSnapshotMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlActorSnapshots</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Actors",
        HistoryTableName = "elarion_actor_schema_history",
        Store = MigrationStore.Catalog,
        Scopes = [new MigrationStreamScope(typeof(ActorSnapshotMigrations).Assembly, typeof(ActorSnapshotMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the actor stream: creates <c>elarion_actor_snapshots</c> only when it is missing. A database whose EF
/// Core model held the table (<c>UseElarionActorSnapshots</c>, <c>[GenerateElarionActorSnapshots]</c> before
/// ADR-0145) keeps it and every snapshot in it: the columns are the ones that mapping produced with its defaults.
/// </summary>
internal sealed class ActorSnapshotsTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the actor snapshots table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion actor snapshot store");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_actor_snapshots (
                actor_name character varying(256) NOT NULL,
                actor_key character varying(512) NOT NULL,
                state jsonb NOT NULL,
                updated_on_utc timestamp with time zone NOT NULL,
                version bigint NOT NULL,
                CONSTRAINT pk_elarion_actor_snapshots PRIMARY KEY (actor_name, actor_key)
            );
            """,
            cancellationToken);
    }
}
