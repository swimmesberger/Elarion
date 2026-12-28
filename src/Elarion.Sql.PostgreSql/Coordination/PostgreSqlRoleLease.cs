using Elarion.Abstractions.Coordination;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Coordination.PostgreSql;

/// <summary>
/// PostgreSQL implementation of <see cref="IRoleLease"/> (ADR-0049), written once against the SQL session (ADR-0145):
/// one conditional-upsert <see cref="RoleLeaseRow"/> per role — acquisition succeeds when this instance already owns
/// the row or the previous hold has expired, so exactly one instance holds the role at a time and failover is bounded
/// by <see cref="RoleLeaseOptions.LeaseDuration"/>. The <see cref="RoleLeaseHeartbeatService"/> renews on
/// <see cref="RoleLeaseOptions.RenewInterval"/>.
/// </summary>
/// <remarks>
/// <see cref="IsHeld"/> answers from a locally cached, monotonically-clocked hold-until instant that
/// undershoots the database expiry by <see cref="RoleLeaseOptions.HeldSafetyMargin"/> — this instance
/// stops acting as the holder <em>before</em> another can legitimately take over, so the only
/// double-holding window is a clock-skew/GC-pause pathology, which lease consumers must tolerate
/// (e.g. actors absorb it through snapshot ETags + the transparent conflict retry, ADR-0047). All
/// comparisons use the passed-in application clock, never the database clock. Each attempt runs on a session of
/// its own (<see cref="SqlDatabaseExtensions.OpenSessionAsync"/>), one autocommitted statement at a time, outside any
/// request's unit of work.
/// </remarks>
internal sealed class PostgreSqlRoleLease(
    IServiceScopeFactory scopeFactory,
    RoleLeaseOptions options,
    TimeProvider timeProvider,
    ILogger<PostgreSqlRoleLease> logger,
    IInstanceAddressProvider? addressProvider = null) : IRoleLease {
    private long _heldUntilTimestamp;
    private volatile string? _currentHolder;
    private volatile string? _currentHolderAddress;

    /// <inheritdoc />
    public string Role => options.RoleName;

    /// <inheritdoc />
    public bool IsHeld => timeProvider.GetTimestamp() < Volatile.Read(ref _heldUntilTimestamp);

    /// <inheritdoc />
    public string? CurrentHolder => _currentHolder;

    /// <inheritdoc />
    public string? CurrentHolderAddress => _currentHolderAddress;

    /// <summary>
    /// One acquisition/renewal attempt. Returns whether this instance holds the role afterwards.
    /// Called by the heartbeat service; exposed for deterministic tests.
    /// </summary>
    internal async ValueTask<bool> TryAcquireOrRenewAsync(CancellationToken cancellationToken) {
        // Captured BEFORE the database round trip, so the cached hold-until is conservative: the
        // local hold always ends no later than (acquisition start + duration - margin).
        var attemptTimestamp = timeProvider.GetTimestamp();
        var now = timeProvider.GetUtcNow();
        var wasHeld = IsHeld;

        // Explicit configuration wins; the provider seam is the auto-detected fallback (ADR-0050).
        // Consulted per renewal (heartbeat cadence), because server addresses may only become known
        // after the host has started listening.
        var advertisedAddress = options.AdvertisedAddress ?? addressProvider?.GetInstanceAddress();
        var role = options.RoleName;
        var owner = options.InstanceId;
        var expiresOnUtc = now + options.LeaseDuration;

        // The catalog, resolved per attempt: on a store per tenant the lease belongs to no tenant (ADR-0160).
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>();
        await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);

        // Renew when we already own the row, take over when the previous hold expired (now = the application
        // clock — the database clock is never consulted). One affected row = held. The target row is referenced
        // through an alias, as ON CONFLICT's DO UPDATE WHERE needs. The address is cast explicitly: it is nullable,
        // and PostgreSQL cannot infer the type of an untyped NULL parameter.
        var acquired = await session.ExecuteAsync(
                $"""
                 INSERT INTO {RoleLeaseRow.Table} AS lease (role, owner, address, expires_on_utc)
                 VALUES ({role}, {owner}, CAST({advertisedAddress} AS character varying), {expiresOnUtc})
                 ON CONFLICT (role) DO UPDATE SET owner = EXCLUDED.owner, address = EXCLUDED.address,
                     expires_on_utc = EXCLUDED.expires_on_utc
                 WHERE lease.owner = EXCLUDED.owner OR lease.expires_on_utc <= {now}
                 """,
                cancellationToken)
            .ConfigureAwait(false) == 1;

        if (acquired) {
            var holdFor = options.LeaseDuration - options.HeldSafetyMargin;
            Volatile.Write(
                ref _heldUntilTimestamp,
                attemptTimestamp + (long)(holdFor.TotalSeconds * timeProvider.TimestampFrequency));
            _currentHolder = owner;
            _currentHolderAddress = advertisedAddress;
            if (!wasHeld)
                logger.LogInformation(
                    "Instance {InstanceId} acquired the role lease '{Role}'.",
                    owner, role);

            return true;
        }

        Volatile.Write(ref _heldUntilTimestamp, 0);
        var holder = await session.FindAsync(RoleLeaseRow.ByKey(role), cancellationToken).ConfigureAwait(false);
        _currentHolder = holder?.Owner;
        _currentHolderAddress = holder?.Address;
        if (wasHeld)
            logger.LogWarning(
                "Instance {InstanceId} lost the role lease '{Role}' to {Holder}.",
                owner, role, _currentHolder);

        return false;
    }

    /// <summary>
    /// Gives the role up (expires our own row) so a shutdown fails over immediately instead of
    /// after <see cref="RoleLeaseOptions.LeaseDuration"/>.
    /// </summary>
    internal async ValueTask ReleaseAsync(CancellationToken cancellationToken) {
        Volatile.Write(ref _heldUntilTimestamp, 0);
        var now = timeProvider.GetUtcNow();
        var role = options.RoleName;
        var owner = options.InstanceId;

        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>();
        await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        await session.ExecuteAsync(
                $"UPDATE {RoleLeaseRow.Table} SET expires_on_utc = {now} WHERE role = {role} AND owner = {owner}",
                cancellationToken)
            .ConfigureAwait(false);
    }
}
