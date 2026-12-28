using Elarion.Sql;

namespace Elarion.Coordination.PostgreSql;

/// <summary>
/// One role's lease, a row of <c>elarion_role_leases</c>, the table the package's migration stream creates
/// (ADR-0049, ADR-0145): who holds the role, where the holder can be reached, and until when the hold lasts. Written
/// by <see cref="PostgreSqlRoleLease"/> only.
/// </summary>
[SqlRecord("elarion_role_leases")]
internal sealed partial record RoleLeaseRow {
    /// <summary>The role name (<see cref="RoleLeaseOptions.RoleName"/>), at most 128 characters.</summary>
    [SqlKey]
    public required string Role { get; init; }

    /// <summary>The holding instance's <see cref="RoleLeaseOptions.InstanceId"/>.</summary>
    public required string Owner { get; init; }

    /// <summary>The holder's advertised address (ADR-0050); <see langword="null"/> when it advertises none.</summary>
    public string? Address { get; init; }

    /// <summary>When the hold expires, on the application clock of the instance that wrote it.</summary>
    public required DateTimeOffset ExpiresOnUtc { get; init; }
}
