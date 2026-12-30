using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Agents.Independent.Migrations;

/// <summary>
/// The migration stream of the independent agents (ADR-0328), apart from the one of the sessions: a host that only has agents
/// for the signed-in user gets none of these tables.
/// </summary>
internal static class AgentTaskMigrations {
    /// <summary>What a refusal calls the store.</summary>
    public const string StoreName = "The Elarion independent agents";

    /// <summary>The stream.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Agents.Tasks",
        HistoryTableName = "elarion_agent_tasks_schema_history",
        Scopes = [new MigrationStreamScope(typeof(AgentTaskMigrations).Assembly, typeof(AgentTaskMigrations).Namespace)]
    };
}

/// <summary>Version 1: the agents with their purpose, their tasks, and the operations each task called.</summary>
internal sealed class AgentTaskTablesMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the tables of the independent agents";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, AgentTaskMigrations.StoreName);
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE elarion_independent_agents (
                service_account_id uuid NOT NULL,
                is_on boolean NOT NULL,
                responsible_user_id text,
                on_since timestamp with time zone,
                instructions text NOT NULL,
                muted_occasions text[] NOT NULL,
                cron text,
                time_zone text,
                next_at timestamp with time zone,
                times_turned_off bigint NOT NULL,
                version bigint NOT NULL,
                CONSTRAINT pk_elarion_independent_agents PRIMARY KEY (service_account_id)
            );
            CREATE TABLE elarion_agent_tasks (
                id uuid NOT NULL,
                service_account_id uuid NOT NULL,
                woken_by text NOT NULL,
                ran_by text,
                task_key character varying(200),
                texts jsonb NOT NULL,
                texts_left_out integer NOT NULL,
                follows_from uuid,
                chain uuid[] NOT NULL,
                times_turned_off bigint NOT NULL,
                state text NOT NULL,
                attempt integer NOT NULL,
                stop_asked boolean NOT NULL,
                waits_for text,
                waits_until timestamp with time zone,
                given_at timestamp with time zone NOT NULL,
                started_at timestamp with time zone,
                ended_at timestamp with time zone,
                session_id text,
                report text,
                error_code text,
                error_message text,
                model text,
                input_tokens bigint NOT NULL,
                output_tokens bigint NOT NULL,
                ran_ms bigint NOT NULL,
                instructions text,
                CONSTRAINT pk_elarion_agent_tasks PRIMARY KEY (id)
            );
            CREATE UNIQUE INDEX ux_elarion_agent_tasks_waiting
                ON elarion_agent_tasks (service_account_id, woken_by, task_key) NULLS NOT DISTINCT
                WHERE state = 'waiting' AND woken_by <> 'person';
            CREATE INDEX ix_elarion_agent_tasks_open
                ON elarion_agent_tasks (service_account_id, task_key) WHERE ended_at IS NULL;
            CREATE INDEX ix_elarion_agent_tasks_started ON elarion_agent_tasks (service_account_id, started_at);
            CREATE INDEX ix_elarion_agent_tasks_ended ON elarion_agent_tasks (ended_at);
            CREATE INDEX ix_elarion_agent_tasks_given ON elarion_agent_tasks (service_account_id, given_at);
            CREATE TABLE elarion_agent_task_steps (
                task_id uuid NOT NULL,
                attempt integer NOT NULL,
                number integer NOT NULL,
                operation text NOT NULL,
                kind text NOT NULL,
                started_at timestamp with time zone NOT NULL,
                ended_at timestamp with time zone,
                error_code text,
                refused boolean NOT NULL,
                CONSTRAINT pk_elarion_agent_task_steps PRIMARY KEY (task_id, attempt, number),
                CONSTRAINT fk_elarion_agent_task_steps_task FOREIGN KEY (task_id)
                    REFERENCES elarion_agent_tasks (id) ON DELETE CASCADE
            );
            """,
            cancellationToken);
    }
}
