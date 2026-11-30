namespace Elarion.Abstractions;

/// <summary>
/// Refuses a request that leaves out a nullable member: the member must be sent, as a value or as an explicit
/// <see langword="null"/>. On a request type it applies to every such member, on a member (a property, or the parameter
/// of a positional record) to that member alone.
/// </summary>
/// <remarks>
/// <para>
/// By default a nullable member is optional on the wire and an omitted one binds <see langword="null"/> (ADR-0082). For
/// a command that replaces a stored record that is a trap: when the command gains a nullable member, a caller that
/// predates it — a browser tab with the old bundle, a script — leaves it out, and the handler clears the stored value.
/// With this marker such a call fails with invalid params (<c>-32602</c> on JSON-RPC, 400 on HTTP) and the stored value
/// stays; a caller that means "no value" sends <c>null</c>.
/// </para>
/// <para>
/// It keeps the requiredness System.Text.Json derives for the member and that the canonical options otherwise relax for
/// nullable members: a constructor parameter without a default, a C# <c>required</c> member and a
/// <see cref="System.Text.Json.Serialization.JsonRequiredAttribute"/> member must be sent. A member with a default
/// value (a constructor parameter default such as <c>= null</c>, or a non-<c>required</c> <c>init</c> property) stays
/// optional: the default is the declaration that leaving it out is harmless. The exported schema lists the member as
/// required with a type that admits <c>null</c>, so the generated client types it <c>T | null</c> and a client must
/// pass it. Opt-in; requests without the marker keep the ADR-0082 rule (ADR-0129).
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [PresenceRequired]
/// public sealed record Command(
///     Guid Id,
///     string? Notes,                                  // must be sent; null clears the notes
///     decimal? LengthMm,                              // must be sent, even by a client that predates it
///     IReadOnlyList&lt;DecisionAnswer&gt;? Decisions = null)  // a default: may be left out
///     : ICommand;
/// </code>
/// </example>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Property | AttributeTargets.Field
    | AttributeTargets.Parameter,
    Inherited = false,
    AllowMultiple = false)]
public sealed class PresenceRequiredAttribute : Attribute;
