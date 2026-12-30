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
/// double-holding window is a clock-skew/GC-pause pathology, which lease consumers must tolerate. All
/// comparisons use the passed-in application clock, never the database clock. Each attempt runs on a session of
/// its own (<see cref="SqlDatabaseExtensions.OpenSessionAsync"/>), one autocommitted statement at a time, outside any
/// request's unit of work. <see cref="HoldEnded"/> has a timer for the same instant, so it fires without an attempt that
/// ends: also while the database does not answer.
/// </remarks>
internal sealed class PostgreSqlRoleLease(
    IServiceScopeFactory scopeFactory,
    RoleLeaseOptions options,
    TimeProvider timeProvider,
    ILogger<PostgreSqlRoleLease> logger) : IRoleLease {
    private volatile Hold? _hold;
    private volatile string? _currentHolder;

    /// <inheritdoc />
    public string Role => options.RoleName;

    /// <inheritdoc />
    public bool IsHeld => _hold is { Lasts: true };

    /// <inheritdoc />
    public CancellationToken HoldEnded => _hold is { Lasts: true } hold ? hold.Ended : new CancellationToken(canceled: true);

    /// <inheritdoc />
    public string? CurrentHolder => _currentHolder;

    /// <summary>
    /// One acquisition/renewal attempt. Returns whether this instance holds the role afterwards.
    /// Called by the heartbeat service; exposed for deterministic tests.
    /// </summary>
    internal async ValueTask<bool> TryAcquireOrRenewAsync(CancellationToken cancellationToken) {
        // Captured BEFORE the database round trip, so the cached hold-until is conservative: the
        // local hold always ends no later than (acquisition start + duration - margin).
        var attemptTimestamp = timeProvider.GetTimestamp();
        var now = timeProvider.GetUtcNow();

        var role = options.RoleName;
        var owner = options.InstanceId;
        var expiresOnUtc = now + options.LeaseDuration;

        // The catalog, resolved per attempt: on a store per tenant the lease belongs to no tenant (ADR-0160).
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ISqlOwnStoreDatabase>();
        await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);

        // Renew when we already own the row, take over when the previous hold expired (now = the application
        // clock — the database clock is never consulted). One affected row = held. The target row is referenced
        // through an alias, as ON CONFLICT's DO UPDATE WHERE needs.
        var acquired = await session.ExecuteAsync(
                $"""
                 INSERT INTO {RoleLeaseRow.Table} AS lease (role, owner, expires_on_utc)
                 VALUES ({role}, {owner}, {expiresOnUtc})
                 ON CONFLICT (role) DO UPDATE SET owner = EXCLUDED.owner, expires_on_utc = EXCLUDED.expires_on_utc
                 WHERE lease.owner = EXCLUDED.owner OR lease.expires_on_utc <= {now}
                 """,
                cancellationToken)
            .ConfigureAwait(false) == 1;

        if (acquired) {
            _currentHolder = owner;
            var holdFor = options.LeaseDuration - options.HeldSafetyMargin;
            var until = attemptTimestamp + (long)(holdFor.TotalSeconds * timeProvider.TimestampFrequency);
            if (_hold is { } hold && hold.TryExtend(until)) return true;

            // The first hold, or the one before ended while nobody renewed it. Who worked under that one has stopped, so
            // what begins now has a token of its own.
            await EndHoldAsync().ConfigureAwait(false);
            var next = new Hold(until, timeProvider);
            // The answer of the database can take longer than the hold it gives. The next attempt renews it.
            if (!next.Lasts) return false;

            _hold = next;
            logger.LogInformation(
                "Instance {InstanceId} acquired the role lease '{Role}'.",
                owner, role);
            return true;
        }

        var wasHeld = IsHeld;
        await EndHoldAsync().ConfigureAwait(false);
        var holder = await session.FindAsync(RoleLeaseRow.ByKey(role), cancellationToken).ConfigureAwait(false);
        _currentHolder = holder?.Owner;
        if (wasHeld)
            logger.LogWarning(
                "Instance {InstanceId} lost the role lease '{Role}' to {Holder}.",
                owner, role, _currentHolder);

        return false;
    }

    /// <summary>
    /// Gives the role up (expires our own row), so after a shutdown the next instance that tries has it, within one
    /// <see cref="RoleLeaseOptions.RenewInterval"/>, and does not wait for the end of the lease. What listens to
    /// <see cref="HoldEnded"/> is told before the row is free.
    /// </summary>
    internal async ValueTask ReleaseAsync(CancellationToken cancellationToken) {
        await EndHoldAsync().ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var role = options.RoleName;
        var owner = options.InstanceId;

        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ISqlOwnStoreDatabase>();
        await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        await session.ExecuteAsync(
                $"UPDATE {RoleLeaseRow.Table} SET expires_on_utc = {now} WHERE role = {role} AND owner = {owner}",
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask EndHoldAsync() {
        if (Interlocked.Exchange(ref _hold, null) is not { } hold) return;

        try {
            await hold.EndAsync().ConfigureAwait(false);
        }
        catch (Exception ex) {
            // A callback of the application. It must keep neither the row from being freed nor the next hold from beginning.
            logger.LogError(ex, "What listened to the end of the role lease '{Role}' failed.", options.RoleName);
        }
    }

    /// <summary>The time from taking the role to losing it, however often it is renewed, with the token that ends with it.</summary>
    private sealed class Hold {
        private readonly TimeProvider _time;
        // Not disposed: workers keep its token, and its timer is gone when it is cancelled.
        private readonly CancellationTokenSource _ended;
        private long _until;

        public Hold(long until, TimeProvider time) {
            _time = time;
            _until = until;
            _ended = new CancellationTokenSource(Left(until), time);
        }

        public CancellationToken Ended => _ended.Token;

        /// <summary>The clock decides, because the timer comes late in a process that hung.</summary>
        public bool Lasts => !_ended.IsCancellationRequested && _time.GetTimestamp() < Volatile.Read(ref _until);

        /// <summary>Makes the hold longer; <see langword="false"/> when it has ended already.</summary>
        public bool TryExtend(long until) {
            if (!Lasts) return false;

            _ended.CancelAfter(Left(until));
            Volatile.Write(ref _until, until);
            // The timer may have fired in between.
            return Lasts;
        }

        public Task EndAsync() {
            return _ended.CancelAsync();
        }

        private TimeSpan Left(long until) {
            var left = _time.GetElapsedTime(_time.GetTimestamp(), until);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }
}
