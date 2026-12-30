using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.TenantColumns;

namespace Elarion.Agents.PostgreSql.Migrations;

/// <summary>
/// The agent session store's migration stream (ADR-0143, ADR-0207): the steps that create and change its tables, with
/// a version sequence and a history of their own, <c>elarion_agents_schema_history</c>.
/// </summary>
internal static class AgentMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlAgentSessions</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Agents",
        HistoryTableName = "elarion_agents_schema_history",
        Scopes = [new MigrationStreamScope(typeof(AgentMigrations).Assembly, typeof(AgentMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the agents stream: creates <c>elarion_agent_sessions</c>, with the index a user's session list reads,
/// and <c>elarion_agent_session_files</c>, whose rows go with their session.
/// </summary>
internal sealed class AgentSessionTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the agent session tables";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion agent session store");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_agent_sessions (
                id character varying(64) NOT NULL,
                owner_id character varying(256) NOT NULL,
                tenant_id character varying(256),
                agent character varying(128) NOT NULL,
                title text,
                created_at timestamp with time zone NOT NULL,
                CONSTRAINT pk_elarion_agent_sessions PRIMARY KEY (id)
            );
            CREATE INDEX IF NOT EXISTS ix_elarion_agent_sessions_owner
                ON elarion_agent_sessions (owner_id, tenant_id, created_at);
            CREATE TABLE IF NOT EXISTS elarion_agent_session_files (
                session_id character varying(64) NOT NULL,
                path text NOT NULL,
                parent text NOT NULL,
                is_directory boolean NOT NULL,
                content text,
                length bigint NOT NULL,
                modified_at timestamp with time zone NOT NULL,
                CONSTRAINT pk_elarion_agent_session_files PRIMARY KEY (session_id, path),
                CONSTRAINT fk_elarion_agent_session_files_session FOREIGN KEY (session_id)
                    REFERENCES elarion_agent_sessions (id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS ix_elarion_agent_session_files_parent
                ON elarion_agent_session_files (session_id, parent);
            """,
            cancellationToken);
    }
}

/// <summary>
/// Version 2 of the agents stream (ADR-0212): a session's access mode, <c>readOnly</c> for the sessions that exist,
/// the least power.
/// </summary>
internal sealed class AgentSessionAccessModeMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "2";

    /// <inheritdoc />
    public string Description => "Add the agent session access mode";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion agent session store");
        return context.ExecuteSqlAsync(
            """
            ALTER TABLE elarion_agent_sessions
                ADD COLUMN IF NOT EXISTS access_mode character varying(32) NOT NULL DEFAULT 'readOnly';
            """,
            cancellationToken);
    }
}

/// <summary>Version 3 of the agents stream: a session is in the store of its tenant, so its row names none (ADR-0327).</summary>
internal sealed class AgentSessionWithoutTenantMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "3";

    /// <inheritdoc />
    public string Description => "Drop the tenant of an agent session";

    /// <inheritdoc />
    public async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        await TenantColumn.ThrowIfSharedAsync(context, "elarion_agent_sessions", cancellationToken).ConfigureAwait(false);
        await context.ExecuteSqlAsync(
            """
            ALTER TABLE elarion_agent_sessions DROP COLUMN tenant_id;
            CREATE INDEX ix_elarion_agent_sessions_owner ON elarion_agent_sessions (owner_id, created_at);
            """, cancellationToken).ConfigureAwait(false);
    }
}
