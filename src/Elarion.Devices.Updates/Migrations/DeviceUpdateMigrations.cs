using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Devices.Updates.Migrations;

/// <summary>The migration stream of releases and rollouts, which are the whole application's and in its own store.</summary>
internal static class DeviceUpdateMigrations {
    /// <summary>The stream, registered once by <c>AddElarionDeviceUpdates</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Devices.Updates",
        HistoryTableName = "elarion_device_updates_schema_history",
        Store = MigrationStore.Own,
        Scopes = [new MigrationStreamScope(typeof(DeviceUpdateMigrations).Assembly, typeof(DeviceUpdateMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1: creates <c>elarion_device_releases</c>, <c>elarion_device_rollouts</c> and <c>elarion_device_updates</c>.
/// </summary>
/// <remarks>No foreign key names the device, so that this stream does not depend on the order it runs in.</remarks>
internal sealed class DeviceUpdateTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the tables of device releases, rollouts and updates";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion device update store");
        // An image is read in parts: kept uncompressed, a part is read without the rest.
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE elarion_device_releases (
                id uuid NOT NULL,
                kind character varying(64) NOT NULL,
                version character varying(64) NOT NULL,
                number bigint NOT NULL,
                models text[] NOT NULL,
                size integer NOT NULL,
                sha256 character varying(64) NOT NULL,
                manifest text NOT NULL,
                signature bytea NOT NULL,
                image bytea NOT NULL,
                created_at timestamp with time zone NOT NULL,
                CONSTRAINT "PK_elarion_device_releases" PRIMARY KEY (id),
                CONSTRAINT "UX_elarion_device_releases_kind_version" UNIQUE (kind, version),
                CONSTRAINT "UX_elarion_device_releases_kind_number" UNIQUE (kind, number)
            );
            ALTER TABLE elarion_device_releases ALTER COLUMN image SET STORAGE EXTERNAL;

            CREATE TABLE elarion_device_rollouts (
                id uuid NOT NULL,
                release_id uuid NOT NULL,
                kind character varying(64) NOT NULL,
                state smallint NOT NULL,
                first_count integer NOT NULL,
                first_devices text[] NOT NULL,
                at_once integer NOT NULL,
                stop_after integer NOT NULL,
                window_from smallint,
                window_to smallint,
                time_zone character varying(64),
                created_at timestamp with time zone NOT NULL,
                changed_at timestamp with time zone NOT NULL,
                CONSTRAINT "PK_elarion_device_rollouts" PRIMARY KEY (id),
                CONSTRAINT "FK_elarion_device_rollouts_release" FOREIGN KEY (release_id)
                    REFERENCES elarion_device_releases (id) ON DELETE CASCADE
            );
            CREATE INDEX "IX_elarion_device_rollouts_running" ON elarion_device_rollouts (kind, created_at DESC) WHERE state = 0;
            CREATE UNIQUE INDEX "UX_elarion_device_rollouts_release" ON elarion_device_rollouts (release_id) WHERE state = 0;
            CREATE INDEX "IX_elarion_device_rollouts_release_id" ON elarion_device_rollouts (release_id);

            CREATE TABLE elarion_device_updates (
                rollout_id uuid NOT NULL,
                device_id character varying(128) NOT NULL,
                state smallint NOT NULL,
                starts integer NOT NULL,
                started_at timestamp with time zone,
                offered_at timestamp with time zone NOT NULL,
                ended_at timestamp with time zone,
                error character varying(500),
                CONSTRAINT "PK_elarion_device_updates" PRIMARY KEY (rollout_id, device_id),
                CONSTRAINT "FK_elarion_device_updates_rollout" FOREIGN KEY (rollout_id)
                    REFERENCES elarion_device_rollouts (id) ON DELETE CASCADE
            );
            CREATE INDEX "IX_elarion_device_updates_device_id" ON elarion_device_updates (device_id) WHERE state <> 1;
            CREATE INDEX "IX_elarion_device_updates_state" ON elarion_device_updates (rollout_id, state);
            """,
            cancellationToken);
    }
}
