namespace Elarion.Abstractions;

/// <summary>
/// Declares a handler class as a <b>named operation</b>: something a caller may do, with a name, a permission named like
/// it and an audit action. The class implements <see cref="IHandler{TRequest, TResponse}"/> with a <c>Result</c>
/// response (otherwise <c>ELRPC002</c>), or <see cref="IStreamHandler{TRequest, TItem}"/> for a stream operation the
/// host maps.
/// </summary>
/// <remarks>
/// <para>
/// It is the one declaration that lets a caller reach a handler (ADR-0245): a route, a stream the host maps, gRPC and
/// any other transport by type all need it, since only an operation has a way in (ADR-0246). A handler without it is
/// code the application runs: it has no permission and no way in, so no caller can reach it. A statement about callers on such a handler (<c>[HttpEndpoint]</c>,
/// <see cref="McpToolAttribute"/>, a requirement of who may call, <c>[AllowAnonymous]</c>) is the build error
/// <c>ELAUTH019</c>. The attribute is read on the class that declares it: a derived handler is an operation only when it
/// carries it itself.
/// </para>
/// <para>
/// The operation name is transport-neutral — declared once and shared by every name-routed transport. It is
/// <b>optional</b>: when omitted, the generator infers it by convention from the module and the handler/request
/// type name (e.g. module <c>Clients</c> + <c>CreateClient</c> → <c>clients.createClient</c>). Specify an
/// explicit name for stable public contracts. Use <see cref="Transports"/> to choose which transports that route by
/// name may carry it. A route is a separate opt-in via <c>[HttpEndpoint]</c>. The handler's lifetime is not the operation's
/// concern: <see cref="HandlerScopeAttribute"/> sets it, on any handler.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Operation]                                                     // inferred name; all name-routed transports (default)
/// public sealed class CreateClient(...) : IHandler&lt;CreateClient.Command, Result&lt;CreateClient.Response&gt;&gt; { ... }
///
/// [Operation("clients.list", Transports = OperationTransports.Rpc)]  // explicit name, operation wire only
/// public sealed class ListClients(...) : IHandler&lt;ListClients.Query, Result&lt;ListClients.Response&gt;&gt; { ... }
///
/// [Operation("invoices.issue", Aliases = ["invoices.create"])]       // renamed: the former name still answers
/// public sealed class IssueInvoice(...) : IHandler&lt;IssueInvoice.Command, Result&lt;IssueInvoice.Response&gt;&gt; { ... }
///
/// [Operation(Transports = OperationTransports.None)]                 // reached by its type only, e.g. through gRPC
/// public sealed class GetQuote(...) : IHandler&lt;GetQuote.Query, Result&lt;GetQuote.Response&gt;&gt; { ... }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class OperationAttribute : Attribute {
    /// <summary>Creates the attribute with an inferred operation name.</summary>
    public OperationAttribute() {
    }

    /// <summary>Creates the attribute with an explicit operation name (e.g. <c>"clients.create"</c>).</summary>
    public OperationAttribute(string name) {
        Name = name;
    }

    /// <summary>
    /// The explicit operation name, or <see langword="null"/> to let the generator infer it by convention.
    /// </summary>
    public string? Name { get; }

    /// <summary>
    /// The transports that route by name and may carry this operation. Defaults to <see cref="OperationTransports.All"/>
    /// (the operation wire, MCP, connections and agents); <see cref="OperationTransports.None"/> leaves the operation to
    /// the transports that reach it by its type.
    /// </summary>
    /// <remarks>
    /// A transport carries what it can: an operation that answers <see cref="ElarionStreamedFile"/>, and a stream
    /// operation, are carried by none of them whatever the default says, and setting a flag other than
    /// <see cref="OperationTransports.None"/> on one is the build error <c>ELRPC005</c>.
    /// </remarks>
    public OperationTransports Transports { get; init; } = OperationTransports.All;

    /// <summary>
    /// The operation's former names, whole (<c>"invoices.create"</c>). A call under one is served as a call under the
    /// present name, on every transport that routes by name, so a client of the last release goes on working after a
    /// rename. Lists of operations, the generated client and the documents show the present name only.
    /// </summary>
    /// <remarks>
    /// A former name carries no permission of its own: the present name's counts, also for a call under a former one. A
    /// former name that another operation has, or keeps as well, is the build error <c>ELRPC035</c>. The metric
    /// <c>elarion.operation.former_name_calls</c> says whether anybody still uses one (ADR-0315).
    /// </remarks>
    public string[] Aliases { get; init; } = [];
}
