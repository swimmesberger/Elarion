using System.Runtime.CompilerServices;
using Elarion.Sql;

namespace Elarion.Settings.Sql;

/// <summary>
/// The durable <see cref="ISettingsStore"/>, written once against the scope's <see cref="ISqlSession"/> (ADR-0145): a
/// write runs in the unit of work's transaction when one is open, so it commits with the handler's writes whether they
/// went through the session or through an EF Core context enlisted in it (ADR-0142), and runs on its own otherwise.
/// The statements are the ones PostgreSQL and SQLite both run.
/// </summary>
/// <remarks>
/// <para>
/// A create is an <c>INSERT … ON CONFLICT DO NOTHING</c>, so a concurrent create of the same key never raises a
/// unique violation that would abort the caller's PostgreSQL transaction: no affected row means another writer created
/// it first. With an expected version the update is guarded on that version (optimistic concurrency); without one it
/// is keyed on identity only and increments the version in place, so two nodes writing at once both succeed
/// (last write wins).
/// </para>
/// <para>
/// Every successful write is announced through the <see cref="ISqlSettingsChangeNotifier"/>: after commit by default,
/// or by a <c>NOTIFY</c> in the write's transaction with the PostgreSQL change source.
/// </para>
/// </remarks>
internal sealed class SqlSettingsStore(
    ISqlSession session,
    ISqlSettingsChangeNotifier changeNotifier,
    TimeProvider timeProvider) : ISettingsStore {
    private const int PageSize = 500;

    /// <inheritdoc />
    public async ValueTask<SettingEntry?> GetAsync(SettingsScope scope, string key,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(key);

        var row = await session.FindAsync(SettingRow.ByKey(scope.Kind, scope.Owner ?? string.Empty, key),
                cancellationToken)
            .ConfigureAwait(false);
        return row?.ToEntry();
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SettingEntry>> GetAllAsync(SettingsScope scope,
        CancellationToken cancellationToken = default) {
        var owner = scope.Owner ?? string.Empty;
        var rows = await session.QueryAsync<SettingRow>(
                $"{SettingRow.Select} WHERE kind = {scope.Kind} AND owner = {owner}", cancellationToken)
            .ConfigureAwait(false);
        return rows.ConvertAll(static row => row.ToEntry());
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<(SettingsScope Scope, SettingEntry Entry)> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default) {
        SettingRow? last = null;
        while (true) {
            var after = last is null
                ? SqlStatement.Empty
                : new SqlStatement($" WHERE (kind, owner, key) > ({last.Kind}, {last.Owner}, {last.Key})");
            var page = await session.QueryAsync<SettingRow>(
                    $"{SettingRow.Select}{after} ORDER BY kind, owner, key LIMIT {PageSize}", cancellationToken)
                .ConfigureAwait(false);
            foreach (var row in page) yield return (new SettingsScope(row.Kind, row.Owner.Length == 0 ? null : row.Owner), row.ToEntry());
            if (page.Count < PageSize) yield break;

            last = page[^1];
        }
    }

    /// <inheritdoc />
    public async ValueTask<SettingWriteResult> SetAsync(
        SettingsScope scope,
        string key,
        string? value,
        string? protection,
        int? expectedVersion = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(key);
        var kind = scope.Kind;
        var owner = scope.Owner ?? string.Empty;
        var now = timeProvider.GetUtcNow();

        var current = await session.FindAsync(SettingRow.ByKey(kind, owner, key), cancellationToken)
            .ConfigureAwait(false);

        if (current is null) {
            // Create path. expectedVersion 0 (or unset) means "expected absent".
            if (expectedVersion is not null and not 0) return SettingWriteResult.ConcurrencyConflict;

            if (await InsertAsync(kind, owner, key, value, protection, now, cancellationToken).ConfigureAwait(false)) {
                await NotifyAsync(scope, key, cancellationToken).ConfigureAwait(false);
                return SettingWriteResult.Success(1);
            }

            // A concurrent writer created the key first. For an explicit "expected absent" that is a conflict; the
            // unconditional path updates the row the other writer just created (last write wins).
            if (expectedVersion is 0) return SettingWriteResult.ConcurrencyConflict;
        }
        else if (expectedVersion is { } expected) {
            // Optimistic path: guard the update on the version the caller observed, so a lost race conflicts.
            if (expected != current.Version) return SettingWriteResult.ConcurrencyConflict;

            var guardedVersion = expected + 1;
            var updated = await session.ExecuteAsync(
                    $"""
                     UPDATE {SettingRow.Table}
                     SET value = {value}, protection = {protection}, updated_on_utc = {now}, version = {guardedVersion}
                     WHERE kind = {kind} AND owner = {owner} AND key = {key} AND version = {expected}
                     """,
                    cancellationToken)
                .ConfigureAwait(false);

            // Lost an optimistic race between the read and the conditional update.
            if (updated == 0) return SettingWriteResult.ConcurrencyConflict;

            await NotifyAsync(scope, key, cancellationToken).ConfigureAwait(false);
            return SettingWriteResult.Success(guardedVersion);
        }

        // Unconditional (last-write-wins) path: keyed on identity only, the version incremented in place.
        var newVersion = await UnconditionalUpdateAsync(kind, owner, key, value, protection, now, cancellationToken)
            .ConfigureAwait(false);

        if (newVersion is null) {
            // A concurrent delete removed the row between the read and the update: create it again, and if yet
            // another writer recreated it first, update that row once.
            newVersion = await InsertAsync(kind, owner, key, value, protection, now, cancellationToken)
                .ConfigureAwait(false)
                ? 1
                : await UnconditionalUpdateAsync(kind, owner, key, value, protection, now, cancellationToken)
                      .ConfigureAwait(false)
                  ?? 1;
        }

        await NotifyAsync(scope, key, cancellationToken).ConfigureAwait(false);
        return SettingWriteResult.Success(newVersion.Value);
    }

    /// <inheritdoc />
    public async ValueTask<bool> RemoveAsync(
        SettingsScope scope,
        string key,
        int? expectedVersion = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(key);
        var kind = scope.Kind;
        var owner = scope.Owner ?? string.Empty;

        var deleted = expectedVersion is { } expected
            ? await session.ExecuteAsync(
                    $"DELETE FROM {SettingRow.Table} WHERE kind = {kind} AND owner = {owner} AND key = {key} AND version = {expected}",
                    cancellationToken)
                .ConfigureAwait(false)
            : await session.ExecuteAsync(
                    $"DELETE FROM {SettingRow.Table} WHERE kind = {kind} AND owner = {owner} AND key = {key}",
                    cancellationToken)
                .ConfigureAwait(false);

        if (deleted == 0) return false;

        await NotifyAsync(scope, key, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> InsertAsync(string kind, string owner, string key, string? value, string? protection,
        DateTimeOffset now, CancellationToken cancellationToken) {
        return await session.ExecuteAsync(
                   $"""
                    INSERT INTO {SettingRow.Table} (kind, owner, key, value, protection, updated_on_utc, version)
                    VALUES ({kind}, {owner}, {key}, {value}, {protection}, {now}, 1)
                    ON CONFLICT (kind, owner, key) DO NOTHING
                    """,
                   cancellationToken)
               .ConfigureAwait(false) == 1;
    }

    private async Task<int?> UnconditionalUpdateAsync(string kind, string owner, string key, string? value,
        string? protection, DateTimeOffset now, CancellationToken cancellationToken) {
        // RETURNING (PostgreSQL, SQLite 3.35+) reads back the version this statement wrote, atomically; no row means
        // the setting is missing.
        return await session.QueryValueOrDefaultAsync<int?>(
                $"""
                 UPDATE {SettingRow.Table}
                 SET value = {value}, protection = {protection}, updated_on_utc = {now}, version = version + 1
                 WHERE kind = {kind} AND owner = {owner} AND key = {key}
                 RETURNING version
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private ValueTask NotifyAsync(SettingsScope scope, string key, CancellationToken cancellationToken) {
        return changeNotifier.NotifyAsync(session, scope, key, cancellationToken);
    }
}
