using System.Net;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Identity;

namespace Elarion.Abstractions.Dispatch;

/// <summary>
/// Counts the calls of operations with a rate limit policy (<see cref="RateLimitAttribute"/>, ADR-0286). The package
/// <c>Elarion.RateLimiting</c> has the default. An own implementation replaces the counting as a whole; to count in Redis
/// or the like, giving a policy a limiter that does is enough.
/// </summary>
[UsesCapability(ElarionCapability.RateLimiting)]
public interface IOperationRateLimiter {
    /// <summary>Counts <paramref name="call"/>.</summary>
    /// <returns>
    /// <see langword="null"/> when the caller is under the limit, otherwise the error to answer, normally
    /// <see cref="AppError.RateLimited"/>. An exception fails the call; it does not let it in.
    /// </returns>
    ValueTask<AppError?> CountAsync(RateLimitedCall call, CancellationToken ct);
}

/// <summary>One call of an operation with a rate limit policy, as a policy sees it.</summary>
public sealed record RateLimitedCall {
    /// <summary>The policy the operation names.</summary>
    public required string Policy { get; init; }

    /// <summary>The operation's name.</summary>
    public required string Operation { get; init; }

    /// <summary>The caller, signed in or not; <see langword="null"/> in a host without current-user support.</summary>
    public ICurrentUser? User { get; init; }

    /// <summary>The address the call came from; <see langword="null"/> when the transport knows none.</summary>
    public IPAddress? Address { get; init; }

    /// <summary>
    /// What a policy counts by unless the host says otherwise: the signed-in user or device, and for everybody else the
    /// network address (<see cref="CallerAddress.NetworkKey"/>). Anonymous callers without an address are one caller.
    /// </summary>
    public string CallerKey => SignedInId() is { } id ? "user:" + id : "address:" + CallerAddress.NetworkKey(Address);

    private string? SignedInId() {
        if (User is not { IsAuthenticated: true }) return null;

        try {
            return User.UserId;
        }
        catch (InvalidOperationException) {
            // Signed in, but the principal names no user (a client's own credentials): it counts by its address.
            return null;
        }
    }
}
