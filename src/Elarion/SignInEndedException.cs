namespace Elarion;

/// <summary>
/// The sign-in of a stream's caller ended while the stream was being answered (spec 0141, FR-004). The enumeration of a
/// <see cref="StreamOperationInvocation{TItem}"/> throws it, so that a transport cannot mistake the end for a complete answer.
/// </summary>
public sealed class SignInEndedException()
    : Exception("The caller's sign-in no longer holds, so the stream ended before it was complete.");
