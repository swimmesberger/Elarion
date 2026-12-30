using System.Data.Common;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.AppPasswords.PostgreSql;

/// <summary>
/// The durable <see cref="IServiceAccountStore"/> (ADR-0256), beside <see cref="PostgreSqlAppPasswordStore"/> and with the
/// same sessions: one of its own per call on the host's <see cref="ISqlOwnStoreDatabase"/>, outside any request's unit of
/// work.
/// </summary>
/// <remarks>
/// The unique index on the lower-case name decides which of two accounts gets a name, and the foreign key of the app
/// passwords deletes them with their account, so both hold for writes that do not come through here as well.
/// </remarks>
internal sealed class PostgreSqlServiceAccountStore(IServiceScopeFactory scopeFactory) : IServiceAccountStore {
    // unique_violation; the update below touches one unique index, the one on the name.
    private const string UniqueViolation = "23505";

    /// <inheritdoc />
    public async ValueTask<bool> TryAddAsync(ServiceAccount account, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(account);
        var roles = SqlArray.Of(account.Roles.ToArray());
        var permissions = SqlArray.Of(account.Permissions.ToArray());
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        return await session.ExecuteAsync(
                $"""
                 INSERT INTO {ServiceAccountRow.Table} (id, name, description, roles, permissions, allows_app_passwords,
                     created_at, disabled_at)
                 VALUES ({account.Id}, {account.Name}, {account.Description}, {roles}, {permissions},
                     {account.AllowsAppPasswords}, {account.CreatedAt}, {account.DisabledAt})
                 ON CONFLICT (lower(name)) DO NOTHING
                 """,
                cancellationToken)
            .ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<ServiceAccountUpdateOutcome> UpdateAsync(Guid id, ServiceAccountDetails details, long? version,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(details);
        var roles = SqlArray.Of(details.Roles.ToArray());
        var permissions = SqlArray.Of(details.Permissions.ToArray());
        var current = version is { } expected ? new SqlStatement($"id = {id} AND version = {expected}") : new SqlStatement($"id = {id}");
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        try {
            var updated = await session.ExecuteAsync(
                    $"""
                     UPDATE {ServiceAccountRow.Table}
                     SET name = {details.Name}, description = {details.Description}, roles = {roles}, permissions = {permissions},
                         allows_app_passwords = {details.AllowsAppPasswords}, version = version + 1
                     WHERE {current}
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            if (updated > 0) return ServiceAccountUpdateOutcome.Updated;

            return version is not null
                   && await session.QueryValueOrDefaultAsync<bool>(
                       $"SELECT true FROM {ServiceAccountRow.Table} WHERE id = {id}", cancellationToken).ConfigureAwait(false)
                ? ServiceAccountUpdateOutcome.Changed
                : ServiceAccountUpdateOutcome.NotFound;
        }
        catch (DbException exception) when (exception.SqlState == UniqueViolation) {
            return ServiceAccountUpdateOutcome.NameTaken;
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> SetDisabledAsync(Guid id, DateTimeOffset? disabledAt,
        CancellationToken cancellationToken = default) {
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        // Disabling again keeps the first time: it says since when the account is stopped. Only a change counts as a version.
        var changed = disabledAt is { } at
            ? await session.ExecuteAsync(
                    $"""
                     UPDATE {ServiceAccountRow.Table}
                     SET disabled_at = coalesce(disabled_at, {at}), version = version + CASE WHEN disabled_at IS NULL THEN 1 ELSE 0 END
                     WHERE id = {id}
                     """,
                    cancellationToken)
                .ConfigureAwait(false)
            : await session.ExecuteAsync(
                    $"""
                     UPDATE {ServiceAccountRow.Table}
                     SET disabled_at = NULL, version = version + CASE WHEN disabled_at IS NULL THEN 0 ELSE 1 END
                     WHERE id = {id}
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
        return changed > 0;
    }

    /// <inheritdoc />
    public async ValueTask<ServiceAccount?> FindAsync(Guid id, CancellationToken cancellationToken = default) {
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var row = await session.FindAsync(ServiceAccountRow.ByKey(id), cancellationToken).ConfigureAwait(false);
        return row?.ToAccount();
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ServiceAccount>> ListAsync(CancellationToken cancellationToken = default) {
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await session.QueryAsync<ServiceAccountRow>(
                $"{ServiceAccountRow.Select} ORDER BY lower(name)", cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(static row => row.ToAccount()).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) {
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        return await session.ExecuteAsync(
                $"DELETE FROM {ServiceAccountRow.Table} WHERE id = {id}", cancellationToken)
            .ConfigureAwait(false) > 0;
    }

    // The catalog, resolved per call: on a store per tenant it belongs to no tenant (ADR-0160).
    private static ISqlOwnStoreDatabase Database(AsyncServiceScope scope) {
        return scope.ServiceProvider.GetRequiredService<ISqlOwnStoreDatabase>();
    }
}
