namespace Elarion.Abstractions;

/// <summary>
/// What a declared error says about itself: the stable <see cref="Code"/> and the <see cref="Kind"/> it fails with, as
/// members of the type, and the <see cref="Message"/> of an instance. A result with declared errors
/// (<see cref="Result{T, TError1}"/> and its wider forms) reads them to describe a case as an <see cref="AppError"/>,
/// without reflection and without code generated per handler.
/// </summary>
/// <remarks>
/// A type does not implement this by hand. It is marked <see cref="DeclaredErrorAttribute"/> and declared
/// <see langword="partial"/>, and the generator the <c>Elarion.Abstractions</c> package bundles writes the members from
/// the attribute, so the attribute stays the one declaration the schema is derived from as well. <c>Code</c> and
/// <c>Kind</c> are written as explicit implementations, so a property of the error with one of those names is its own
/// and its JSON shape does not change.
/// </remarks>
/// <typeparam name="TSelf">The declared error type itself.</typeparam>
public interface IDeclaredError<TSelf> where TSelf : IDeclaredError<TSelf> {
    /// <summary>The stable machine-readable code of the error (see <see cref="ErrorCodes"/> for the format).</summary>
    static abstract string Code { get; }

    /// <summary>The kind the error fails with, which sets the transport status.</summary>
    static abstract ErrorKind Kind { get; }

    /// <summary>
    /// The message of this error: the type's own public <c>Message</c> property when it has one, else the attribute's
    /// <see cref="DeclaredErrorAttribute.Message"/>, else a sentence for the kind.
    /// </summary>
    string Message { get; }
}
