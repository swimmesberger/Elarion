using System.Text.Json.Serialization;
using Elarion.Migrations;

namespace Elarion.Sql.Tenancy;

/// <summary>Where a tenant is in its life, as the tenant catalog records it (ADR-0160).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TenantState>))]
public enum TenantState {
    /// <summary>
    /// The tenant's row exists and its store is being made: created, migrated, given its required data. Not served.
    /// Provisioning it again resumes where it stopped.
    /// </summary>
    Provisioning,

    /// <summary>The tenant's store is ready and served.</summary>
    Active,

    /// <summary>The tenant's store exists and is kept, but not served; activating the tenant serves it again.</summary>
    Suspended,

    /// <summary>
    /// The tenant's store is dropped or deleted. The row stays, without personal data, so that the catalog can still
    /// answer that the tenant existed; its id is never given out again.
    /// </summary>
    Erased
}

/// <summary>One tenant as the tenant catalog records it (ADR-0160).</summary>
public sealed record TenantInfo {
    /// <summary>The tenant's id: lowercase letters, digits, <c>-</c> and <c>_</c>, at most 40 characters.</summary>
    public required string TenantId { get; init; }

    /// <summary>Where the tenant is in its life.</summary>
    public required TenantState State { get; init; }

    /// <summary>
    /// Where the tenant's store is, as the provider names it (a database name on PostgreSQL, on SQLite the name of the file in the directory);
    /// <see langword="null"/> after erasure.
    /// </summary>
    public string? Location { get; init; }

    /// <summary>A name for people, given at provisioning; removed at erasure.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Where the tenant's store stands in the migration plan, as recorded after the plan last ran on it.</summary>
    public MigrationPosition Position { get; init; } = MigrationPosition.Empty;

    /// <summary>When the tenant was first provisioned.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the tenant's state last changed.</summary>
    public DateTimeOffset ChangedAt { get; init; }
}

/// <summary>Why a tenant's store was refused (ADR-0160).</summary>
public enum TenantStoreRefusal {
    /// <summary>No tenant is in scope: a tenant store has nowhere to run.</summary>
    NoTenant,

    /// <summary>The scope works in the application's own store, and the SQL session is a tenant's.</summary>
    OwnStore,

    /// <summary>The catalog knows no such tenant.</summary>
    UnknownTenant,

    /// <summary>The tenant is not active: it is provisioning, suspended or erased.</summary>
    NotActive,

    /// <summary>The tenant's store is behind the migration plan this node runs.</summary>
    Behind
}

/// <summary>
/// The scope's SQL session cannot open a tenant's store (ADR-0160): there is no tenant in scope, the tenant is unknown or
/// not active, or its store is behind the plan. A fault, like <c>TenantScopeViolationException</c>: the isolation holds
/// by refusing, and an application that wants to tell a person that their tenant is suspended reads the catalog first.
/// </summary>
public sealed class TenantStoreUnavailableException : InvalidOperationException {
    /// <summary>Creates the exception.</summary>
    /// <param name="tenantId">The tenant in scope, if any.</param>
    /// <param name="reason">Why the store was refused.</param>
    /// <param name="message">The message.</param>
    public TenantStoreUnavailableException(string? tenantId, TenantStoreRefusal reason, string message) : base(message) {
        TenantId = tenantId;
        Reason = reason;
    }

    /// <summary>The tenant in scope; <see langword="null"/> when there was none.</summary>
    public string? TenantId { get; }

    /// <summary>Why the store was refused.</summary>
    public TenantStoreRefusal Reason { get; }
}
