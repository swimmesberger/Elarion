using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.TenantColumns;

namespace Elarion.Webhooks.Migrations;

/// <summary>
/// The migration stream of the outgoing webhooks (ADR-0143): their three tables, with a history of their own,
/// <c>elarion_webhooks_schema_history</c>. An endpoint is a tenant's, so on a store per tenant the tables are in the tenant's store.
/// </summary>
internal static class WebhookMigrations {
    /// <summary>The store, as messages name it.</summary>
    public const string StoreName = "The Elarion store of outgoing webhooks";

    /// <summary>The stream, registered once by <c>AddElarionWebhooks</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Webhooks",
        HistoryTableName = "elarion_webhooks_schema_history",
        Scopes = [new MigrationStreamScope(typeof(WebhookMigrations).Assembly, typeof(WebhookMigrations).Namespace)]
    };
}

/// <summary>Version 1: creates <c>elarion_webhook_endpoints</c>, <c>elarion_webhook_events</c> and <c>elarion_webhook_deliveries</c>.</summary>
/// <remarks>
/// No foreign key names the endpoint: a publish at the same moment as its deletion would fail the transaction of the business (FR-024).
/// </remarks>
internal sealed class WebhookTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the tables of the outgoing webhooks";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, WebhookMigrations.StoreName,
            "an endpoint is found by its event types in an array with a GIN index");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE elarion_webhook_endpoints (
                id uuid NOT NULL,
                tenant_id text,
                url text NOT NULL,
                description text NOT NULL,
                event_types text[] NOT NULL,
                secret text NOT NULL,
                previous_secret text,
                previous_until timestamp with time zone,
                state character varying(16) NOT NULL,
                state_reason character varying(16),
                state_at timestamp with time zone NOT NULL,
                failing_since timestamp with time zone,
                last_failure_at timestamp with time zone,
                failures integer NOT NULL,
                last_success_at timestamp with time zone,
                created_at timestamp with time zone NOT NULL,
                version integer NOT NULL,
                CONSTRAINT pk_elarion_webhook_endpoints PRIMARY KEY (id)
            );
            CREATE INDEX ix_elarion_webhook_endpoints_event_types ON elarion_webhook_endpoints USING gin (event_types);

            CREATE TABLE elarion_webhook_events (
                id uuid NOT NULL,
                tenant_id text,
                type character varying(100) NOT NULL,
                body text NOT NULL,
                trace_id character varying(32),
                created_at timestamp with time zone NOT NULL,
                CONSTRAINT pk_elarion_webhook_events PRIMARY KEY (id)
            );
            CREATE INDEX ix_elarion_webhook_events_created ON elarion_webhook_events (created_at);

            CREATE TABLE elarion_webhook_deliveries (
                id uuid NOT NULL,
                event_id uuid NOT NULL,
                endpoint_id uuid NOT NULL,
                tenant_id text,
                state character varying(16) NOT NULL,
                attempts integer NOT NULL,
                last_attempt_at timestamp with time zone,
                last_status integer,
                last_problem character varying(16),
                last_duration_ms integer,
                delivered_at timestamp with time zone,
                replays integer NOT NULL,
                created_at timestamp with time zone NOT NULL,
                ended_at timestamp with time zone,
                CONSTRAINT pk_elarion_webhook_deliveries PRIMARY KEY (id)
            );
            CREATE UNIQUE INDEX ux_elarion_webhook_deliveries_event ON elarion_webhook_deliveries (event_id, endpoint_id);
            CREATE INDEX ix_elarion_webhook_deliveries_endpoint ON elarion_webhook_deliveries (endpoint_id, id);
            CREATE INDEX ix_elarion_webhook_deliveries_created ON elarion_webhook_deliveries (created_at);
            """, cancellationToken);
    }
}

/// <summary>Version 2: an endpoint, an event and a delivery are in the store of their tenant, so no row names one (ADR-0327).</summary>
internal sealed class WebhooksWithoutTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Drop the tenant of an endpoint, an event and a delivery";

    /// <inheritdoc />
    public async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        foreach (var table in (string[])["elarion_webhook_endpoints", "elarion_webhook_events", "elarion_webhook_deliveries"])
            await TenantColumn.ThrowIfSharedAsync(context, table, cancellationToken).ConfigureAwait(false);
        await context.ExecuteSqlAsync(
            """
            ALTER TABLE elarion_webhook_endpoints DROP COLUMN tenant_id;
            ALTER TABLE elarion_webhook_events DROP COLUMN tenant_id;
            ALTER TABLE elarion_webhook_deliveries DROP COLUMN tenant_id;
            """, cancellationToken).ConfigureAwait(false);
    }
}
