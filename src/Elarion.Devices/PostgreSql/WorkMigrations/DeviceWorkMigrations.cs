using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Devices.PostgreSql.WorkMigrations;

/// <summary>
/// The migration stream of what is open for devices (spec 0121): configuration versions and commands commit with the
/// application's data, so under a store per tenant they are in each tenant's store, while the devices are in the catalog.
/// </summary>
internal static class DeviceWorkMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlDevices</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Devices.Work",
        HistoryTableName = "elarion_device_work_schema_history",
        Scopes = [new MigrationStreamScope(typeof(DeviceWorkMigrations).Assembly, typeof(DeviceWorkMigrations).Namespace)]
    };
}

/// <summary>Version 1: creates <c>elarion_device_configurations</c> and <c>elarion_device_commands</c>.</summary>
/// <remarks>No foreign key names the device, which can be in another database.</remarks>
internal sealed class DeviceWorkTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the tables of device configurations and commands";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion device store");
        // The states below 3 are the open ones; at most one command of a device is sent or running.
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE elarion_device_configurations (
                device_id character varying(128) NOT NULL,
                wanted bigint NOT NULL,
                applied bigint,
                applied_at timestamp with time zone,
                failed bigint,
                failed_at timestamp with time zone,
                error character varying(500),
                CONSTRAINT "PK_elarion_device_configurations" PRIMARY KEY (device_id)
            );

            CREATE TABLE elarion_device_commands (
                id uuid NOT NULL,
                seq bigint GENERATED ALWAYS AS IDENTITY NOT NULL,
                device_id character varying(128) NOT NULL,
                tenant_id text,
                kind character varying(64) NOT NULL,
                name character varying(64) NOT NULL,
                arguments json NOT NULL,
                state smallint NOT NULL,
                runs_for interval NOT NULL,
                created_at timestamp with time zone NOT NULL,
                expires_at timestamp with time zone NOT NULL,
                sent_at timestamp with time zone,
                ended_at timestamp with time zone,
                result json,
                error character varying(500),
                CONSTRAINT "PK_elarion_device_commands" PRIMARY KEY (id)
            );
            CREATE INDEX "IX_elarion_device_commands_device_id_seq" ON elarion_device_commands (device_id, seq DESC);
            CREATE INDEX "IX_elarion_device_commands_open" ON elarion_device_commands (device_id, seq) WHERE state < 3;
            CREATE INDEX "IX_elarion_device_commands_expires_at" ON elarion_device_commands (expires_at) WHERE state < 3;
            CREATE INDEX "IX_elarion_device_commands_ended_at" ON elarion_device_commands (ended_at) WHERE state >= 3;
            CREATE UNIQUE INDEX "UX_elarion_device_commands_sent"
                ON elarion_device_commands (device_id) WHERE state IN (1, 2);
            """,
            cancellationToken);
    }
}

/// <summary>Version 2: the queue decides which command is next and which is overdue (spec 0142, FR-023).</summary>
/// <remarks>A command that is open now has no message, so nothing would send it or end it: it ends here, and says why.</remarks>
internal sealed class DeviceCommandsOnTheQueueMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Leave the order and the expiry of device commands to the queue";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return context.ExecuteSqlAsync(
            """
            DROP INDEX "UX_elarion_device_commands_sent";
            DROP INDEX "IX_elarion_device_commands_expires_at";
            UPDATE elarion_device_commands
            SET state = 6, ended_at = now(), error = 'It was open when device commands moved to the queue. Send it again.'
            WHERE state < 3;
            """,
            cancellationToken);
    }
}
