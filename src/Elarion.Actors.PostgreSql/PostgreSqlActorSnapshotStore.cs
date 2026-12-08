using System.Globalization;
using System.Security.Cryptography;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Actors.PostgreSql;

/// <summary>
/// PostgreSQL implementation of <see cref="IActorSnapshotStore"/>, written once against the SQL session (ADR-0145): an
/// <see cref="ActorSnapshotRow"/> per activation identity in <c>elarion_actor_snapshots</c>.
/// </summary>
/// <remarks>
/// A singleton that opens a session of its own per operation on the tenant catalog
/// (<see cref="SqlCatalogDatabaseExtensions.OpenSessionAsync"/>): actor turns run outside any handler scope, so a
/// snapshot write is its own commit and never joins a request's unit of work, and an actor has no tenant, so under a
/// store per tenant its snapshot is the application's and lives in the catalog (ADR-0166). On a host with one database
/// the catalog is that database. Every write is one statement: create is an <c>INSERT … ON CONFLICT DO NOTHING</c> (zero rows = someone
/// else created the snapshot), replace and clear are an <c>UPDATE</c> and a <c>DELETE</c> guarded by the version
/// column, so a stale activation always surfaces as <see cref="ActorSnapshotConcurrencyException"/> instead of a
/// silent lost write. The ETag is the version rendered as invariant text; create mints a lineage-unique random
/// starting version (never <c>1</c>) so a clear + re-create can never resurrect a previously observed version — the
/// seam's lineage-uniqueness requirement. Requires PostgreSQL (the <c>ON CONFLICT</c> create shape and the
/// <c>jsonb</c> payload column).
/// </remarks>
internal sealed class PostgreSqlActorSnapshotStore(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider) : IActorSnapshotStore {
    /// <inheritdoc />
    public async ValueTask<ActorSnapshot?> ReadAsync(ActorSnapshotKey key,
        CancellationToken cancellationToken = default) {
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await OpenSessionAsync(scope, cancellationToken).ConfigureAwait(false);
        var row = await session.FindAsync(ActorSnapshotRow.ByKey(key.ActorName, key.Key), cancellationToken)
            .ConfigureAwait(false);
        return row is null
            ? null
            : new ActorSnapshot { Payload = row.State, ETag = FormatVersion(row.Version) };
    }

    /// <inheritdoc />
    public async ValueTask<string> WriteAsync(
        ActorSnapshotKey key,
        string payload,
        string? expectedETag,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(payload);
        var actorName = key.ActorName;
        var actorKey = key.Key;
        var now = timeProvider.GetUtcNow();
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await OpenSessionAsync(scope, cancellationToken).ConfigureAwait(false);

        if (expectedETag is null) {
            var version = MintLineageVersion();
            // The payload is cast explicitly: an untyped text parameter has no implicit conversion to the jsonb
            // column. ON CONFLICT DO NOTHING keeps a lost create race from raising a unique violation; zero rows is
            // the concurrency signal.
            var inserted = await session.ExecuteAsync(
                    $"""
                     INSERT INTO {ActorSnapshotRow.Table} (actor_name, actor_key, state, updated_on_utc, version)
                     VALUES ({actorName}, {actorKey}, CAST({payload} AS jsonb), {now}, {version})
                     ON CONFLICT (actor_name, actor_key) DO NOTHING
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            if (inserted == 0) throw new ActorSnapshotConcurrencyException(key, null);

            return FormatVersion(version);
        }

        var expectedVersion = ParseVersion(expectedETag);
        var newVersion = expectedVersion + 1;
        var updated = await session.ExecuteAsync(
                $"""
                 UPDATE {ActorSnapshotRow.Table}
                 SET state = CAST({payload} AS jsonb), updated_on_utc = {now}, version = {newVersion}
                 WHERE actor_name = {actorName} AND actor_key = {actorKey} AND version = {expectedVersion}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (updated == 0) throw new ActorSnapshotConcurrencyException(key, expectedETag);

        return FormatVersion(newVersion);
    }

    /// <inheritdoc />
    public async ValueTask ClearAsync(ActorSnapshotKey key, string expectedETag,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(expectedETag);
        var expectedVersion = ParseVersion(expectedETag);
        var actorName = key.ActorName;
        var actorKey = key.Key;
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await OpenSessionAsync(scope, cancellationToken).ConfigureAwait(false);
        var deleted = await session.ExecuteAsync(
                $"""
                 DELETE FROM {ActorSnapshotRow.Table}
                 WHERE actor_name = {actorName} AND actor_key = {actorKey} AND version = {expectedVersion}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (deleted == 0) throw new ActorSnapshotConcurrencyException(key, expectedETag);
    }

    // The catalog is resolved per operation: a host that routes its one database per scope registers it scoped. Never
    // the scope's ISqlDatabase, which under a store per tenant has no database without a tenant.
    private static ValueTask<ISqlOwnedSession> OpenSessionAsync(AsyncServiceScope scope, CancellationToken ct) {
        return scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>().OpenSessionAsync(ct);
    }

    // Create mints a lineage-unique starting version instead of 1: version values must never repeat
    // across create → clear → re-create lineages of one key, otherwise a stale activation's
    // version-guarded write could match a NEW lineage that happens to reach the same number and
    // silently overwrite it — the ABA the seam's "no unnoticed lost write" contract forbids.
    // CSPRNG because this is a correctness guard, not an optimization; 62 random bits leave
    // ~4.6e18 increments of headroom before the bigint could overflow.
    private static long MintLineageVersion() {
        Span<byte> buffer = stackalloc byte[sizeof(long)];
        RandomNumberGenerator.Fill(buffer);
        var version = BitConverter.ToInt64(buffer) & (long.MaxValue >> 1);
        return version == 0 ? 1 : version;
    }

    private static string FormatVersion(long version) {
        return version.ToString(CultureInfo.InvariantCulture);
    }

    private static long ParseVersion(string etag) {
        return long.Parse(etag, CultureInfo.InvariantCulture);
    }
}
