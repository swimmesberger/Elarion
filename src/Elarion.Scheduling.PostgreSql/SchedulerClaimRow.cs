using Elarion.Sql;

namespace Elarion.Scheduling.PostgreSql;

/// <summary>
/// One claimed recurring-job occurrence, a row of <c>elarion_scheduler_claims</c> (ADR-0145): the fence that makes an
/// occurrence execute on exactly one node (ADR-0025). The composite primary key <c>(JobName, OccurrenceUtc)</c>
/// serializes concurrent claimants — the row is inserted with <c>ON CONFLICT DO NOTHING</c>, and the node whose insert
/// affected a row won. Rows are purged after <see cref="SchedulerClaimsOptions.ClaimRetention"/>.
/// </summary>
[SqlRecord("elarion_scheduler_claims")]
internal sealed partial record SchedulerClaimRow {
    /// <summary>The recurring job's descriptor name.</summary>
    [SqlKey]
    public required string JobName { get; init; }

    /// <summary>The claimed occurrence's due instant in UTC.</summary>
    [SqlKey]
    public required DateTimeOffset OccurrenceUtc { get; init; }

    /// <summary>When the claim was made, in UTC.</summary>
    public required DateTimeOffset ClaimedAtUtc { get; init; }
}
