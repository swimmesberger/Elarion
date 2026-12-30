using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.TenantColumns;

namespace Elarion.Mail.Migrations;

/// <summary>
/// The migration stream of the mails (ADR-0143): their two tables, with a history of their own, <c>elarion_mail_schema_history</c>. A
/// mail is a tenant's, so on a store per tenant the tables are in the tenant's store.
/// </summary>
internal static class MailMigrations {
    /// <summary>The store, as messages name it.</summary>
    public const string StoreName = "The Elarion mail store";

    /// <summary>The stream, registered once by <c>AddElarionMail</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Mail",
        HistoryTableName = "elarion_mail_schema_history",
        Scopes = [new MigrationStreamScope(typeof(MailMigrations).Assembly, typeof(MailMigrations).Namespace)]
    };
}

/// <summary>Version 1: creates <c>elarion_mails</c> and <c>elarion_mail_attachments</c>.</summary>
internal sealed class MailTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the tables of the mails";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        // Most applications have no tenant, and a unique index takes nulls for different values. The condition on the state is what
        // frees the key of a mail that did not arrive. The service's id is not unique here: an id that a service gives twice must not keep a
        // mail it took from ending, for the mail would be sent again.
        const string indexes =
            """
            CREATE UNIQUE INDEX ux_elarion_mails_once_key ON elarion_mails (coalesce(tenant_id, ''), once_key)
                WHERE once_key IS NOT NULL AND state NOT IN ('Failed', 'Expired', 'Bounced', 'Cancelled');
            CREATE UNIQUE INDEX ux_elarion_mails_again_of ON elarion_mails (again_of) WHERE again_of IS NOT NULL;
            CREATE INDEX ix_elarion_mails_service_mail ON elarion_mails (service_mail_id, service, service_account)
                WHERE service_mail_id IS NOT NULL;
            CREATE INDEX ix_elarion_mails_state ON elarion_mails (state, id);
            CREATE INDEX ix_elarion_mails_recipient ON elarion_mails (lower(recipient), id);
            CREATE INDEX ix_elarion_mails_expires ON elarion_mails (expires_at) WHERE state = 'Waiting';
            CREATE INDEX ix_elarion_mails_in_doubt ON elarion_mails (in_doubt_since) WHERE in_doubt_since IS NOT NULL;
            CREATE INDEX ix_elarion_mails_created ON elarion_mails (created_at);
            """;
        var tables = StoreDatabase.PostgreSqlOrSqlite(context.Connection, MailMigrations.StoreName) switch {
            StoreProvider.PostgreSql =>
                """
                CREATE TABLE elarion_mails (
                    id uuid NOT NULL,
                    tenant_id text,
                    state character varying(16) NOT NULL,
                    recipient character varying(254) NOT NULL,
                    sender character varying(320),
                    reply_to character varying(254),
                    subject character varying(512),
                    text text,
                    html text,
                    protected_content text,
                    confidential boolean NOT NULL,
                    unsubscribe text,
                    once_key character varying(200),
                    again_of uuid,
                    service character varying(16),
                    service_address text,
                    service_account text,
                    service_mail_id text,
                    in_doubt_since timestamp with time zone,
                    failure_code text,
                    failure_message text,
                    follow_ended_at timestamp with time zone,
                    follow_problem text,
                    complained_at timestamp with time zone,
                    trace_id character varying(32),
                    created_at timestamp with time zone NOT NULL,
                    expires_at timestamp with time zone NOT NULL,
                    accepted_at timestamp with time zone,
                    ended_at timestamp with time zone,
                    CONSTRAINT pk_elarion_mails PRIMARY KEY (id)
                );
                CREATE TABLE elarion_mail_attachments (
                    mail_id uuid NOT NULL,
                    position integer NOT NULL,
                    file_name character varying(255) NOT NULL,
                    content_type character varying(255) NOT NULL,
                    content_id character varying(255),
                    size integer NOT NULL,
                    sha256 character(64) NOT NULL,
                    content bytea,
                    CONSTRAINT pk_elarion_mail_attachments PRIMARY KEY (mail_id, position),
                    CONSTRAINT fk_elarion_mail_attachments_mail FOREIGN KEY (mail_id) REFERENCES elarion_mails (id) ON DELETE CASCADE
                );
                -- Most files are compressed already.
                ALTER TABLE elarion_mail_attachments ALTER COLUMN content SET STORAGE EXTERNAL;
                """,
            _ =>
                """
                CREATE TABLE elarion_mails (
                    id TEXT NOT NULL CONSTRAINT pk_elarion_mails PRIMARY KEY,
                    tenant_id TEXT NULL,
                    state TEXT NOT NULL,
                    recipient TEXT NOT NULL,
                    sender TEXT NULL,
                    reply_to TEXT NULL,
                    subject TEXT NULL,
                    text TEXT NULL,
                    html TEXT NULL,
                    protected_content TEXT NULL,
                    confidential INTEGER NOT NULL,
                    unsubscribe TEXT NULL,
                    once_key TEXT NULL,
                    again_of TEXT NULL,
                    service TEXT NULL,
                    service_address TEXT NULL,
                    service_account TEXT NULL,
                    service_mail_id TEXT NULL,
                    in_doubt_since TEXT NULL,
                    failure_code TEXT NULL,
                    failure_message TEXT NULL,
                    follow_ended_at TEXT NULL,
                    follow_problem TEXT NULL,
                    complained_at TEXT NULL,
                    trace_id TEXT NULL,
                    created_at TEXT NOT NULL,
                    expires_at TEXT NOT NULL,
                    accepted_at TEXT NULL,
                    ended_at TEXT NULL
                );
                CREATE TABLE elarion_mail_attachments (
                    mail_id TEXT NOT NULL,
                    position INTEGER NOT NULL,
                    file_name TEXT NOT NULL,
                    content_type TEXT NOT NULL,
                    content_id TEXT NULL,
                    size INTEGER NOT NULL,
                    sha256 TEXT NOT NULL,
                    content BLOB NULL,
                    CONSTRAINT pk_elarion_mail_attachments PRIMARY KEY (mail_id, position),
                    CONSTRAINT fk_elarion_mail_attachments_mail FOREIGN KEY (mail_id) REFERENCES elarion_mails (id) ON DELETE CASCADE
                );
                """
        };
        return context.ExecuteSqlAsync(tables + "\n" + indexes, cancellationToken);
    }
}

/// <summary>Version 2: a mail is in the store of its tenant, so its row names none (ADR-0327).</summary>
internal sealed class MailsWithoutTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Drop the tenant of a mail";

    /// <inheritdoc />
    public async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        await TenantColumn.ThrowIfSharedAsync(context, "elarion_mails", cancellationToken).ConfigureAwait(false);
        // The index first: SQLite drops no column that an index has.
        await context.ExecuteSqlAsync(
            """
            DROP INDEX ux_elarion_mails_once_key;
            ALTER TABLE elarion_mails DROP COLUMN tenant_id;
            CREATE UNIQUE INDEX ux_elarion_mails_once_key ON elarion_mails (once_key)
                WHERE once_key IS NOT NULL AND state NOT IN ('Failed', 'Expired', 'Bounced', 'Cancelled');
            """, cancellationToken).ConfigureAwait(false);
    }
}
