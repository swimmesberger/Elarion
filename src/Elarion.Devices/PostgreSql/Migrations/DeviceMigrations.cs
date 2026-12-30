using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.TenantColumns;

namespace Elarion.Devices.PostgreSql.Migrations;

/// <summary>
/// The device store's migration stream (ADR-0143, ADR-0145): the steps that create and change the tables of the devices,
/// their keys and their pairing codes, with a version sequence and a history of their own, <c>elarion_devices_schema_history</c>,
/// where the connection points. The tables sit beside it, in the application's schema.
/// </summary>
internal static class DeviceMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlDevices</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Devices",
        HistoryTableName = "elarion_devices_schema_history",
        Scopes = [
            new MigrationStreamScope(typeof(DeviceMigrations).Assembly,
                typeof(DeviceMigrations).Namespace)
        ]
    };
}

/// <summary>
/// Version 1 of the device identity stream: creates <c>elarion_device_keys</c>, <c>elarion_device_pairing_codes</c> and
/// the pairing-code indexes, each only when it is missing. A database whose EF Core model held the tables
/// (<c>UseElarionDeviceIdentity</c>, <c>[GenerateElarionDeviceIdentity]</c> before ADR-0145) keeps them, every device
/// key and every outstanding code: the columns, the keys and the index names are the ones that mapping produced with
/// its defaults.
/// </summary>
internal sealed class DeviceIdentityTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the device key and pairing code tables";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion device store");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_device_keys (
                device_id character varying(128) NOT NULL,
                key bytea NOT NULL,
                created_on_utc timestamp with time zone NOT NULL,
                CONSTRAINT "PK_elarion_device_keys" PRIMARY KEY (device_id)
            );
            CREATE TABLE IF NOT EXISTS elarion_device_pairing_codes (
                code_hash character varying(64) NOT NULL,
                device_id character varying(128) NOT NULL,
                expires_on_utc timestamp with time zone NOT NULL,
                created_on_utc timestamp with time zone NOT NULL,
                CONSTRAINT "PK_elarion_device_pairing_codes" PRIMARY KEY (code_hash)
            );
            CREATE INDEX IF NOT EXISTS "IX_elarion_device_pairing_codes_device_id"
                ON elarion_device_pairing_codes (device_id);
            CREATE INDEX IF NOT EXISTS "IX_elarion_device_pairing_codes_expires_on_utc"
                ON elarion_device_pairing_codes (expires_on_utc);
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 2 of the device identity stream (ADR-0262): <c>elarion_device_keys</c> gets <c>protected_key</c>, the key
/// encrypted at rest, and <c>key</c> may be empty. It converts no row: encrypting needs the host's protector, whose key
/// ring may not be readable before the plan has run. <see cref="DeviceKeyProtectionStart"/> converts them afterwards.
/// </summary>
/// <remarks>A node of an older version keeps writing <c>key</c> alone, which the constraint allows.</remarks>
internal sealed class DeviceKeyProtectionMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Add the encrypted device key";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion device store");
        return context.ExecuteSqlAsync(
            """
            ALTER TABLE elarion_device_keys ALTER COLUMN key DROP NOT NULL;
            ALTER TABLE elarion_device_keys ADD COLUMN protected_key text;
            ALTER TABLE elarion_device_keys ADD CONSTRAINT "CK_elarion_device_keys_key"
                CHECK (key IS NOT NULL OR protected_key IS NOT NULL);
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 3 of the device stream (spec 0111, ADR-0269): creates <c>elarion_devices</c>, makes every device an earlier
/// version paired, or issued a code for, a row of it, and lets a used pairing code be repeated.
/// </summary>
/// <remarks>
/// A node of the earlier version keeps pairing during a rolling deployment. It knows only <c>elarion_device_keys</c> and
/// looks at <c>expires_on_utc</c> alone, so a used code expires when it is used and <c>repeat_until</c> says how long its
/// request can be repeated; <see cref="DeviceAdoption"/> brings the devices it paired along later.
/// </remarks>
internal sealed class DevicesTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "3";

    /// <inheritdoc />
    public string Description => "Create the device table";

    /// <inheritdoc />
    public async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion device store");
        await context.ExecuteSqlAsync(
            """
            CREATE TABLE elarion_devices (
                device_id character varying(128) NOT NULL,
                tenant_id text,
                kind character varying(64) NOT NULL,
                name character varying(200) NOT NULL,
                state smallint NOT NULL,
                hardware_id character varying(128),
                token_hash character varying(64),
                next_token_hash character varying(64),
                kind_assigned boolean NOT NULL,
                credential_generation integer NOT NULL,
                refused_at timestamp with time zone,
                refused_for character varying(128),
                created_at timestamp with time zone NOT NULL,
                paired_at timestamp with time zone,
                CONSTRAINT "PK_elarion_devices" PRIMARY KEY (device_id)
            );
            CREATE UNIQUE INDEX "UX_elarion_devices_hardware_id"
                ON elarion_devices (COALESCE(tenant_id, ''), hardware_id) WHERE hardware_id IS NOT NULL AND state <> 3;
            CREATE INDEX "IX_elarion_devices_tenant_id_device_id" ON elarion_devices (tenant_id, device_id);

            ALTER TABLE elarion_device_pairing_codes
                ADD COLUMN adopt boolean NOT NULL DEFAULT false,
                ADD COLUMN used_token_hash character varying(64),
                ADD COLUMN paired_device_id character varying(128),
                ADD COLUMN repeat_until timestamp with time zone;
            CREATE INDEX "IX_elarion_device_pairing_codes_paired_device_id"
                ON elarion_device_pairing_codes (paired_device_id) WHERE paired_device_id IS NOT NULL;
            """,
            cancellationToken).ConfigureAwait(false);
        await context.ExecuteSqlAsync(DeviceAdoption.EveryPairedDevice, cancellationToken).ConfigureAwait(false);
        await context.ExecuteSqlAsync(DeviceAdoption.EveryIssuedDevice, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Version 4 of the device stream (spec 0120, ADR-0270): the contacts and reports of devices, and their history. It adds no
/// rows, so nobody knows whether a device is there until its next contact.
/// </summary>
internal sealed class DeviceStatusTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "4";

    /// <inheritdoc />
    public string Description => "Create the tables of device status and history";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion device store");
        // No index has last_seen_at or offline_since: with room in each page the frequent update then touches no index.
        // The documents are json, not jsonb: a device may send a \u0000, which jsonb refuses.
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE elarion_device_status (
                device_id character varying(128) NOT NULL,
                last_seen_at timestamp with time zone,
                watched_from timestamp with time zone,
                offline_since timestamp with time zone,
                software_version character varying(64),
                hardware_model character varying(64),
                protocol_version character varying(64),
                started_at timestamp with time zone,
                restart_reason character varying(200),
                uptime_at timestamp with time zone,
                status json,
                status_at timestamp with time zone,
                CONSTRAINT "PK_elarion_device_status" PRIMARY KEY (device_id),
                CONSTRAINT "FK_elarion_device_status_device_id" FOREIGN KEY (device_id)
                    REFERENCES elarion_devices (device_id) ON DELETE CASCADE
            ) WITH (fillfactor = 70);

            CREATE TABLE elarion_device_history (
                id bigint GENERATED ALWAYS AS IDENTITY NOT NULL,
                device_id character varying(128) NOT NULL,
                source smallint NOT NULL,
                kind character varying(64) NOT NULL,
                at timestamp with time zone NOT NULL,
                device_at timestamp with time zone,
                message character varying(500),
                data json,
                entry_key character varying(64),
                CONSTRAINT "PK_elarion_device_history" PRIMARY KEY (id),
                CONSTRAINT "FK_elarion_device_history_device_id" FOREIGN KEY (device_id)
                    REFERENCES elarion_devices (device_id) ON DELETE CASCADE
            );
            CREATE INDEX "IX_elarion_device_history_device_id_id" ON elarion_device_history (device_id, id DESC);
            CREATE INDEX "IX_elarion_device_history_at" ON elarion_device_history (at);
            CREATE UNIQUE INDEX "UX_elarion_device_history_entry_key"
                ON elarion_device_history (device_id, entry_key) WHERE entry_key IS NOT NULL;
            """,
            cancellationToken);
    }
}

/// <summary>Version 5 of the device stream (spec 0121, ADR-0280): the number of a device's newest link.</summary>
internal sealed class DeviceLinkNumberMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "5";

    /// <inheritdoc />
    public string Description => "Add the number of the newest device link";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion device store");
        return context.ExecuteSqlAsync(
            "ALTER TABLE elarion_device_status ADD COLUMN link bigint NOT NULL DEFAULT 0;", cancellationToken);
    }
}

/// <summary>Version 6 of the device stream: a device is in the store of its tenant, so no row names one (ADR-0327).</summary>
internal sealed class DevicesWithoutTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "6";

    /// <inheritdoc />
    public string Description => "Drop the tenant of a device";

    /// <inheritdoc />
    public async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion device store");
        await TenantColumn.ThrowIfSharedAsync(context, "elarion_devices", cancellationToken).ConfigureAwait(false);
        await context.ExecuteSqlAsync(
            """
            DROP INDEX "UX_elarion_devices_hardware_id";
            DROP INDEX "IX_elarion_devices_tenant_id_device_id";
            ALTER TABLE elarion_devices DROP COLUMN tenant_id;
            CREATE UNIQUE INDEX "UX_elarion_devices_hardware_id"
                ON elarion_devices (hardware_id) WHERE hardware_id IS NOT NULL AND state <> 3;
            """,
            cancellationToken);
    }
}
