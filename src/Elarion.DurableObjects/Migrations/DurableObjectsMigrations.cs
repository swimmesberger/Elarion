using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.TenantColumns;

namespace Elarion.DurableObjects.Migrations;

/// <summary>
/// The migration stream of the durable object store (spec 0074, FR-028): its own history table. A host without the package has none of its tables.
/// </summary>
internal static class DurableObjectsMigrations {
    /// <summary>The store's name in the refusal of a database it does not support.</summary>
    public const string StoreName = "The Elarion durable object store";

    /// <summary>The stream, registered once by <c>AddElarionDurableObjects</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.DurableObjects",
        HistoryTableName = "elarion_durable_objects_schema_history",
        Scopes = [new MigrationStreamScope(typeof(DurableObjectsMigrations).Assembly, typeof(DurableObjectsMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the durable object stream (spec 0074): <c>elarion_durable_objects</c>, one row per object that holds a
/// state or an alarm, on PostgreSQL only.
/// </summary>
/// <remarks>
/// <para>
/// An object is its tenant, its class's stored name and its key; an object outside a tenant has the empty tenant, because
/// a key column cannot be null. The state is <c>json</c>, not <c>jsonb</c>: <c>json</c> keeps the text as written, so the
/// discriminator of a polymorphic state stays its first member, which the reader needs. It is null while only an alarm is
/// set. <c>version</c> counts the saves; <c>alarm_on_utc</c> is the time of the object's one alarm, whose message waits in
/// the queue.
/// </para>
/// <para>
/// A call locks the object's row; an object nobody saved has no row, and its first call inserts one under the lock and
/// deletes it again when the call leaves the state and the alarm empty.
/// </para>
/// </remarks>
internal sealed class DurableObjectsTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the durable object table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, DurableObjectsMigrations.StoreName,
            "a call locks the object's row and waits for it with PostgreSQL's lock timeout");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_durable_objects (
                tenant_id text NOT NULL DEFAULT '',
                name character varying(128) NOT NULL,
                key text NOT NULL,
                state json,
                version bigint NOT NULL,
                alarm_on_utc timestamp with time zone,
                updated_on_utc timestamp with time zone NOT NULL,
                CONSTRAINT pk_elarion_durable_objects PRIMARY KEY (tenant_id, name, key)
            );
            """,
            cancellationToken);
    }
}

/// <summary>Version 2 of the durable object stream: an object is in the store of its tenant, so its row names none (ADR-0327).</summary>
internal sealed class DurableObjectsWithoutTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Drop the tenant of a durable object";

    /// <inheritdoc />
    public async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        await TenantColumn.ThrowIfSharedAsync(context, "elarion_durable_objects", cancellationToken).ConfigureAwait(false);
        await context.ExecuteSqlAsync(
            """
            ALTER TABLE elarion_durable_objects DROP CONSTRAINT pk_elarion_durable_objects, DROP COLUMN tenant_id,
                ADD CONSTRAINT pk_elarion_durable_objects PRIMARY KEY (name, key);
            """, cancellationToken).ConfigureAwait(false);
    }
}
