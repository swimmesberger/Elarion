namespace Elarion.Abstractions.Contracts;

/// <summary>The kinds of <see cref="StoredContract"/> that Elarion's packages store, as <c>stored-schema.json</c> names them.</summary>
public static class StoredContractKinds {
    /// <summary>The commands of jobs, by the name of the job.</summary>
    public const string Jobs = "jobs";

    /// <summary>The messages of queues, by the name of the message.</summary>
    public const string Messages = "messages";

    /// <summary>
    /// The entries of journals, as <c>{journal}/{entry}</c>. An integration event without a journal of its own is in the journal
    /// <c>events</c>.
    /// </summary>
    public const string Entries = "entries";

    /// <summary>The inputs of workflows, by the name of the workflow.</summary>
    public const string Workflows = "workflows";

    /// <summary>The values of signals, as <c>{workflow}/{signal}</c>.</summary>
    public const string Signals = "signals";

    /// <summary>The states of durable objects, by the name of the object.</summary>
    public const string Objects = "objects";

    /// <summary>The values of settings, by their key.</summary>
    public const string Settings = "settings";

    /// <summary>The names under which consumers of integration events and journals keep their position.</summary>
    public const string Consumers = "consumers";

    /// <summary>The names under which the keys of idempotent commands are kept.</summary>
    public const string IdempotencyKeys = "idempotencyKeys";

    /// <summary>The client commands, by their name, and those of devices as <c>{device kind}/{command}</c>.</summary>
    public const string ClientCommands = "clientCommands";
}
