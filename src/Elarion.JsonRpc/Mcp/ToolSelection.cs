using Elarion.Abstractions;

namespace Elarion.JsonRpc.Mcp;

/// <summary>
/// The operations a host offers a model as tools, on MCP or to one agent (ADR-0234): the operations of whole modules,
/// the operations with a client tag and single operations, minus the ones excluded. It chooses only among the operations
/// whose transports include the surface it serves: the transport flag says that an operation may be a tool, the
/// selection that it is.
/// </summary>
/// <example>
/// <code>
/// var selection = new ToolSelection { Modules = ["Billing"], Excluded = ["invoices.purge"] };
/// </code>
/// </example>
public sealed record ToolSelection {
    /// <summary>A selection that chooses nothing.</summary>
    public static ToolSelection None { get; } = new();

    /// <summary>The modules whose operations are chosen.</summary>
    public IReadOnlyList<string> Modules { get; init; } = [];

    /// <summary>The client tag keys (<c>[ClientTag]</c>) whose operations are chosen.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>The operations chosen by name, for example <c>notes.list</c>.</summary>
    public IReadOnlyList<string> Operations { get; init; } = [];

    /// <summary>The operations left out, whatever chose them.</summary>
    public IReadOnlyList<string> Excluded { get; init; } = [];

    /// <summary>Whether the selection chooses nothing.</summary>
    public bool IsEmpty => Modules.Count == 0 && Tags.Count == 0 && Operations.Count == 0;

    /// <summary>Returns whether the selection chooses an operation; the caller has checked its transports.</summary>
    /// <param name="operation">The operation's name.</param>
    /// <param name="module">The module the operation belongs to, or <see langword="null"/> for none.</param>
    /// <param name="tags">The operation's client tag keys.</param>
    /// <returns>Whether the operation is chosen.</returns>
    public bool Chooses(string operation, string? module, IEnumerable<string>? tags) {
        ArgumentNullException.ThrowIfNull(operation);
        if (Excluded.Contains(operation, StringComparer.Ordinal))
            return false;
        if (Operations.Contains(operation, StringComparer.Ordinal))
            return true;
        if (module is not null && Modules.Contains(module, StringComparer.Ordinal))
            return true;

        return tags is not null && Tags.Count > 0 && tags.Any(tag => Tags.Contains(tag, StringComparer.Ordinal));
    }

    /// <summary>
    /// Returns what the selection names that the composition does not declare, or an operation it chooses by name whose
    /// transports exclude <paramref name="surface"/>, as a message that starts with <paramref name="owner"/>.
    /// </summary>
    /// <param name="declarations">What the composition declares, switched off by configuration or not.</param>
    /// <param name="surface">The surface the selection serves: <see cref="OperationTransports.Mcp"/> or <see cref="OperationTransports.Agent"/>.</param>
    /// <param name="owner">Who the selection belongs to, for example <c>The MCP tool selection</c>.</param>
    /// <returns>The first problem, or <see langword="null"/> when there is none.</returns>
    public string? Check(ToolDeclarations declarations, OperationTransports surface, string owner) {
        ArgumentNullException.ThrowIfNull(declarations);
        ArgumentException.ThrowIfNullOrEmpty(owner);
        foreach (var module in Modules)
            if (!declarations.Modules.Contains(module, StringComparer.Ordinal))
                return $"{owner} names the module '{module}', which the application does not compose. An opt-in module of a "
                    + $"package is composed when the host names it: [assembly: OptInModules(\"{module}\")].";

        foreach (var tag in Tags)
            if (!declarations.Operations.Any(operation => operation.Tags.Contains(tag, StringComparer.Ordinal)))
                return $"{owner} names the client tag '{tag}', which no operation carries.";

        foreach (var name in Operations) {
            if (declarations.Find(name) is not { } operation)
                return $"{owner} names the operation '{name}', which no composed module declares.";
            if (!operation.Transports.HasFlag(surface))
                return $"{owner} chooses the operation '{name}', whose transports exclude {surface}.";
        }

        foreach (var name in Excluded)
            if (declarations.Find(name) is null)
                return $"{owner} leaves out the operation '{name}', which no composed module declares.";

        return null;
    }
}

/// <summary>
/// What a composition declares, for checking a <see cref="ToolSelection"/> (ADR-0234): every composed module and every
/// operation, a module switched off by configuration included, so configuration never breaks a selection.
/// </summary>
public sealed record ToolDeclarations {
    /// <summary>Declarations of nothing.</summary>
    public static ToolDeclarations None { get; } = new();

    /// <summary>The names of the composed modules.</summary>
    public IReadOnlyList<string> Modules { get; init; } = [];

    /// <summary>The operations the composed modules declare.</summary>
    public IReadOnlyList<DeclaredOperation> Operations { get; init; } = [];

    /// <summary>Returns the declared operation of a name, or <see langword="null"/>.</summary>
    /// <param name="name">The operation's name.</param>
    /// <returns>The operation, or <see langword="null"/> when none is declared under the name.</returns>
    public DeclaredOperation? Find(string name) {
        foreach (var operation in Operations)
            if (string.Equals(operation.Name, name, StringComparison.Ordinal))
                return operation;

        return null;
    }
}

/// <summary>An operation a composition declares: its name, module, transports and client tag keys.</summary>
public sealed record DeclaredOperation {
    /// <summary>The operation's name, for example <c>invoices.list</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The module it belongs to, or <see langword="null"/> for an operation under no module.</summary>
    public string? Module { get; init; }

    /// <summary>The transports its handler declares.</summary>
    public OperationTransports Transports { get; init; } = OperationTransports.All;

    /// <summary>Its client tag keys.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];
}
