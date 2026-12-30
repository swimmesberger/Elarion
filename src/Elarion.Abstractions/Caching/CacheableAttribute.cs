namespace Elarion.Abstractions.Caching;

/// <summary>
/// Marks a handler as cacheable and provides compile-time metadata used by the handler registration generator.
/// </summary>
/// <remarks>
/// Only successful <c>Result&lt;T&gt;</c> responses are cached. Failed results are returned to
/// the caller but deliberately not stored.
/// <para>
/// Without tags the entry is tagged with the query's resources (ADR-0141): the prefix of its operation name up to the
/// last dot plus what <c>[Reads]</c> declares, so <c>[Operation("invoices.list")] [Cacheable]</c> is tagged
/// <c>invoices</c> and every command whose name starts with <c>invoices.</c> evicts it. Name tags only for what differs.
/// </para>
/// </remarks>
/// <param name="tags">Logical cache tags used for grouping and invalidation; empty for the query's resources.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class CacheableAttribute(params string[] tags) : Attribute {
    /// <summary>Logical cache tags used for grouping and invalidation; empty for the query's resources.</summary>
    public string[] Tags { get; } = tags;

    /// <summary>
    /// How long a result is answered at most, in seconds from the start of the handler.
    /// </summary>
    public int DurationSeconds { get; init; } = 60;

    /// <summary>
    /// Controls whether generated keys and tags are scoped to the current user or shared globally.
    /// </summary>
    /// <remarks>
    /// Defaults to <see cref="HandlerCacheScope.CurrentUser"/> so one user's cached response is never served to
    /// another. A <see cref="HandlerCacheScope.CurrentUser"/>-scoped entry is additionally stamped with the
    /// global tag namespace, so a <see cref="HandlerCacheScope.Global"/>-scoped <see cref="CacheInvalidateAttribute"/>
    /// (its default) evicts the entry regardless of which user cached it — over-invalidation across users is the
    /// deliberate safe default. A <see cref="HandlerCacheScope.CurrentUser"/>-scoped invalidation only clears the
    /// invoking user's entries. In a host with several stores, such as one per tenant, every entry is also
    /// per store, and a scope that is in none is not cached at all.
    /// </remarks>
    public HandlerCacheScope Scope { get; init; } = HandlerCacheScope.CurrentUser;

    /// <summary>
    /// Optional request property names to include in the generated key. When empty, all public request properties are used.
    /// </summary>
    /// <remarks>
    /// Use this when only some request properties affect the response. Property names are read
    /// by the source generator and invalid names are reported at build time.
    /// </remarks>
    public string[] KeyProperties { get; init; } = [];
}
