namespace Elarion.Abstractions;

/// <summary>
/// Marks a partial type as a declared error: a failure a handler names as a case of its result
/// (<see cref="Result{T, TError1}"/> and its wider forms), with the stable <see cref="Code"/> and the
/// <see cref="Kind"/> it fails with. The handler's error contract is derived from these cases, so the schema export and
/// the generated client describe them, and a caller in process switches over them.
/// </summary>
/// <remarks>
/// <para>
/// The type must be <see langword="partial"/> (<c>ELRPC031</c>): the generator that comes with
/// <c>Elarion.Abstractions</c> writes a second part that implements <see cref="IDeclaredError{TSelf}"/>, with this
/// code and kind as static members. A result's error types are constrained to that interface, so the code and the kind
/// are read without reflection and without a lookup. A class must be <see langword="sealed"/> (<c>ELRPC033</c>): a
/// result finds the case of an error by the type it is given as, so a derived error passed as its base would be read
/// as the base's case.
/// </para>
/// <para>
/// The pipeline carries the handler's result with the error in it. A stage or a transport that asks the result for
/// its failure reads an <see cref="AppError"/> with this code and kind, whose <see cref="AppError.Data"/> is the error
/// itself: its members are the error's <c>data</c> on every transport. A caller that injects the handler with its
/// declared result gets the error the handler returned.
/// </para>
/// <para>
/// The message is the error's own <c>Message</c> property when it declares a readable <see cref="string"/> one, else
/// <see cref="Message"/>, else a sentence for the kind. Like every message it is prose for a person, not a contract:
/// a client branches on the code. A <c>Message</c> property is serialized with the data unless it is marked
/// <c>[JsonIgnore]</c>.
/// </para>
/// <para>
/// A module's contract assembly, which references <c>Elarion.Abstractions</c> only, may hold a declared error: the
/// generator comes with that package. Its JSON metadata is generated with the module of the handler that declares it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [DeclaredError("clients.not_found", ErrorKind.NotFound, Message = "The client does not exist.")]
/// public sealed partial record ClientNotFound(Guid ClientId);
///
/// [Operation("clients.get")]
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
