using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Elarion.Migrations;
using Xunit;

namespace Elarion.Tests.Packaging;

/// <summary>
/// Spec 0154, FR-003 and SC-004: a store that moved to another package keeps the name of its migration stream, its history table and
/// its steps, so a database made before the move has nothing pending. A step is known to a database by its version and the name of its
/// class.
/// </summary>
public sealed class PackageMovesTests {
    // Written down from the packages as they were before the moves. A store that gets a step adds it here.
    private static readonly string[] Streams = [
        "Elarion.Agents in elarion_agents_schema_history: 1 AgentSessionTablesMigration, 2 AgentSessionAccessModeMigration, "
        + "3 AgentSessionWithoutTenantMigration",
        "Elarion.Agents.Tasks in elarion_agent_tasks_schema_history: 1 AgentTaskTablesMigration",
        "Elarion.AppPasswords in elarion_app_passwords_schema_history: 1 AppPasswordsTableMigration, 2 AppPasswordsExpiryMigration, "
        + "3 ServiceAccountsMigration, 4 AppPasswordHolderMigration, 5 ServiceAccountPermissionsMigration, 6 ServiceAccountVersionMigration",
        "Elarion.Auditing in elarion_audit_schema_history: 1 AuditLogTableMigration, 2 AuditLogTenantMigration, "
        + "3 AuditLogTenantIndexMigration, 4 AuditLogWithoutTenantMigration",
        "Elarion.Auditing.Catalog in elarion_catalog_audit_schema_history: 1 AuditCatalogLogTableMigration, "
        + "2 AuditCatalogLogWithoutTenantMigration",
        "Elarion.Auditing.Sealing in elarion_audit_seal_schema_history: 1 AuditSealTableMigration",
        "Elarion.Auditing.Sealing.Catalog in elarion_catalog_audit_seal_schema_history: 1 AuditSealCatalogTableMigration",
        "Elarion.Blobs in elarion_blobs_schema_history: 1 BlobTablesMigration, 2 BlobContentRowsMigration",
        "Elarion.Blobs.StagedUploads in elarion_staged_uploads_schema_history: 1 StagedUploadTableMigration, "
        + "2 StagedUploadContentRowsMigration, 3 StagedUploadPlaceMigration",
        "Elarion.ClientCommands in elarion_client_commands_schema_history: 1 ClientCommandTableMigration, 2 ClientCommandsWithoutTenantMigration",
        "Elarion.Connections in elarion_connections_schema_history: 1 ClientCallTableMigration",
        "Elarion.Coordination in elarion_coordination_schema_history: 1 RoleLeasesTableMigration, 2 DropHolderAddressMigration",
        "Elarion.DataProtection in elarion_data_protection_schema_history: 1 KeyRingTableMigration",
        "Elarion.Devices in elarion_devices_schema_history: 1 DeviceIdentityTablesMigration, 2 DeviceKeyProtectionMigration, "
        + "3 DevicesTableMigration, 4 DeviceStatusTablesMigration, 5 DeviceLinkNumberMigration, 6 DevicesWithoutTenantMigration",
        "Elarion.Devices.Updates in elarion_device_updates_schema_history: 1 DeviceUpdateTablesMigration",
        "Elarion.Devices.Work in elarion_device_work_schema_history: 1 DeviceConfigurationTableMigration",
        "Elarion.DurableObjects in elarion_durable_objects_schema_history: 1 DurableObjectsTableMigration, 2 DurableObjectsWithoutTenantMigration",
        "Elarion.Idempotency in elarion_idempotency_schema_history: 1 IdempotencyKeysTableMigration",
        "Elarion.Identity in elarion_identity_schema_history: 1 IdentityTablesMigration",
        "Elarion.Jobs in elarion_jobs_schema_history: 1 JobTablesMigration, 2 JobParentAndTraceMigration, 3 JobsWithoutTenantMigration",
        "Elarion.Jobs.Catalog in elarion_catalog_jobs_schema_history: 1 JobsCatalogTablesMigration, 2 JobsCatalogParentAndTraceMigration, "
        + "3 JobsCatalogWithoutTenantMigration",
        "Elarion.Journals in elarion_journals_schema_history: 1 JournalTablesMigration, 2 JournalWithoutTenantMigration",
        "Elarion.Journals.Catalog in elarion_catalog_journals_schema_history: 1 JournalCatalogTablesMigration, 2 JournalCatalogWithoutTenantMigration",
        "Elarion.Mail in elarion_mail_schema_history: 1 MailTablesMigration, 2 MailsWithoutTenantMigration",
        "Elarion.Queues in elarion_queues_schema_history: 1 QueueTablesMigration, 2 QueueExpiryMigration, "
        + "3 QueueUnreadableMigration, 4 QueueKeysMigration, 5 QueueWithoutTenantMigration",
        "Elarion.Queues.Catalog in elarion_catalog_queues_schema_history: 1 QueueCatalogTablesMigration, 2 QueueCatalogExpiryMigration, "
        + "3 QueueCatalogUnreadableMigration, 4 QueueCatalogKeysMigration, 5 QueueCatalogWithoutTenantMigration",
        "Elarion.ResourceGrants in elarion_resource_grants_schema_history: 1 ResourceGrantsTableMigration",
        "Elarion.Search in elarion_search_schema_history: 1 SearchTextFunctionMigration",
        "Elarion.Settings in elarion_settings_schema_history: 1 SettingsTableMigration",
        "Elarion.Tenancy in elarion_tenancy_schema_history: 1 TenantCatalogTablesMigration, 2 StoreNamesMigration",
        "Elarion.WebDav in elarion_webdav_schema_history: 1 DavStoreTablesMigration",
        "Elarion.WebPush in elarion_webpush_schema_history: 1 WebPushTablesMigration",
        "Elarion.WebPush.Keys in elarion_webpush_keys_schema_history: 1 VapidKeyTableMigration",
        "Elarion.Webhooks in elarion_webhooks_schema_history: 1 WebhookTablesMigration, 2 WebhooksWithoutTenantMigration",
        "Elarion.Workflows in elarion_workflows_schema_history: 1 WorkflowTablesMigration, 2 WorkflowsWithoutTenantMigration"
    ];

    [Fact]
    public void Spec0154_FR003_EveryStream_HasItsNameItsHistoryAndItsSteps_InWhicheverPackageItIs() {
        var assemblies = Directory.EnumerateFiles(AppContext.BaseDirectory, "Elarion*.dll")
            .Select(static path => Path.GetFileNameWithoutExtension(path))
            .Where(static name => !name.StartsWith("Elarion.Tests", StringComparison.Ordinal) && !name.EndsWith(".Generators", StringComparison.Ordinal)
                                                                                              && !name.EndsWith(".Tool", StringComparison.Ordinal))
            .Select(static name => Assembly.Load(name))
            .ToArray();

        assemblies.SelectMany(StreamsOf).Select(Describe).Should().BeEquivalentTo(Streams);
    }

    // A store declares its stream in a static field, or, when the host chooses where it lives, in a static method of the store.
    private static IEnumerable<MigrationStream> StreamsOf(Assembly assembly) {
        const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var type in assembly.GetTypes().Where(static type => type.Name.EndsWith("Migrations", StringComparison.Ordinal))) {
            foreach (var field in type.GetFields(Statics).Where(static field => field.FieldType == typeof(MigrationStream))) {
                if (!field.Name.StartsWith('<')) yield return (MigrationStream)field.GetValue(null)!;
            }

            foreach (var method in type.GetMethods(Statics).Where(static method => method.ReturnType == typeof(MigrationStream))) {
                if (method.GetParameters() is [{ ParameterType: var parameter }] && parameter == typeof(MigrationStore))
                    yield return (MigrationStream)method.Invoke(null, [MigrationStore.Every])!;
            }
        }
    }

    private static string Describe(MigrationStream stream) {
        var steps = stream.Scopes
            .SelectMany(static scope => scope.Assembly.GetTypes().Where(type => type.Namespace == scope.Namespace && type.IsAssignableTo(typeof(ICodeMigration))))
            .Select(static type => $"{((ICodeMigration)RuntimeHelpers.GetUninitializedObject(type)).Version} {type.Name}")
            .Order(StringComparer.Ordinal);
        return $"{stream.Name} in {stream.HistoryTableName}: {string.Join(", ", steps)}";
    }
}
