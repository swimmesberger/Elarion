using System.Security.Claims;

namespace Elarion.Abstractions.Identity;

/// <summary>
/// What this node holds open for signed-in principals, whatever carries it: connections and the answers of streams (spec
/// 0141, ADR-0290). Whatever keeps an answer open for a caller enters it here, and is told when the caller's sign-in ended.
/// </summary>
/// <remarks>
/// For transports; an application needs it only where it keeps an answer open itself, such as in an endpoint of its own that
/// streams. It holds what this node has open and knows nothing of other nodes.
/// </remarks>
/// <example>
/// <code>
/// using var open = await openSignIns.OpenAsync(context.User, "export", context.RequestAborted);
/// if (open is null) return Results.Unauthorized();
/// using var _ = open.Ended.Register(context.Abort);
/// </code>
/// </example>
public interface IOpenSignIns {
    /// <summary>
    /// Enters what is about to open for <paramref name="principal"/> and asks the <see cref="ISignInCheck"/>s about it.
    /// </summary>
    /// <param name="principal">Who opens it. For one that is not signed in nothing is asked, now or later.</param>
    /// <param name="what">What opens, for the log: a kind and a name, such as <c>stream WatchOrder</c>. Never a credential.</param>
    /// <param name="cancellationToken">Cancels the call; nothing is entered then.</param>
    /// <returns>
    /// The entry, to dispose when what was opened is over; or <see langword="null"/> when the sign-in does not hold, and it
    /// must not open.
    /// </returns>
    ValueTask<IOpenSignIn?> OpenAsync(ClaimsPrincipal principal, string what, CancellationToken cancellationToken = default);

    /// <summary>
    /// Has the checks asked again, on every node and at once, about what <paramref name="userId"/> has open: for a change that
    /// is committed already. An application calls <see cref="ISignIns.ChangedAsync"/>, which waits for the commit.
    /// </summary>
    /// <param name="userId">The principal's id.</param>
    void AskAgain(string userId);
}

/// <summary>One entry of <see cref="IOpenSignIns"/>. Dispose it when what it stands for is over.</summary>
public interface IOpenSignIn : IDisposable {
    /// <summary>
    /// Cancelled when the sign-in no longer holds: what was opened must end now. Never cancelled once the entry is disposed,
    /// apart from a cancellation that is already under way.
    /// </summary>
    CancellationToken Ended { get; }
}
