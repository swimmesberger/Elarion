using Elarion.Sql;
using Elarion.WorkerStores;

namespace Elarion.Queues;

/// <summary>The repair of what the triggers of the order cannot see (<see cref="Migrations.QueueTablesMigration"/>).</summary>
internal static class MessageOrder {
    /// <summary><see cref="MessageRow.OrderNo"/> as a statement writes it to ask for a place; the trigger gives one.</summary>
    public const long AskForPlace = 0;

    /// <summary>How often a node looks for messages that are blocked though none is before them.</summary>
    public static readonly TimeSpan RepairInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The number of the lock of a key's order on PostgreSQL, the one the triggers take. The table is named as the search path of
    /// the session finds it.
    /// </summary>
    public static SqlStatement LockOf(QueueTables tables, SqlStatement key) {
        return new SqlStatement(
            $"""
             (SELECT hashtextextended(n.nspname || '.' || c.relname || '.order:' || {key}, 0)
              FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.oid = to_regclass({tables.Name}))
             """);
    }

    /// <summary>Lets the first message of every key wait that is blocked although none is before it, and counts them.</summary>
    /// <remarks>
    /// It needs no lock of a key: a number is given under it, so once a message is visible no lower number of its key
    /// appears, and the first one stays the first until it ends. The walk visits each key with a place once, over the index
    /// of the places, whatever else the table holds.
    /// </remarks>
    public static Task<int> FreeBlockedAsync(ISqlStatementSession session, StoreDialect sql, QueueTables tables, CancellationToken ct) {
        return session.ExecuteAsync(
            $"""
             WITH RECURSIVE ordered(k) AS (
                 SELECT min(key) FROM {tables.M} WHERE order_no > 0
                 UNION ALL
                 SELECT (SELECT min(m.key) FROM {tables.M} m WHERE m.order_no > 0 AND m.key > ordered.k)
                 FROM ordered WHERE ordered.k IS NOT NULL)
             UPDATE {tables.M} SET state = 'waiting'
             WHERE state = 'blocked' AND id IN (
                 SELECT b.id FROM {tables.M} b
                 WHERE b.state = 'blocked' AND b.id IN (
                     SELECT (SELECT f.id FROM {tables.M} f WHERE f.key = ordered.k AND f.order_no > 0
                             ORDER BY f.order_no LIMIT 1)
                     FROM ordered WHERE ordered.k IS NOT NULL){sql.SkipLockedNoKey})
             """, ct);
    }
}
