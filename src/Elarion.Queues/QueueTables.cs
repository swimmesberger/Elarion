using Elarion.Sql;

namespace Elarion.Queues;

/// <summary>The table names of one store of queues; the statements take them from here.</summary>
internal sealed class QueueTables {
    public const string Messages = "elarion_queue_messages";
    public const string Workers = "elarion_queue_workers";
    public const string States = "elarion_queue_states";
    public const string OwnMessages = "elarion_catalog_queue_messages";
    public const string OwnWorkers = "elarion_catalog_queue_workers";
    public const string OwnStates = "elarion_catalog_queue_states";

    /// <summary>On one database, and in the store of a tenant.</summary>
    public static readonly QueueTables Default = new(Messages, SqlStatement.Verbatim(Messages), SqlStatement.Verbatim(Workers),
        SqlStatement.Verbatim(States));

    /// <summary>
    /// In the application's own store, where the host keeps stores apart. Other names, because the commands that build a
    /// throwaway database run every migration stream on one.
    /// </summary>
    public static readonly QueueTables Own = new(OwnMessages, SqlStatement.Verbatim(OwnMessages), SqlStatement.Verbatim(OwnWorkers),
        SqlStatement.Verbatim(OwnStates));

    private QueueTables(string name, SqlStatement messages, SqlStatement workers, SqlStatement states) {
        Name = name;
        M = messages;
        W = workers;
        S = states;
    }

    /// <summary>The name of the messages' table, for the texts of advisory locks.</summary>
    public string Name { get; }

    /// <summary>The messages.</summary>
    public SqlStatement M { get; }

    /// <summary>The workers and their leases.</summary>
    public SqlStatement W { get; }

    /// <summary>The queues that are paused or held.</summary>
    public SqlStatement S { get; }
}
