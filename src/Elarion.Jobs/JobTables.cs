using System.Diagnostics.CodeAnalysis;
using Elarion.Sql;

namespace Elarion.Jobs;

/// <summary>
/// The tables of a job store: those of the store jobs normally live in, or those of the application's own store where the
/// host keeps a store per tenant (spec 0070).
/// </summary>
internal sealed class JobTables {
    public static readonly JobTables Default = new(JobRow.Table, SqlStatement.Verbatim("elarion_job_schedules"),
        SqlStatement.Verbatim("elarion_job_once"));

    public static readonly JobTables Own = new(SqlStatement.Verbatim("elarion_catalog_jobs"),
        SqlStatement.Verbatim("elarion_catalog_job_schedules"), SqlStatement.Verbatim("elarion_catalog_job_once"));

    [SuppressMessage("Elarion.Sql", "ELSQL042", Justification = "The generated column list.")]
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(JobRowSqlMapper.Columns.All);

    private JobTables(SqlStatement jobs, SqlStatement schedules, SqlStatement once) {
        Jobs = jobs;
        Schedules = schedules;
        Once = once;
    }

    public SqlStatement Jobs { get; }
    public SqlStatement Schedules { get; }
    public SqlStatement Once { get; }

    /// <summary>Writes the records of new jobs in one statement.</summary>
    public SqlStatement Insert(params IReadOnlyList<JobRow> rows) {
        var values = Values(rows[0]);
        for (var index = 1; index < rows.Count; index++) values += new SqlStatement($", {Values(rows[index])}");

        return new SqlStatement(
            $"""
             INSERT INTO {Jobs} (id, name, job_key, queue, role, command, state, enqueued_on_utc, enqueued_by, tenant_id, parent_id,
                 parent_resource, trace_id, planned_for, schedule_name)
             VALUES {values}
             """);
    }

    private static SqlStatement Values(JobRow row) {
        return new SqlStatement(
            $"""
             ({row.Id}, {row.Name}, {row.JobKey}, {row.Queue}, {row.Role}, {row.Command}, {row.State}, {row.EnqueuedOnUtc},
                 {row.EnqueuedBy}, {row.TenantId}, {row.ParentId}, {row.ParentResource}, {row.TraceId}, {row.PlannedFor},
                 {row.ScheduleName})
             """);
    }
}
