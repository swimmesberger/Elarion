using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Pipeline;

/// <summary>
/// Evicts the cached results of what a command writes, with the transaction that commits its writes (ADR-0301).
/// </summary>
/// <remarks>
/// It stands directly inside the stages that own a unit of work. The eviction goes with the transaction: a rollback, also one of a
/// nested command alone, takes it back, and so does a preview. That is why a failed command hands it over like a successful one. A
/// command that runs in no unit of work may commit whenever it likes, so it evicts with each transaction it commits and once more when
/// it ends, whatever its result (spec 0150, FR-002).
/// </remarks>
public sealed class CacheInvalidationDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    IHandlerCache cache,
    IHandlerCacheInvalidationPolicy policy,
    IUnitOfWork? unitOfWork = null,
    ICommitHints? hints = null
) : IHandler<TRequest, TResponse> {
    /// <inheritdoc />
    public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        using var eachCommit = unitOfWork is { IsOpen: true }
            ? null
            : hints?.BeforeEachCommit(token => cache.InvalidateWithCommitAsync(policy, token));

        TResponse response;
        try {
            response = await inner.HandleAsync(request, ct).ConfigureAwait(false);
        }
        catch {
            await EvictAfterFailureAsync().ConfigureAwait(false);
            throw;
        }

        // The command is done, so its caller's cancellation does not stop this.
        if (ResultInspection.IsFailure(response)) await EvictAfterFailureAsync().ConfigureAwait(false);
        else await cache.InvalidateWithCommitAsync(policy, CancellationToken.None).ConfigureAwait(false);
        return response;
    }

    // What it wrote before it failed may be committed all the same: by itself, or by the command it is a part of.
    private async ValueTask EvictAfterFailureAsync() {
        try {
            await cache.InvalidateWithCommitAsync(policy, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) {
            // The command's own failure is the answer, and the cache has recorded this one in its telemetry.
        }
    }
}
