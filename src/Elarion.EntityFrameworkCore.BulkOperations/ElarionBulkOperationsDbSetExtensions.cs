using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Elarion.EntityFrameworkCore.BulkOperations;

/// <summary>
/// Bulk insert and upsert over a <see cref="DbSet{TEntity}"/>, in the words of the EF Core team's planned verbs
/// (ADR-0249): set-based, non-tracking, all or nothing.
/// </summary>
/// <remarks>
/// <para>
/// Nothing is registered: a call reads the context's provider and runs on PostgreSQL through the Npgsql EF Core
/// provider; any other provider fails the call before anything is sent. Every call runs on the context's own
/// connection, inside <c>Database.CurrentTransaction</c> when one is open, with the context's command timeout.
/// A call that needs more than one statement runs in a transaction of its own when the context has none. Every
/// statement but a binary <c>COPY</c> is a command of the context, so its command interceptors
/// (<see cref="Microsoft.EntityFrameworkCore.Diagnostics.IDbCommandInterceptor"/>) run before it and its command
/// logging shows it; a <c>COPY</c> into the table is preceded by one such command, which checks whether the table's
/// row-level security applies, so session state an interceptor sets holds for the copy too.
/// </para>
/// <para>
/// The entities are not tracked. Store-generated columns (identity, computed, store defaults) are filled by the
/// database; the plain verbs do not read them back, the read-back verbs (<c>ExecuteInsertReadBackAsync</c>,
/// <c>ExecuteUpsertReadBackAsync</c>) write them and the stored primary key into the given instances. Client-side
/// value generators do not run, so a key the database does not generate must be assigned by the caller (such as a
/// v7 Guid). A table whose row-level security applies to the connection's role is written too, and its policy checks
/// every row.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Insert; a violated unique constraint fails the call
/// await db.Orders.ExecuteInsertAsync(orders, ct);
///
/// // Upsert by primary key: stored rows take every incoming value, the others insert
/// await db.Counters.ExecuteUpsertAsync(counters, ct);
///
/// // Insert what is new, leave what is stored, by a unique key
/// await db.Tags.ExecuteUpsertAsync(tags, u => u.Match(t => t.Name).DoNothing(), ct);
///
/// // Update two columns of a stored reading, matched by a unique index
/// await db.Readings.ExecuteUpsertAsync(readings, u => u
///     .Match(r => new { r.DeviceId, r.At })
///     .SetProperties(r => new { r.Value, r.ReceivedAt }), ct);
///
/// // Insert parents whose keys the database generates, read the keys back, then insert their children
/// await db.Orders.ExecuteInsertReadBackAsync(orders, ct);
/// foreach (var order in orders)
/// foreach (var line in order.Lines) line.OrderId = order.Id;
/// await db.OrderLines.ExecuteInsertAsync(orders.SelectMany(o => o.Lines), ct);
/// </code>
/// </example>
public static class ElarionBulkOperationsDbSetExtensions {
    /// <summary>Inserts <paramref name="entities"/> without tracking them.</summary>
    /// <remarks>
    /// There is no conflict handling: a row that violates a constraint fails the call, and none of its rows is
    /// stored. To insert or update, use <c>ExecuteUpsertAsync</c>.
    /// </remarks>
    /// <param name="set">The set to insert into.</param>
    /// <param name="entities">The entities; an empty source answers 0 and sends nothing.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The number of rows inserted.</returns>
    public static Task<long> ExecuteInsertAsync<TEntity>(
        this DbSet<TEntity> set,
        IEnumerable<TEntity> entities,
        CancellationToken cancellationToken = default)
        where TEntity : class {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(entities);

        return BulkWriteExecutor.ExecuteAsync(ContextOf(set), BulkWriteSpec.Insert, entities, cancellationToken);
    }

    /// <summary>
    /// Inserts a stream of <paramref name="entities"/> without tracking them, writing each row as it is produced
    /// and never holding the stream.
    /// </summary>
    /// <inheritdoc cref="ExecuteInsertAsync{TEntity}(DbSet{TEntity}, IEnumerable{TEntity}, CancellationToken)" path="/remarks"/>
    /// <param name="set">The set to insert into.</param>
    /// <param name="entities">The entities; an empty stream answers 0 and sends nothing.</param>
    /// <param name="cancellationToken">Cancels the call and the stream.</param>
    /// <returns>The number of rows inserted.</returns>
    public static Task<long> ExecuteInsertAsync<TEntity>(
        this DbSet<TEntity> set,
        IAsyncEnumerable<TEntity> entities,
        CancellationToken cancellationToken = default)
        where TEntity : class {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(entities);

        return BulkWriteExecutor.ExecuteAsync(ContextOf(set), BulkWriteSpec.Insert, entities, cancellationToken);
    }

    /// <summary>
    /// Inserts or updates <paramref name="entities"/> without tracking them, matched on the primary key: a stored
    /// row takes every incoming value but its primary key, the others are inserted.
    /// </summary>
    /// <remarks>
    /// A conflict on another unique constraint than the matched key fails the call, and nothing is stored.
    /// </remarks>
    /// <param name="set">The set to write.</param>
    /// <param name="entities">The entities; an empty source answers 0 and sends nothing.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The number of rows inserted and updated.</returns>
    public static Task<long> ExecuteUpsertAsync<TEntity>(
        this DbSet<TEntity> set,
        IEnumerable<TEntity> entities,
        CancellationToken cancellationToken = default)
        where TEntity : class {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(entities);

        return BulkWriteExecutor.ExecuteAsync(ContextOf(set), BulkWriteSpec.Upsert, entities, cancellationToken);
    }

    /// <summary>
    /// Inserts or updates <paramref name="entities"/> without tracking them, as <paramref name="configure"/> says:
    /// which key matches, and which columns of a matching stored row change, to what, or whether it is left.
    /// </summary>
    /// <remarks>
    /// The configuration is checked against the model before the database is touched. A conflict on another
    /// unique constraint than the matched key fails the call, and nothing is stored; so does a source that holds a
    /// match key twice, unless the upsert does nothing on a match.
    /// </remarks>
    /// <param name="set">The set to write.</param>
    /// <param name="entities">The entities; an empty source answers 0 and sends nothing.</param>
    /// <param name="configure">Says what happens to a stored row; see <see cref="UpsertBuilder{TEntity}"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The number of rows inserted and updated.</returns>
    public static Task<long> ExecuteUpsertAsync<TEntity>(
        this DbSet<TEntity> set,
        IEnumerable<TEntity> entities,
        Action<UpsertBuilder<TEntity>> configure,
        CancellationToken cancellationToken = default)
        where TEntity : class {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(entities);

        return BulkWriteExecutor.ExecuteAsync(ContextOf(set), Configure(configure), entities, cancellationToken);
    }

    /// <summary>
    /// Inserts or updates a stream of <paramref name="entities"/> without tracking them, matched on the primary
    /// key, writing each row as it is produced and never holding the stream.
    /// </summary>
    /// <inheritdoc cref="ExecuteUpsertAsync{TEntity}(DbSet{TEntity}, IEnumerable{TEntity}, CancellationToken)" path="/remarks"/>
    /// <param name="set">The set to write.</param>
    /// <param name="entities">The entities; an empty stream answers 0 and sends nothing.</param>
    /// <param name="cancellationToken">Cancels the call and the stream.</param>
    /// <returns>The number of rows inserted and updated.</returns>
    public static Task<long> ExecuteUpsertAsync<TEntity>(
        this DbSet<TEntity> set,
        IAsyncEnumerable<TEntity> entities,
        CancellationToken cancellationToken = default)
        where TEntity : class {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(entities);

        return BulkWriteExecutor.ExecuteAsync(ContextOf(set), BulkWriteSpec.Upsert, entities, cancellationToken);
    }

    /// <summary>
    /// Inserts or updates a stream of <paramref name="entities"/> without tracking them, as
    /// <paramref name="configure"/> says, writing each row as it is produced and never holding the stream.
    /// </summary>
    /// <inheritdoc cref="ExecuteUpsertAsync{TEntity}(DbSet{TEntity}, IEnumerable{TEntity}, Action{UpsertBuilder{TEntity}}, CancellationToken)" path="/remarks"/>
    /// <param name="set">The set to write.</param>
    /// <param name="entities">The entities; an empty stream answers 0 and sends nothing.</param>
    /// <param name="configure">Says what happens to a stored row; see <see cref="UpsertBuilder{TEntity}"/>.</param>
    /// <param name="cancellationToken">Cancels the call and the stream.</param>
    /// <returns>The number of rows inserted and updated.</returns>
    public static Task<long> ExecuteUpsertAsync<TEntity>(
        this DbSet<TEntity> set,
        IAsyncEnumerable<TEntity> entities,
        Action<UpsertBuilder<TEntity>> configure,
        CancellationToken cancellationToken = default)
        where TEntity : class {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(entities);

        return BulkWriteExecutor.ExecuteAsync(ContextOf(set), Configure(configure), entities, cancellationToken);
    }

    /// <summary>
    /// Inserts <paramref name="entities"/> without tracking them, and writes into every instance the primary key of
    /// its stored row and every value the database generated for it: a generated key (identity, sequence, a default
    /// such as <c>gen_random_uuid()</c>), a column default the insert left to the database, a computed column and a
    /// row version.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each returned row is assigned to the instance it came from, whatever order the database answers in. Where the
    /// application assigns the primary key, rows are matched on it; where the database generates it, the statement
    /// carries each instance's position through <c>MERGE … RETURNING</c>, which needs PostgreSQL 17 or later: on an
    /// older server the call fails before it writes, and assigning the key in the application is the way out.
    /// </para>
    /// <para>
    /// The instances stay untracked. Nothing is assigned until the call has succeeded: a failed call leaves every
    /// instance as it was. A returned property needs a setter (an init accessor will do) or a writable field. A row
    /// that violates a constraint fails the call, and none of its rows is stored.
    /// </para>
    /// </remarks>
    /// <example>
    /// Parents whose keys the database generates, then their children, with no query in between:
    /// <code>
    /// await db.Orders.ExecuteInsertReadBackAsync(orders, ct);
    /// foreach (var order in orders)
    /// foreach (var line in order.Lines) line.OrderId = order.Id;
    /// await db.OrderLines.ExecuteInsertAsync(orders.SelectMany(o => o.Lines).ToList(), ct);
    /// </code>
    /// </example>
    /// <param name="set">The set to insert into.</param>
    /// <param name="entities">The entities, which the call writes into; an empty collection answers 0 and sends nothing.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The number of rows inserted.</returns>
    public static Task<long> ExecuteInsertReadBackAsync<TEntity>(
        this DbSet<TEntity> set,
        IReadOnlyCollection<TEntity> entities,
        CancellationToken cancellationToken = default)
        where TEntity : class {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(entities);

        return BulkWriteExecutor.ExecuteReadBackAsync(ContextOf(set), BulkWriteSpec.Insert with { ReadBack = true },
            entities, cancellationToken);
    }

    /// <summary>
    /// Inserts or updates <paramref name="entities"/> without tracking them, matched on the primary key, and writes
    /// into every instance whose row was inserted or updated the values the database generated for its stored row,
    /// such as a computed column and the new row version.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each returned row is assigned to the instance whose match key it holds, whatever order the database answers
    /// in. The instances stay untracked, and nothing is assigned until the call has succeeded: a failed call leaves
    /// every instance as it was. A returned property needs a setter (an init accessor will do) or a writable field.
    /// </para>
    /// <para>
    /// A conflict on another unique constraint than the matched key fails the call, and nothing is stored.
    /// </para>
    /// </remarks>
    /// <example>
    /// Products whose key the application assigns, read back with their row versions, so they can be attached and a
    /// later <c>SaveChanges</c> checks the version:
    /// <code>
    /// await db.Products.ExecuteUpsertReadBackAsync(products, ct);
    /// db.Products.AttachRange(products);
    /// </code>
    /// </example>
    /// <param name="set">The set to write.</param>
    /// <param name="entities">The entities, which the call writes into; an empty collection answers 0 and sends nothing.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The number of rows inserted and updated.</returns>
    public static Task<long> ExecuteUpsertReadBackAsync<TEntity>(
        this DbSet<TEntity> set,
        IReadOnlyCollection<TEntity> entities,
        CancellationToken cancellationToken = default)
        where TEntity : class {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(entities);

        return BulkWriteExecutor.ExecuteReadBackAsync(ContextOf(set), BulkWriteSpec.Upsert with { ReadBack = true },
            entities, cancellationToken);
    }

    /// <summary>
    /// Inserts or updates <paramref name="entities"/> without tracking them, as <paramref name="configure"/> says,
    /// and writes into every instance whose row was inserted or updated the primary key of its stored row and every
    /// value the database generated for it. An instance whose row was left (by <c>DoNothing()</c>, or because the
    /// condition of <c>Where</c> turned it down) is left as it was.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Matched on a unique index, an instance whose row was stored before is given the stored row's primary key in
    /// place of its own, since an upsert never changes a stored row's key. Each returned row is assigned to the
    /// instance whose match key it holds, as the database compares the key, whatever order it answers in. With
    /// <c>DoNothing()</c> and a match key twice in the source, the first of the two is inserted and read back, and
    /// the second is left as it was.
    /// </para>
    /// <para>
    /// The instances stay untracked, and nothing is assigned until the call has succeeded: a failed call leaves
    /// every instance as it was. A returned property needs a setter (an init accessor will do) or a writable field.
    /// Every instance needs a value in each column of the match key.
    /// </para>
    /// </remarks>
    /// <example>
    /// Parents matched on a unique name, whose keys the database generated when they were first stored, then their
    /// children:
    /// <code>
    /// await db.Customers.ExecuteUpsertReadBackAsync(customers, u => u.Match(c => c.Email), ct);
    /// foreach (var customer in customers)
    /// foreach (var address in customer.Addresses) address.CustomerId = customer.Id;
    /// await db.Addresses.ExecuteInsertAsync(customers.SelectMany(c => c.Addresses).ToList(), ct);
    /// </code>
    /// </example>
    /// <param name="set">The set to write.</param>
    /// <param name="entities">The entities, which the call writes into; an empty collection answers 0 and sends nothing.</param>
    /// <param name="configure">Says what happens to a stored row; see <see cref="UpsertBuilder{TEntity}"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The number of rows inserted and updated.</returns>
    public static Task<long> ExecuteUpsertReadBackAsync<TEntity>(
        this DbSet<TEntity> set,
        IReadOnlyCollection<TEntity> entities,
        Action<UpsertBuilder<TEntity>> configure,
        CancellationToken cancellationToken = default)
        where TEntity : class {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(entities);

        return BulkWriteExecutor.ExecuteReadBackAsync(ContextOf(set), Configure(configure) with { ReadBack = true },
            entities, cancellationToken);
    }

    private static DbContext ContextOf<TEntity>(DbSet<TEntity> set) where TEntity : class {
        return set.GetService<ICurrentDbContext>().Context;
    }

    private static BulkWriteSpec Configure<TEntity>(Action<UpsertBuilder<TEntity>> configure) where TEntity : class {
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new UpsertBuilder<TEntity>();
        configure(builder);
        return builder.Build();
    }
}
