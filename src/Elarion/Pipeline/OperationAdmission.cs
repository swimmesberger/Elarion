using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Pipeline;

/// <summary>
/// The admission of one call (ADR-0286): asks the rate limiter, and remembers for the way in that the transport asked.
/// </summary>
/// <remarks>
/// Scoped, as the call is. What it remembers is used up by the way in, and forgotten when the scope is seeded for the
/// next message, so a connection that keeps one scope, and an operation that sends another one through
/// <see cref="IOperationSender"/>, are asked for each call.
/// </remarks>
/// <param name="services">The scope of the call.</param>
public sealed class OperationAdmission(IServiceProvider services) : IOperationAdmission {
    private CallerAddress? _caller;
    private Type? _admitted;

    /// <inheritdoc />
    public async ValueTask<AppError?> AdmitAsync(
        Type requestType, string policy, string operation, CallerAddress? caller, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(requestType);
        if (caller is not null) _caller = caller;
        if (await AskAsync(policy, operation, ct).ConfigureAwait(false) is { } refusal) return refusal;

        _admitted = requestType;
        return null;
    }

    /// <inheritdoc />
    public void RecordFormerName(string operation, string formerName) {
        HandlerTelemetry.RecordFormerName(operation, formerName);
        // The span of the call, whichever transport opened it: both names are declared, so the tag is bounded.
        Activity.Current?.SetTag("elarion.operation.former_name", formerName);
    }

    /// <summary>
    /// Asks for a call that reached the way in, unless the transport did: <see langword="null"/> lets it in.
    /// </summary>
    internal ValueTask<AppError?> EnterAsync(Type requestType, string policy, string operation, CancellationToken ct) {
        if (_admitted != requestType) return AskAsync(policy, operation, ct);

        _admitted = null;
        return default;
    }

    internal void Seed(CallerAddress? caller) {
        if (caller is not null) _caller = caller;
        _admitted = null;
    }

    private async ValueTask<AppError?> AskAsync(string policy, string operation, CancellationToken ct) {
        // Resolved here and not injected: a host that composes by hand and forgot the limiter fails the call and says so.
        var limiter = services.GetService<IOperationRateLimiter>()
                      ?? throw new InvalidOperationException(
                          $"Operation '{operation}' names the rate limit policy '{policy}', and nothing counts: reference "
                          + $"Elarion.RateLimiting and call AddElarionRateLimit(\"{policy}\", …).");
        var refusal = await limiter.CountAsync(new RateLimitedCall {
            Policy = policy, Operation = operation, User = services.GetService<ICurrentUser>(), Address = _caller?.Address
        }, ct).ConfigureAwait(false);
        HandlerTelemetry.RecordRateLimit(policy, operation, refusal is null);
        if (refusal is not null) Activity.Current?.SetTag("elarion.rate_limit.policy", policy);
        return refusal;
    }
}

/// <summary>Gives the admission of a call the address it came from, and forgets the call before.</summary>
internal sealed class OperationAdmissionScopeInitializer : IDispatchScopeInitializer {
    public void Initialize(IServiceProvider callScope, DispatchScopeContext context) {
        var caller = context.TryGet<CallerAddress>(out var address) && address is not null
            ? address
            : context.TryGet<ClientConnection>(out var connection) && connection is not null
                ? new CallerAddress(connection.RemoteAddress)
                : null;
        callScope.GetService<OperationAdmission>()?.Seed(caller);
    }
}
