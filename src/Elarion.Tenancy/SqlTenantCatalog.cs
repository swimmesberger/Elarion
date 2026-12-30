using Elarion.Migrations;

namespace Elarion.Sql.Tenancy;

/// <summary>One row of <c>elarion_tenants</c>: a tenant that exists or existed (ADR-0160).</summary>
[SqlRecord("elarion_tenants")]
internal sealed partial record TenantRow {
    [SqlKey]
    public required string TenantId { get; init; }

    public required TenantState State { get; init; }

    public string? Location { get; init; }

    public string? DisplayName { get; init; }

    public string? PlanPosition { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset ChangedAt { get; init; }

    public TenantInfo ToInfo() {
        return new TenantInfo {
            TenantId = TenantId,
            State = State,
            Location = Location,
            DisplayName = DisplayName,
            Position = MigrationPosition.Parse(PlanPosition),
            CreatedAt = CreatedAt,
            ChangedAt = ChangedAt
        };
    }
}

/// <summary>
/// The tenant catalog on the <see cref="ISqlOwnStoreDatabase"/> (ADR-0160): every call on a one-shot session of its own.
/// The reads of <see cref="ITenantCatalog"/>, and the writes <see cref="TenantStores"/> makes.
/// </summary>
internal sealed class SqlTenantCatalog(ISqlOwnStoreDatabase catalog, TimeProvider timeProvider) : ITenantCatalog {

    /// <inheritdoc />
    public async Task<TenantInfo?> FindAsync(string tenantId, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var session = await catalog.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var row = await session.FindAsync(TenantRow.ByKey(tenantId), cancellationToken).ConfigureAwait(false);
        return row?.ToInfo();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TenantInfo>> ListAsync(TenantState? state = null,
        CancellationToken cancellationToken = default) {
        await using var session = await catalog.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var rows = state is { } wanted
            ? await session.QueryAsync<TenantRow>(
                    $"{TenantRow.Select} WHERE state = {wanted.ToString()} ORDER BY tenant_id", cancellationToken)
                .ConfigureAwait(false)
            : await session.QueryAsync<TenantRow>($"{TenantRow.Select} ORDER BY tenant_id", cancellationToken)
                .ConfigureAwait(false);
        return [.. rows.Select(row => row.ToInfo())];
    }

    /// <inheritdoc />
    public async Task AddLoginAsync(string loginId, string tenantId, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(loginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var session = await catalog.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var tenant = await session.FindAsync(TenantRow.ByKey(tenantId), cancellationToken).ConfigureAwait(false);
        if (tenant is null || tenant.State == TenantState.Erased)
            throw new InvalidOperationException(
                $"Tenant '{tenantId}' is {(tenant is null ? "unknown to the catalog" : "erased")}; no login can enter it.");

        await session.ExecuteAsync(
                $"""
                 INSERT INTO elarion_tenant_logins (login_id, tenant_id) VALUES ({loginId}, {tenantId})
                 ON CONFLICT (login_id, tenant_id) DO NOTHING
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> RemoveLoginAsync(string loginId, string tenantId,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(loginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var session = await catalog.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var removed = await session.ExecuteAsync(
                $"DELETE FROM elarion_tenant_logins WHERE login_id = {loginId} AND tenant_id = {tenantId}", cancellationToken)
            .ConfigureAwait(false);
        return removed > 0;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetTenantsOfLoginAsync(string loginId,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(loginId);
        await using var session = await catalog.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await session.QueryAsync<TenantRow>(
                $"""
                 {TenantRow.Select} WHERE state <> {nameof(TenantState.Erased)}
                 AND tenant_id IN (SELECT tenant_id FROM elarion_tenant_logins WHERE login_id = {loginId})
                 ORDER BY tenant_id
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return [.. rows.Select(row => row.TenantId)];
    }

    /// <summary>
    /// Records a new tenant as provisioning at <paramref name="location"/>, unless the catalog has it already, and
    /// returns the tenant's row as it now is.
    /// </summary>
    public async Task<TenantRow> AddProvisioningAsync(string tenantId, string? location, string? displayName,
        CancellationToken cancellationToken) {
        var now = timeProvider.GetUtcNow();
        await using var session = await catalog.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        await session.ExecuteAsync(
                $"""
                 INSERT INTO elarion_tenants (tenant_id, state, location, display_name, plan_position, created_at, changed_at)
                 VALUES ({tenantId}, {nameof(TenantState.Provisioning)}, {location}, {displayName}, {(string?)null}, {now}, {now})
                 ON CONFLICT (tenant_id) DO NOTHING
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return (await session.FindAsync(TenantRow.ByKey(tenantId), cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>The tenant's row; throws when the catalog has none.</summary>
    public async Task<TenantRow> GetAsync(string tenantId, CancellationToken cancellationToken) {
        await using var session = await catalog.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        return await session.FindAsync(TenantRow.ByKey(tenantId), cancellationToken).ConfigureAwait(false)
               ?? throw new InvalidOperationException($"The tenant catalog knows no tenant '{tenantId}'.");
    }

    /// <summary>Every row, for the directory each node keeps.</summary>
    public async Task<List<TenantRow>> ReadAllAsync(CancellationToken cancellationToken) {
        await using var session = await catalog.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        return await session.QueryAsync<TenantRow>($"{TenantRow.Select}", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves the tenant to <paramref name="state"/> when it is in one of <paramref name="from"/>, and returns its row as
    /// it now is; throws when it was in another state.
    /// </summary>
    public async Task<TenantRow> ChangeStateAsync(string tenantId, TenantState state, TenantState[] from,
        CancellationToken cancellationToken) {
        var now = timeProvider.GetUtcNow();
        await using var transaction = await catalog.BeginTransactionAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var row = await transaction.FindAsync(TenantRow.ByKey(tenantId), cancellationToken).ConfigureAwait(false)
                  ?? throw new InvalidOperationException($"The tenant catalog knows no tenant '{tenantId}'.");
        if (row.State == state) return row;
        if (!from.Contains(row.State))
            throw new InvalidOperationException(
                $"Tenant '{tenantId}' is {row.State.ToString().ToLowerInvariant()}; it cannot become " +
                $"{state.ToString().ToLowerInvariant()} from there.");

        await transaction.ExecuteAsync(
                $"UPDATE elarion_tenants SET state = {state.ToString()}, changed_at = {now} WHERE tenant_id = {tenantId}",
                cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return row with { State = state, ChangedAt = now };
    }

    /// <summary>
    /// Records that the tenant's store stands at least at <paramref name="position"/>, never lowering what a newer node
    /// recorded, and returns the row as it now is.
    /// </summary>
    public async Task<TenantRow> RecordPositionAsync(string tenantId, MigrationPosition position,
        CancellationToken cancellationToken) {
        await using var transaction = await catalog.BeginTransactionAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var row = await transaction.FindAsync(TenantRow.ByKey(tenantId), cancellationToken).ConfigureAwait(false)
                  ?? throw new InvalidOperationException($"The tenant catalog knows no tenant '{tenantId}'.");
        var merged = MigrationPosition.Parse(row.PlanPosition).Merge(position).ToString();
        await transaction.ExecuteAsync(
                $"UPDATE elarion_tenants SET plan_position = {merged} WHERE tenant_id = {tenantId}", cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return row with { PlanPosition = merged };
    }

    /// <summary>
    /// Removes what the catalog holds about an erased tenant beyond its id, state and dates: its location, its name and
    /// the logins that may enter it.
    /// </summary>
    public async Task<TenantRow> ForgetAsync(string tenantId, CancellationToken cancellationToken) {
        await using var transaction = await catalog.BeginTransactionAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await transaction.ExecuteAsync($"DELETE FROM elarion_tenant_logins WHERE tenant_id = {tenantId}", cancellationToken)
            .ConfigureAwait(false);
        await transaction.ExecuteAsync($"DELETE FROM elarion_store_names WHERE tenant_id = {tenantId}", cancellationToken)
            .ConfigureAwait(false);
        await transaction.ExecuteAsync(
                $"""
                 UPDATE elarion_tenants SET location = {(string?)null}, display_name = {(string?)null}
                 WHERE tenant_id = {tenantId}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        var row = await transaction.FindAsync(TenantRow.ByKey(tenantId), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return row!;
    }
}
