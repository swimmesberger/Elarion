namespace Elarion.Abstractions;

/// <summary>
/// Declares a failure that reaches an operation as an <see cref="AppError"/> rather than as a case of its result: a
/// stable error code, the <see cref="ErrorKind"/> it fails with and the optional typed payload carried as
/// <see cref="AppError.Data"/>. The source generator publishes it with the operation's contract, so the schema export
/// lists it and the generated TypeScript client types <c>error.code</c> and <c>error.data</c> from it.
/// </summary>
/// <remarks>
/// <para>
/// A handler's own errors are declared by its result type, as cases marked <see cref="DeclaredErrorAttribute"/>
/// (<see cref="Result{T, TError1}"/>). This attribute covers the two failures a case cannot name, and is read from
/// exactly two places:
/// </para>
/// <list type="number">
/// <item><description>
/// an application decorator (<c>[HandlerDecorator]</c>): the failures it adds to every operation it wraps. A decorator is
/// generic over the response, so it cannot add a case to a handler's result. A decorator whose generic constraints
/// exclude the handler contributes nothing; an <c>AppliesTo</c> predicate is a runtime decision, so a conditional
/// decorator contributes to every operation it can wrap, and a host-wide decorator to every operation of the host;
/// </description></item>
/// <item><description>
/// the handler class: a failure it forwards from a service it calls, which answers with an <see cref="AppError"/> by
/// code (a refused sort of a page, a pinned setting, a reached limit). Its payload type, if any, does not identify the
/// code, so no case can stand for it.
/// </description></item>
/// </list>
/// <para>
/// Failures that the framework pipeline adds to a handler (request validation, authorization, feature gates,
/// idempotency, previews, declared upload limits, the answers of the transaction stage) are declared implicitly. A
/// handler that returns an undeclared code is reported at runtime in development (see <c>IErrorContractMonitor</c>).
/// When a case and this attribute declare the same code, the build fails (<c>ELRPC021</c>).
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Operation]
/// [ProducesError(PagingErrorCodes.SortKeyUnknown, ErrorKind.Validation)]   // forwarded from SortKeySet.Validate
/// public sealed class ListClients(...) : IHandler&lt;ListClients.Query, Result&lt;Page&lt;ClientRow&gt;&gt;&gt; { ... }
///
/// [HandlerDecorator(PipelineSlot.Outer)]
/// [ProducesError("tenant.suspended", ErrorKind.Forbidden)]                 // added to every operation it wraps
/// public sealed class TenantGate&lt;TRequest, TResponse&gt;(...) : IHandler&lt;TRequest, TResponse&gt; { ... }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class ProducesErrorAttribute : Attribute {
    /// <summary>Declares the kind-default error of <paramref name="kind"/> (code <see cref="ErrorCodes.ForKind"/>) without a payload.</summary>
    public ProducesErrorAttribute(ErrorKind kind) {
        Kind = kind;
        Code = ErrorCodes.ForKind(kind);
    }

    /// <summary>Declares the kind-default error of <paramref name="kind"/> carrying a <paramref name="dataType"/> payload.</summary>
    public ProducesErrorAttribute(ErrorKind kind, Type dataType) : this(kind) {
        DataType = dataType;
    }

    /// <summary>Declares a specific error <paramref name="code"/> of <paramref name="kind"/> without a payload.</summary>
    public ProducesErrorAttribute(string code, ErrorKind kind) {
        Code = code;
        Kind = kind;
    }

    /// <summary>Declares a specific error <paramref name="code"/> of <paramref name="kind"/> carrying a <paramref name="dataType"/> payload.</summary>
    public ProducesErrorAttribute(string code, ErrorKind kind, Type dataType) : this(code, kind) {
        DataType = dataType;
    }

    /// <summary>The stable machine-readable error code.</summary>
    public string Code { get; }

    /// <summary>The kind the error fails with.</summary>
    public ErrorKind Kind { get; }

    /// <summary>The payload type carried as <see cref="AppError.Data"/>, or <see langword="null"/> when the error has none.</summary>
    public Type? DataType { get; }
}
