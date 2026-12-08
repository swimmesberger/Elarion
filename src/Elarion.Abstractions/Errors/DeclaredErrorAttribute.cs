namespace Elarion.Abstractions;

/// <summary>
/// Marks a type as a declared error: a failure a handler names as a case of its result
/// (<see cref="Result{T, TError1}"/> and its wider forms), with the stable <see cref="Code"/> and the
/// <see cref="Kind"/> it fails with. The handler's error contract is derived from these cases, so the schema export and
/// the generated client describe them, and a caller in process switches over them exhaustively.
/// </summary>
/// <remarks>
/// <para>
/// When a handler returns a declared error, the generated pipeline turns it into an <see cref="AppError"/> with this
/// code and kind, whose <see cref="AppError.Data"/> is the error itself: its members are the error's <c>data</c> on
/// every transport. A caller that injects the handler with its declared result gets the error back as its case.
/// </para>
/// <para>
/// The message is the error's own <c>Message</c> property when it declares a readable <see cref="string"/> one, else
/// <see cref="Message"/>, else a sentence for the kind. Like every message it is prose for a person, not a contract:
/// a client branches on the code. A <c>Message</c> property is serialized with the data unless it is marked
/// <c>[JsonIgnore]</c>.
/// </para>
/// <para>
/// A declared error needs no Elarion generator in its own assembly, so a module's contract assembly, which references
/// <c>Elarion.Abstractions</c> only, may hold it. Its JSON metadata is generated with the module of the handler that
/// declares it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [DeclaredError("clients.not_found", ErrorKind.NotFound, Message = "The client does not exist.")]
/// public sealed record ClientNotFound(Guid ClientId);
///
/// [Handler("clients.get")]
/// public sealed class GetClient(ISqlSession db) : IHandler&lt;GetClient.Query, Result&lt;GetClient.Response, ClientNotFound&gt;&gt; { ... }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class DeclaredErrorAttribute : Attribute {
    /// <summary>Declares the error's <paramref name="code"/> and the <paramref name="kind"/> it fails with.</summary>
    /// <param name="code">The stable machine-readable code (see <see cref="ErrorCodes"/> for the format).</param>
    /// <param name="kind">
    /// The kind, which sets the transport status. Not <see cref="ErrorKind.DecisionRequired"/>: a decision is declared
    /// with <see cref="RequiresDecisionAttribute"/>, because its answers shape the request.
    /// </param>
    public DeclaredErrorAttribute(string code, ErrorKind kind) {
        Code = code;
        Kind = kind;
    }

    /// <summary>The stable machine-readable error code.</summary>
    public string Code { get; }

    /// <summary>The kind the error fails with.</summary>
    public ErrorKind Kind { get; }

    /// <summary>The message of the error when the type declares no <c>Message</c> property of its own.</summary>
    public string? Message { get; set; }
}
