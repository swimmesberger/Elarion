using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.AppPasswords.PostgreSql;

/// <summary>
/// The durable <see cref="IAppPasswordStore"/>, written once against the SQL session (ADR-0145): every call runs on a
/// session of its own on the host's <see cref="ISqlOwnStoreDatabase"/> (the catalog, on a store per tenant: ADR-0160),
/// outside any request's unit of work, as the EF Core store it replaces did on a scope of its own. Issuing and revoking
/// a credential is not part of the business transaction of the request that asked for it, and an authentication lookup
/// happens before any unit of work begins.
/// </summary>
/// <remarks>
/// Creating, replacing and removing run in one transaction under a transaction-scoped advisory lock on the owner
/// (<see cref="LockOwnerAsync"/>), so across nodes two creations for one owner cannot both pass the cap, two rotations of
/// one app password cannot both succeed (ADR-0256), and statements that write several rows of one owner cannot deadlock.
/// The last-use write is conditional on the stored value being older than the throttle interval, so a node with a stale
/// read writes nothing.
/// </remarks>
internal sealed class PostgreSqlAppPasswordStore(IServiceScopeFactory scopeFactory) : IAppPasswordStore {
    /// <summary>
    /// The text of the advisory lock an owner's app passwords are written under. A person's is the one earlier versions
    /// take, so nodes of two versions exclude each other during an upgrade.
    /// </summary>
    internal static string OwnerLockKey(AppPasswordOwner owner) {
        return owner.Kind == AppPasswordPrincipalKind.ServiceAccount
            ? "elarion.app_passwords.service_account:" + owner.Id
            : "elarion.app_passwords:" + owner.Id;
    }

    /// <inheritdoc />
    public async ValueTask<AppPasswordStoreOutcome> AddAsync(AppPasswordRecord record, int maxPerOwner,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(record);
        var owner = record.GetOwner();
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var transaction = await Database(scope).BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        // Disposing the transaction rolls it back, here and below.
        switch (await LockOwnerAsync(transaction, owner, cancellationToken).ConfigureAwait(false)) {
            case OwnerState.Unknown: return AppPasswordStoreOutcome.NotFound;
            case OwnerState.Refuses: return AppPasswordStoreOutcome.Refused;
        }

        await RemoveExpiredAsync(transaction, owner, record.CreatedAt, cancellationToken).ConfigureAwait(false);
        var held = await transaction.QueryValueAsync<long>(
                $"SELECT count(*) FROM {AppPasswordRow.Table} {Of(owner)} AND {OfClass(record.Holder)} AND replaced_at IS NULL",
                cancellationToken)
            .ConfigureAwait(false);
        if (held >= maxPerOwner) return AppPasswordStoreOutcome.LimitReached;

        await transaction.InsertAsync(AppPasswordRow.From(record), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AppPasswordStoreOutcome.Stored;
    }

    /// <inheritdoc />
    public async ValueTask<AppPasswordStoreOutcome> ReplaceAsync(Guid id, AppPasswordRecord successor,
        DateTimeOffset? validUntil, int maxReplaced, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(successor);
        var owner = successor.GetOwner();
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var transaction = await Database(scope).BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var state = await LockOwnerAsync(transaction, owner, cancellationToken).ConfigureAwait(false);
        if (state == OwnerState.Unknown) return AppPasswordStoreOutcome.NotFound;

        // The owner's lock is held, so what is read here holds until the commit.
        var replaced = await transaction.QueryFirstOrDefaultAsync<AppPasswordRow>(
                $"{AppPasswordRow.Select} {Of(owner)} AND id = {id}", cancellationToken)
            .ConfigureAwait(false);
        if (replaced is null) return AppPasswordStoreOutcome.NotFound;
        if (state == OwnerState.Refuses) return AppPasswordStoreOutcome.Refused;
        if (replaced.ReplacedAt is not null) return AppPasswordStoreOutcome.AlreadyReplaced;

        await RemoveExpiredAsync(transaction, owner, successor.CreatedAt, cancellationToken).ConfigureAwait(false);
        if (validUntil is { } until) {
            var held = await transaction.QueryValueAsync<long>(
                    $"SELECT count(*) FROM {AppPasswordRow.Table} {Of(owner)} AND {OfClass(successor.Holder)} AND replaced_at IS NOT NULL",
                    cancellationToken)
                .ConfigureAwait(false);
            if (held >= maxReplaced) return AppPasswordStoreOutcome.LimitReached;

            // least() ignores a null, so an app password without an expiry ends with the overlap.
            await transaction.ExecuteAsync(
                    $"""
                     UPDATE {AppPasswordRow.Table}
                     SET replaced_at = coalesce(replaced_at, {successor.CreatedAt}),
                         replaced_by_id = {successor.Id},
                         expires_at = CASE WHEN id = {id} THEN least(expires_at, {until}) ELSE expires_at END
                     WHERE id = {id} OR replaced_by_id = {id}
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        else {
            await RemoveWithReplacedAsync(transaction, id, cancellationToken).ConfigureAwait(false);
        }

        await transaction.InsertAsync(AppPasswordRow.From(successor), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AppPasswordStoreOutcome.Stored;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AppPasswordInfo>> ListAsync(AppPasswordOwner owner,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(owner);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await session.QueryAsync<AppPasswordRow>(
                $"{AppPasswordRow.Select} {Of(owner)} ORDER BY created_at, id", cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(static row => row.ToInfo()).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AppPasswordInfo>> ListAllAsync(AppPasswordQuery query,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(query);
        var where = new SqlWhere();
        if (query.PrincipalKind is { } kind)
            where.And(kind == AppPasswordPrincipalKind.ServiceAccount
                ? new SqlStatement($"service_account_id IS NOT NULL")
                : new SqlStatement($"user_id IS NOT NULL"));
        if (query.Holder is { } holder)
            where.And($"holder_kind = {holder.Kind} AND holder_id = {holder.Id}");
        if (query.HolderKind is { } holderKind) where.And($"holder_kind = {holderKind}");
        if (query.After is { } after) where.And($"id > {after}");

        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await session.QueryAsync<AppPasswordRow>(
                $"{AppPasswordRow.Select} {where} ORDER BY id LIMIT {query.Limit}", cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(static row => row.ToInfo()).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<AppPasswordInfo?> FindAsync(AppPasswordOwner owner, Guid id,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(owner);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var row = await session.QueryFirstOrDefaultAsync<AppPasswordRow>(
                $"{AppPasswordRow.Select} {Of(owner)} AND id = {id}", cancellationToken)
            .ConfigureAwait(false);
        return row?.ToInfo();
    }

    /// <inheritdoc />
    public async ValueTask<AppPasswordOwner?> RemoveAsync(AppPasswordOwner? owner, Guid id,
        CancellationToken cancellationToken = default) {
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var transaction = await Database(scope).BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        // The owner never changes, so reading it before its lock is safe; another owner's app password is not found.
        var row = await transaction.FindAsync(AppPasswordRow.ByKey(id), cancellationToken).ConfigureAwait(false);
        if (row is null || (owner is not null && row.GetOwner() != owner)) return null;
        if (await LockOwnerAsync(transaction, row.GetOwner(), cancellationToken).ConfigureAwait(false) == OwnerState.Unknown)
            return null;

        var removed = await RemoveWithReplacedAsync(transaction, id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return removed > 0 ? row.GetOwner() : null;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AppPasswordOwner>> RemoveHeldAsync(AppPasswordOwner? owner, AppPasswordHolder holder,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(holder);
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = Database(scope);
        if (owner is not null)
            return [.. Enumerable.Repeat(owner,
                await RemoveHeldAsync(database, owner, holder, cancellationToken).ConfigureAwait(false))];

        IReadOnlyList<AppPasswordRow> rows;
        await using (var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false))
            rows = await session.QueryAsync<AppPasswordRow>(
                    $"{AppPasswordRow.Select} WHERE holder_kind = {holder.Kind} AND holder_id = {holder.Id}",
                    cancellationToken)
                .ConfigureAwait(false);

        // A transaction per owner, so none waits for one owner's lock while it holds another's.
        var removed = new List<AppPasswordOwner>();
        foreach (var each in rows.Select(static row => row.GetOwner()).Distinct())
            removed.AddRange(Enumerable.Repeat(each,
                await RemoveHeldAsync(database, each, holder, cancellationToken).ConfigureAwait(false)));
        return removed;
    }

    /// <inheritdoc />
    public async ValueTask<AppPasswordRecord?> FindByHashAsync(string hash,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(hash);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var row = await session.QueryFirstOrDefaultAsync<AppPasswordRow>(
                $"{AppPasswordRow.Select} WHERE hash = {hash}", cancellationToken)
            .ConfigureAwait(false);
        if (row is null || Read(row) is not { } record) return null;
        if (row.ServiceAccountId is not { } accountId) return record;
        var account = await session.FindAsync(ServiceAccountRow.ByKey(accountId), cancellationToken)
            .ConfigureAwait(false);
        return record with { ServiceAccount = account?.ToAccount() };
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AppPasswordRecord>> FindManyAsync(IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return [];
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await session.QueryAsync<AppPasswordRow>(
                $"{AppPasswordRow.Select} WHERE id = ANY({SqlArray.Of(ids.ToArray())})", cancellationToken)
            .ConfigureAwait(false);
        var accountIds = rows.Select(static row => row.ServiceAccountId).OfType<Guid>().Distinct().ToArray();
        var accounts = accountIds.Length == 0
            ? []
            : (await session.QueryAsync<ServiceAccountRow>(
                    $"{ServiceAccountRow.Select} WHERE id = ANY({SqlArray.Of(accountIds)})", cancellationToken)
                .ConfigureAwait(false)).ToDictionary(static account => account.Id);
        var records = new List<AppPasswordRecord>(rows.Count);
        foreach (var row in rows)
            if (Read(row) is { } record)
                records.Add(row.ServiceAccountId is { } accountId
                    ? record with { ServiceAccount = accounts.GetValueOrDefault(accountId)?.ToAccount() }
                    : record);
        return records;
    }

    /// <inheritdoc />
    public async ValueTask TouchAsync(Guid id, DateTimeOffset usedAt, DateTimeOffset staleBefore,
        CancellationToken cancellationToken = default) {
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        await session.ExecuteAsync(
                $"""
                 UPDATE {AppPasswordRow.Table} SET last_used_at = {usedAt}
                 WHERE id = {id} AND (last_used_at IS NULL OR last_used_at < {staleBefore})
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    // A row whose scope or holder this version cannot read never authenticates: fail closed rather than guess.
    private static AppPasswordRecord? Read(AppPasswordRow row) {
        return AppPasswordScope.TryParse(row.Scope, out var scope) && row.TryReadHolder(out var holder)
            ? row.ToRecord(scope, holder)
            : null;
    }

    // The catalog, resolved per call: on a store per tenant it belongs to no tenant (ADR-0160).
    private static ISqlOwnStoreDatabase Database(AsyncServiceScope scope) {
        return scope.ServiceProvider.GetRequiredService<ISqlOwnStoreDatabase>();
    }

    // What an owner's row says once its lock is held. The numbers are those the statement below answers; no row answers 0.
    private enum OwnerState {
        Unknown = 0,
        Refuses = 1,
        Accepts = 2,
    }

    // Takes the owner's advisory lock until the transaction ends. A service account's row is locked before any app password
    // is, the order in which deleting the account locks them, and FOR KEY SHARE keeps it from being deleted meanwhile
    // without blocking a change of its details. An account that starts to refuse app passwords in this moment can still get
    // one; it is never accepted, because a verification reads the account.
    private static async ValueTask<OwnerState> LockOwnerAsync(ISqlTransaction transaction, AppPasswordOwner owner,
        CancellationToken cancellationToken) {
        var lockKey = OwnerLockKey(owner);
        await transaction.ExecuteAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))",
                cancellationToken)
            .ConfigureAwait(false);
        if (owner.Kind != AppPasswordPrincipalKind.ServiceAccount) return OwnerState.Accepts;
        var accountId = Guid.Parse(owner.Id);
        return (OwnerState)await transaction.QueryValueOrDefaultAsync<int>(
                $"""
                 SELECT CASE WHEN allows_app_passwords THEN 2 ELSE 1 END FROM {ServiceAccountRow.Table}
                 WHERE id = {accountId} FOR KEY SHARE
                 """, cancellationToken)
            .ConfigureAwait(false);
    }

    // Expired passwords make room (spec 0081, FR-005): removed where the owner gets the next one, so the table needs no job
    // and keeps an expired password listed until then.
    private static async ValueTask RemoveExpiredAsync(ISqlTransaction transaction, AppPasswordOwner owner,
        DateTimeOffset now, CancellationToken cancellationToken) {
        await transaction.ExecuteAsync(
                $"DELETE FROM {AppPasswordRow.Table} {Of(owner)} AND expires_at <= {now}", cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask<int> RemoveHeldAsync(ISqlOwnStoreDatabase database, AppPasswordOwner owner,
        AppPasswordHolder holder, CancellationToken cancellationToken) {
        await using var transaction = await database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await LockOwnerAsync(transaction, owner, cancellationToken).ConfigureAwait(false) == OwnerState.Unknown) return 0;
        // A rotation carries the holder over, so the replaced ones are among these.
        var removed = await transaction.ExecuteAsync(
                $"""
                 DELETE FROM {AppPasswordRow.Table} {Of(owner)} AND holder_kind = {holder.Kind} AND holder_id = {holder.Id}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return removed;
    }

    // App passwords with a holder and those without one have a cap each (ADR-0266).
    private static SqlStatement OfClass(AppPasswordHolder? holder) {
        return holder is null ? new SqlStatement($"holder_kind IS NULL") : new SqlStatement($"holder_kind IS NOT NULL");
    }

    private static async ValueTask<int> RemoveWithReplacedAsync(ISqlTransaction transaction, Guid id,
        CancellationToken cancellationToken) {
        return await transaction.ExecuteAsync(
                $"DELETE FROM {AppPasswordRow.Table} WHERE id = {id} OR replaced_by_id = {id}", cancellationToken)
            .ConfigureAwait(false);
    }

    // The WHERE clause that names the owner's rows; further predicates follow with AND.
    private static SqlStatement Of(AppPasswordOwner owner) {
        if (owner.Kind != AppPasswordPrincipalKind.ServiceAccount) return new SqlStatement($"WHERE user_id = {owner.Id}");
        var accountId = Guid.Parse(owner.Id);
        return new SqlStatement($"WHERE service_account_id = {accountId}");
    }
}
