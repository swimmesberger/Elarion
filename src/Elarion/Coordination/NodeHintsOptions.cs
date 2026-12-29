namespace Elarion.Coordination;

/// <summary>How many nodes a host has, and how they hear each other (ADR-0300).</summary>
public sealed class NodeHintsOptions {
    /// <summary>The configuration key of <see cref="SeveralNodes"/>.</summary>
    public const string SeveralNodesKey = "Elarion:SeveralNodes";

    /// <summary>The configuration key of <see cref="Scope"/>.</summary>
    public const string ScopeKey = "Elarion:Hints:Scope";

    /// <summary>The configuration key of <see cref="ConnectionString"/>.</summary>
    public const string ConnectionStringKey = "Elarion:Hints:ConnectionString";

    /// <summary>
    /// Whether more than one process works on the host's database: a second copy of the application, or a worker beside the web
    /// application. <see langword="false"/> by default, and then nothing is paid for other nodes and nothing reaches them.
    /// </summary>
    public bool SeveralNodes { get; set; }

    /// <summary>
    /// What keeps two applications in one database apart. The search path of the connection string unless it is set, so
    /// applications in schemas of their own do not hear each other.
    /// </summary>
    public string? Scope { get; set; }

    /// <summary>
    /// The connection the node listens on, when that cannot be the one of the application: behind a pooler in transaction mode
    /// nothing ever arrives, and this names the database directly.
    /// </summary>
    public string? ConnectionString { get; set; }
}
