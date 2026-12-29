using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Transactions;
using Elarion.Abstractions.Coordination;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Elarion.EntityFrameworkCore.UnitOfWork;

/// <summary>How <see cref="DbContextLockExtensions.LockRowAsync{TEntity}(DbContext, object, RowLockOptions, CancellationToken)"/> finds and locks a row.</summary>
public sealed record RowLockOptions {
    /// <summary>
    /// The lock strength; always written (ADR-0151). <see cref="RowLockMode.NoKeyUpdate"/> is the one to hold before
    /// changing a row, <see cref="RowLockMode.Update"/> the one for a delete or a change of the key.
    /// </summary>
    public required RowLockMode Mode { get; init; }

    /// <summary>
    /// Look the row up past the entity's query filters, as <c>IgnoreQueryFilters()</c> does: an archived or soft-deleted
    /// row a writer deliberately changes is then found and locked. Every filter is skipped, tenant scoping included, so
    /// use it only for an id the handler has already authorized.
    /// </summary>
    public bool IgnoreQueryFilters { get; init; }
}

/// <summary>
/// Transaction-scoped row locks on a <see cref="DbContext"/>, on PostgreSQL and SQLite: one row of an entity
/// (<see cref="LockRowAsync{TEntity}(DbContext, object, RowLockMode, CancellationToken)"/>), or several in one stable
/// order (<see cref="LockRowsAsync{TEntity, TKey}(DbContext, IEnumerable{TKey}, RowLockMode, CancellationToken)"/>).
/// They are held until the current transaction commits or rolls back (a command's pipeline transaction, or a unit of
/// work the caller began) and never across it. An advisory key is locked on the SQL session, whose transaction is the
/// context's (<c>sql.AdvisoryLockAsync</c>, <c>Elarion.Sql</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Default to the database's own guarantees</b> — constraints, optimistic concurrency, <c>ON CONFLICT</c>. Reach for
/// a lock when a rule spans rows a constraint cannot express (no overlapping periods across a whole set, a
/// read-then-write that must not interleave), and keep it on the narrowest key.
/// </para>
/// <para>
/// A lock outside a transaction would be released at the end of its own statement, so every method throws when the
/// context has no transaction (on PostgreSQL an EF transaction or an ambient <see cref="System.Transactions.Transaction"/>,
/// which counts because the connection enlists in it — a connection string with <c>Enlist=false</c> opts out). The
/// same names lock on the SQL session (<c>Elarion.Sql</c>), with the same modes and the same refusal (ADR-0151).
/// </para>
/// <para>
/// On SQLite a lock is held by the transaction itself: a write transaction holds the database's one write lock, which
/// excludes every other writer until it ends, so a lock call checks that the context has such a transaction (an EF
/// transaction, not an ambient one, and not one at <see cref="System.Data.IsolationLevel.ReadUncommitted"/>, the one
/// level SQLite begins deferred) and runs nothing more. <see cref="LockRowAsync{TEntity}(DbContext, object, RowLockMode, CancellationToken)"/>
/// still looks the row up and answers whether it is visible. Every other provider is refused rather than silently not
/// locking.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Periods of one lease unit must not overlap: serialize every writer of the unit's periods.
/// if (!await db.LockRowAsync&lt;LeaseUnit&gt;(request.UnitId, RowLockMode.NoKeyUpdate, ct))
///     return AppError.NotFound("No such unit.");
/// </code>
/// </example>
public static class DbContextLockExtensions {
    // Compared by name: the package deliberately takes no provider reference (EF Relational only).
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string SqliteProviderName = "Microsoft.EntityFrameworkCore.Sqlite";

    // The row-lock target per model and entity type, built from the model once. Weak keys, so a model (and its
    // service graph) lives exactly as long as without the cache.
    private static readonly ConditionalWeakTable<IModel, Dictionary<Type, RowLockTarget>> RowLockTargets = new();

    private static readonly MethodInfo IsVisibleMethod = typeof(DbContextLockExtensions)
        .GetMethod(nameof(IsVisibleAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>
    /// Locks the row of <typeparamref name="TEntity"/> whose primary key is <paramref name="id"/>
    /// (<c>SELECT … FOR NO KEY UPDATE</c>, or the clause of the chosen <paramref name="mode"/>), waiting for a
    /// conflicting holder. Table and key column come from the model; the entity needs a single-column primary key
    /// mapped to a table. The mode is always written: <see cref="RowLockMode.NoKeyUpdate"/> before changing the row,
    /// <see cref="RowLockMode.Update"/> before deleting it or changing its key.
    /// </summary>
    /// <remarks>
    /// The row is first looked up through the entity's own set, so its query filters (tenant scoping, soft delete) and
    /// a hierarchy's discriminator apply: a row the context cannot see is reported missing and never locked, so an id
    /// from a request cannot probe or stall another tenant's rows. The key is converted to its provider value, so a
    /// strongly typed key with a value converter works. To lock a filtered row on purpose, use the
    /// <see cref="RowLockOptions"/> overload with <see cref="RowLockOptions.IgnoreQueryFilters"/>.
    /// </remarks>
    /// <returns><see langword="true"/> when the row is visible and now locked; <see langword="false"/> when no visible row has that key.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is not of the key's type.</exception>
    /// <exception cref="InvalidOperationException">The context has no transaction, or the entity has no single-column table key.</exception>
    /// <exception cref="NotSupportedException">The provider is neither PostgreSQL nor SQLite.</exception>
    public static Task<bool> LockRowAsync<TEntity>(
        this DbContext db, object id, RowLockMode mode, CancellationToken ct = default)
        where TEntity : class {
        return db.LockRowAsync<TEntity>(id, new RowLockOptions { Mode = mode }, ct);
    }

    /// <summary>
    /// Locks the row of <typeparamref name="TEntity"/> whose primary key is <paramref name="id"/> as
    /// <paramref name="options"/> says — its <see cref="RowLockOptions.Mode"/>, and whether the lookup skips the entity's
    /// query filters (<see cref="RowLockOptions.IgnoreQueryFilters"/>).
    /// </summary>
    /// <example>
    /// <code>
    /// // A portal-link writer deliberately updates archived tenants too, so the lock must find them.
    /// if (!await db.LockRowAsync&lt;Tenant&gt;(request.TenantId,
    ///         new RowLockOptions { Mode = RowLockMode.NoKeyUpdate, IgnoreQueryFilters = true }, ct))
    ///     return AppError.NotFound("No such tenant.");
    /// </code>
    /// </example>
    /// <returns><see langword="true"/> when the row is found and now locked; <see langword="false"/> when no row has that key.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is not of the key's type.</exception>
    /// <exception cref="InvalidOperationException">The context has no transaction, or the entity has no single-column table key.</exception>
    /// <exception cref="NotSupportedException">The provider is neither PostgreSQL nor SQLite.</exception>
    public static async Task<bool> LockRowAsync<TEntity>(
        this DbContext db, object id, RowLockOptions options, CancellationToken ct = default)
        where TEntity : class {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(options);
        var provider = EnsureLockable(db);

        var target = RowLockTargetOf<TEntity>(db);
        var keyType = Nullable.GetUnderlyingType(target.Key.ClrType) ?? target.Key.ClrType;
        if (!keyType.IsInstanceOfType(id))
            throw new ArgumentException(
                $"{typeof(TEntity).Name} is keyed by {keyType.Name}; the id is a {id.GetType().Name}.", nameof(id));

        var visible = await target.IsVisible(db, target.Key.Name, id, options.IgnoreQueryFilters, ct)
            .ConfigureAwait(false);
        // SQLite: the transaction's write lock already holds the row.
        if (!visible || provider != LockProvider.PostgreSql) return visible;

        var sql = (target.Statement ?? throw new InvalidOperationException(
            $"{typeof(TEntity).Name} is not mapped to a table.")) + options.Mode switch {
            RowLockMode.Update => " FOR UPDATE",
            RowLockMode.NoKeyUpdate => " FOR NO KEY UPDATE",
            RowLockMode.Share => " FOR SHARE",
            RowLockMode.KeyShare => " FOR KEY SHARE",
            _ => throw new ArgumentOutOfRangeException(nameof(options), options.Mode, null)
        };
        var providerValue = target.Key.GetRelationalTypeMapping().Converter?.ConvertToProvider(id) ?? id;
        var rows = await db.Database.SqlQueryRaw<int>(sql, providerValue).ToListAsync(ct).ConfigureAwait(false);
        return rows.Count > 0;
    }

    /// <summary>
    /// Locks the rows of <typeparamref name="TEntity"/> whose primary keys are <paramref name="ids"/>, each once and in
    /// ascending key order, as <see cref="LockRowAsync{TEntity}(DbContext, object, RowLockOptions, CancellationToken)"/>
    /// locks one: through the entity's set first, so a row the context cannot see is skipped and never locked.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two transactions that lock overlapping sets of rows in different orders can each wait for the other — a
    /// deadlock PostgreSQL breaks by failing one of them. Ascending order is the one order every caller of this method
    /// takes, so two of them never wait for each other: lock every set of several rows of an entity through it, not
    /// one by one in the order a request lists them. Keys are ordered by <see cref="Comparer{T}.Default"/>, strings
    /// ordinally; a strongly typed key implements <see cref="IComparable{T}"/>. A command that locks rows of several entities, or rows and
    /// advisory keys, takes them in one fixed order of entities and scopes, the same in every command.
    /// </para>
    /// <para>One lookup and one lock statement run per key.</para>
    /// </remarks>
    /// <example>
    /// <code>
    /// // A bulk change of invoices: lock them all, in the one order every bulk command uses.
    /// var locked = await db.LockRowsAsync&lt;Invoice, Guid&gt;(command.Ids, new RowLockOptions { Mode = RowLockMode.NoKeyUpdate }, ct);
    /// if (locked.Count != command.Ids.Distinct().Count())
    ///     return AppError.NotFound("Some invoices do not exist.");
    /// </code>
    /// </example>
    /// <param name="db">The context.</param>
    /// <param name="ids">The keys; duplicates are locked once.</param>
    /// <param name="options">The lock strength, and whether the lookup skips query filters.</param>
    /// <param name="ct">Cancels the locking.</param>
    /// <returns>The keys of the rows found and now locked, in the order they were locked.</returns>
    /// <exception cref="ArgumentException">A key is not of the entity's key type.</exception>
    /// <exception cref="InvalidOperationException">The context has no transaction, the entity has no single-column table
    /// key, or two keys cannot be compared.</exception>
    /// <exception cref="NotSupportedException">The provider is neither PostgreSQL nor SQLite.</exception>
    public static async Task<IReadOnlyList<TKey>> LockRowsAsync<TEntity, TKey>(
        this DbContext db, IEnumerable<TKey> ids, RowLockOptions options, CancellationToken ct = default)
        where TEntity : class
        where TKey : notnull {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(options);
        // Checked up front, so an empty set outside a transaction fails like a full one instead of passing silently.
        EnsureLockable(db);

        // Strings compare ordinally: the culture-sensitive default could order differently on another node.
        var order = typeof(TKey) == typeof(string)
            ? (IComparer<TKey>)(object)StringComparer.Ordinal
            : Comparer<TKey>.Default;
        var locked = new List<TKey>();
        foreach (var id in ids.Distinct().Order(order))
            if (await db.LockRowAsync<TEntity>(id, options, ct).ConfigureAwait(false))
                locked.Add(id);

        return locked;
    }

    /// <summary>
    /// Locks the rows of <typeparamref name="TEntity"/> whose primary keys are <paramref name="ids"/> with
    /// <paramref name="mode"/>, through the entity's query filters, as the <see cref="RowLockOptions"/> overload does.
    /// </summary>
    /// <param name="db">The context.</param>
    /// <param name="ids">The keys; duplicates are locked once.</param>
    /// <param name="mode">The lock strength.</param>
    /// <param name="ct">Cancels the locking.</param>
    /// <returns>The keys of the rows found and now locked, in the order they were locked.</returns>
    /// <exception cref="ArgumentException">A key is not of the entity's key type.</exception>
    /// <exception cref="InvalidOperationException">The context has no transaction, the entity has no single-column table
    /// key, or two keys cannot be compared.</exception>
    /// <exception cref="NotSupportedException">The provider is neither PostgreSQL nor SQLite.</exception>
    public static Task<IReadOnlyList<TKey>> LockRowsAsync<TEntity, TKey>(
        this DbContext db, IEnumerable<TKey> ids, RowLockMode mode, CancellationToken ct = default)
        where TEntity : class
        where TKey : notnull {
        return db.LockRowsAsync<TEntity, TKey>(ids, new RowLockOptions { Mode = mode }, ct);
    }

    // Throws for the ways a lock would silently protect nothing: a provider without locks, and a missing (or, on
    // SQLite, deferred) transaction.
    private static LockProvider EnsureLockable(DbContext db) {
        var providerName = db.Database.ProviderName;
        if (string.Equals(providerName, NpgsqlProviderName, StringComparison.Ordinal)) {
            // An ambient System.Transactions transaction counts only because the connection enlists in it by default;
            // a connection string with Enlist=false would autocommit each statement — documented, not detectable here.
            if (db.Database.CurrentTransaction is null && Transaction.Current is null)
                throw new InvalidOperationException(
                    "A transaction-scoped lock needs a transaction: outside one, PostgreSQL releases it when the statement " +
                    "ends. Lock inside a command (the pipeline's unit of work) or a transaction you opened.");
            return LockProvider.PostgreSql;
        }

        if (string.Equals(providerName, SqliteProviderName, StringComparison.Ordinal)) {
            // The lock is the transaction's write lock (ADR-0151): an EF transaction, begun as a write transaction.
            // Microsoft.Data.Sqlite begins one with BEGIN IMMEDIATE at every level but ReadUncommitted, which it begins
            // deferred and reports as ReadUncommitted only in shared-cache mode; the SQL session refuses the deferred
            // transactions it begins itself, and the rest is documented.
            if (db.Database.CurrentTransaction?.GetDbTransaction() is not { } transaction)
                throw new InvalidOperationException(
                    "A lock on SQLite needs a transaction: it is the write lock the transaction holds until it ends. " +
                    "Lock inside a command (the pipeline's unit of work) or a transaction you opened.");
            if (transaction.IsolationLevel == System.Data.IsolationLevel.ReadUncommitted)
                throw new InvalidOperationException(
                    "A lock on SQLite needs a write transaction, and one at ReadUncommitted begins deferred, without the " +
                    "write lock. Lock in a transaction at another level.");
            return LockProvider.Sqlite;
        }

        throw new NotSupportedException(
            $"A row lock needs PostgreSQL or SQLite; the provider is '{providerName}'. Test a handler that locks on one " +
            "of them.");
    }

    private static RowLockTarget RowLockTargetOf<TEntity>(DbContext db) where TEntity : class {
        var targets = RowLockTargets.GetValue(db.Model, static _ => new Dictionary<Type, RowLockTarget>());
        lock (targets) {
            if (targets.TryGetValue(typeof(TEntity), out var cached)) return cached;

            var entity = db.Model.FindEntityType(typeof(TEntity))
                         ?? throw new InvalidOperationException($"{typeof(TEntity).Name} is not part of the model.");
            var keyProperties = entity.FindPrimaryKey()?.Properties;
            if (keyProperties is not { Count: 1 })
                throw new InvalidOperationException(
                    $"{typeof(TEntity).Name} has no single-column primary key to lock a row by.");

            var key = keyProperties[0];
            var target = new RowLockTarget(
                StatementOf(db, entity, key),
                key,
                IsVisibleMethod.MakeGenericMethod(typeof(TEntity), key.ClrType)
                    .CreateDelegate<Func<DbContext, string, object, bool, CancellationToken, Task<bool>>>());
            targets[typeof(TEntity)] = target;
            return target;
        }
    }

    // The lock statement of an entity that maps to a table; null for one that does not, which has no row to lock.
    private static string? StatementOf(DbContext db, IEntityType entity, IProperty key) {
        if (entity.GetTableName() is not { } tableName) return null;

        var table = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        var sql = db.GetService<ISqlGenerationHelper>();
        var column = sql.DelimitIdentifier(key.GetColumnName(table)
                                           ?? throw new InvalidOperationException(
                                               $"{entity.ClrType.Name}'s key has no column."));
        return $"SELECT 1 AS \"Value\" FROM {sql.DelimitIdentifier(table.Name, table.Schema)} WHERE {column} = {{0}}";
    }

    // The row through the entity's own set: query filters (unless ignored on purpose) and the discriminator apply, and
    // the id is a parameter.
    private static Task<bool> IsVisibleAsync<TEntity, TKey>(
        DbContext db, string keyName, object id, bool ignoreQueryFilters, CancellationToken ct) where TEntity : class {
        var row = Expression.Parameter(typeof(TEntity), "row");
        var keyAccess = Expression.Call(typeof(EF), nameof(EF.Property), [typeof(TKey)], row, Expression.Constant(keyName));
        var value = new StrongBox<TKey>((TKey)id);
        var matches = Expression.Lambda<Func<TEntity, bool>>(
            Expression.Equal(keyAccess, Expression.Field(Expression.Constant(value), nameof(StrongBox<TKey>.Value))),
            row);
        IQueryable<TEntity> rows = db.Set<TEntity>();
        if (ignoreQueryFilters) rows = rows.IgnoreQueryFilters();
        return rows.AnyAsync(matches, ct);
    }

    private enum LockProvider {
        PostgreSql,
        Sqlite
    }

    private sealed record RowLockTarget(
        string? Statement,
        IProperty Key,
        Func<DbContext, string, object, bool, CancellationToken, Task<bool>> IsVisible);
}
