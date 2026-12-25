using Elarion.Sql;

namespace Elarion.Queues;

/// <summary>The repair of what the triggers of the order cannot see (<see cref="Migrations.QueueTablesMigration"/>).</summary>
internal static class MessageOrder {
    /// <summary><see cref="MessageRow.OrderNo"/> as a statement writes it to ask for a place; the trigger gives one.</summary>
    public const long AskForPlace = 0;

    /// <summary>How often a node looks for messages that are blocked though none is before them.</summary>
    public static readonly TimeSpan RepairInterval = TimeSpan.FromMinutes(1);

    /// <summary>Lets the first message of every key wait that is blocked although none is before it, and counts them.</summary>
    /// <remarks>
    /// It needs no lock of a key: a number is given under it, so once a message is visible no lower number of its key
    /// appears, and the first one stays the first until it ends. The walk visits each key with a place once, over the index
    /// of the places, whatever else the table holds.
    /// </remarks>
    public static Task<int> FreeBlockedAsync(ISqlStatementSession session, CancellationToken ct) {
        return session.ExecuteAsync(
            $"""
             WITH RECURSIVE ordered(k) AS (
                 SELECT min(key) FROM elarion_queue_messages WHERE order_no > 0
                 UNION ALL
                 SELECT (SELECT min(m.key) FROM elarion_queue_messages m WHERE m.order_no > 0 AND m.key > ordered.k)
                 FROM ordered WHERE ordered.k IS NOT NULL)
             UPDATE elarion_queue_messages SET state = 'waiting'
             WHERE state = 'blocked' AND id IN (
                 SELECT b.id FROM elarion_queue_messages b
                 WHERE b.state = 'blocked' AND b.id IN (
                     SELECT (SELECT f.id FROM elarion_queue_messages f WHERE f.key = ordered.k AND f.order_no > 0
                             ORDER BY f.order_no LIMIT 1)
                     FROM ordered WHERE ordered.k IS NOT NULL) FOR NO KEY UPDATE SKIP LOCKED)
             """, ct);
    }
}
