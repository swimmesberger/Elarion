using Microsoft.AspNetCore.Http;

namespace Elarion.Connections.AspNetCore;

/// <summary>
/// What <see cref="WebSocketConnectionHandler.CreateSessionAsync"/> answers to an upgrade request: a session, which
/// converts implicitly, or a refusal that says why with an HTTP status, before any socket is accepted.
/// </summary>
/// <example>
/// <code>
/// if (context.User.Identity is not { IsAuthenticated: true })
///     return WebSocketConnectionAdmission.Refuse(StatusCodes.Status401Unauthorized);
/// if (quota.IsUsedUp)
///     return WebSocketConnectionAdmission.Refuse(StatusCodes.Status429TooManyRequests, TimeSpan.FromSeconds(30));
/// return new GatewaySession(actors);
/// </code>
/// </example>
public readonly struct WebSocketConnectionAdmission {
    private WebSocketConnectionAdmission(WebSocketConnectionSession? session, int status, TimeSpan? retryAfter) {
        Session = session;
        Status = status;
        RetryAfter = retryAfter;
    }

    /// <summary>The session of an admitted connection; <see langword="null"/> when it is refused.</summary>
    public WebSocketConnectionSession? Session { get; }

    /// <summary>The status of a refusal; <c>0</c> when the connection is admitted.</summary>
    public int Status { get; }

    /// <summary>How long a refused client should wait, sent as <c>Retry-After</c>.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>Lets the client in with <paramref name="session"/>.</summary>
    /// <param name="session">The connection's session.</param>
    public static implicit operator WebSocketConnectionAdmission(WebSocketConnectionSession session) {
        ArgumentNullException.ThrowIfNull(session);
        return new WebSocketConnectionAdmission(session, 0, null);
    }

    /// <summary>
    /// Refuses the upgrade request. Headers the handler set on the response, such as <c>WWW-Authenticate</c>, are sent
    /// with it.
    /// </summary>
    /// <param name="status">A status from 400 to 599: <c>401</c> to sign in again, <c>403</c> to give up, <c>429</c> or
    /// <c>503</c> to come back later.</param>
    /// <param name="retryAfter">How long to wait, rounded up to whole seconds.</param>
    public static WebSocketConnectionAdmission Refuse(int status, TimeSpan? retryAfter = null) {
        ArgumentOutOfRangeException.ThrowIfLessThan(status, StatusCodes.Status400BadRequest);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(status, 599);
        if (retryAfter is { } wait)
            ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero, nameof(retryAfter));

        return new WebSocketConnectionAdmission(null, status, retryAfter);
    }
}
