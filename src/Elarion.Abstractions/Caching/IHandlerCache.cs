using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Caching;

/// <summary>
/// Keeps the results of <c>[Cacheable]</c> queries and evicts them for the commands that make them old. The generated pipeline calls it.
/// </summary>
/// <remarks>
/// The framework's own keeps results in the memory of each node and evicts them on every node with the commit (ADR-0301). An
/// application replaces it by registering its own, which decides how the policies become keys and tags.
/// </remarks>
public interface IHandlerCache {
    /// <summary>
    /// Gets a cached response or invokes <paramref name="factory"/> and stores a successful response.
    /// </summary>
    /// <remarks>
    /// Implementations should treat unsuccessful result-like responses as non-cacheable so
    /// validation or domain failures do not become sticky.
    /// </remarks>
    ValueTask<TResponse> GetOrCreateAsync<TRequest, TResponse>(
        IHandlerCachePolicy<TRequest, TResponse> policy,
        TRequest request,
        Func<CancellationToken, ValueTask<TResponse>> factory,
        CancellationToken ct);

    /// <summary>
    /// Evicts what has one of the tags of <paramref name="policy"/>, once the open unit of work commits and not at all when it is rolled
    /// back. Without one it evicts now.
    /// </summary>
    /// <remarks>
    /// The pipeline calls it inside the command's unit of work, for a failed command too, whose rollback takes the eviction back.
    /// An implementation that evicts at once drops results that are still right, and may keep one that is computed between the
    /// eviction and the commit: use <c>ICommitHints</c>, or <c>IAfterCommit</c> for a cache that nodes share.
    /// </remarks>
    ValueTask InvalidateWithCommitAsync(IHandlerCacheInvalidationPolicy policy, CancellationToken ct);
}
