using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Devices.PostgreSql.Migrations;

/// <summary>
/// The device identity stores' migration stream (ADR-0143, ADR-0145): the steps that create and change the device key
/// and pairing-code tables, with a version sequence and a history of their own, <c>elarion_devices_schema_history</c>,
/// where the connection points. The tables sit beside it, in the application's schema.
/// </summary>
internal static class DeviceIdentityMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlDeviceIdentity</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Devices",
        HistoryTableName = "elarion_devices_schema_history",
        // Not a tenant's: on a store per tenant it is in the catalog (ADR-0160).
        Store = MigrationStore.Catalog,
        Scopes = [
            new MigrationStreamScope(typeof(DeviceIdentityMigrations).Assembly,
                typeof(DeviceIdentityMigrations).Namespace)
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
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion device identity store");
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
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion device identity store");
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
