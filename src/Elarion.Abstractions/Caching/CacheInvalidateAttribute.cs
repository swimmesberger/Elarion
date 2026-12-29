namespace Elarion.Abstractions.Caching;

/// <summary>
/// Names the cache tags a mutating handler invalidates, when they differ from its resources.
/// </summary>
/// <remarks>
/// <para>
/// Every command invalidates the cache of its resources without this attribute (ADR-0141): the prefix of its operation
/// name up to the last dot plus what <c>[Writes]</c> declares, with the <see cref="HandlerCacheScope.Global"/> scope.
/// The attribute replaces that default: its tags, or the resources again
/// when it names none (to change <see cref="Scope"/> only).
/// </para>
/// <para>
/// The eviction belongs to the transaction the command runs in (ADR-0301): it takes effect on every node when the outermost one
/// commits, and a rollback, such as that of a failed result or a preview, evicts nothing. A command without a transaction evicts
/// with each one it commits itself and when it ends.
/// </para>
/// </remarks>
/// <param name="tags">Logical cache tags to evict when the command commits; empty for the resources.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class CacheInvalidateAttribute(params string[] tags) : Attribute {
    /// <summary>Logical cache tags to evict when the command commits; empty for the resources.</summary>
    public string[] Tags { get; } = tags;

    /// <summary>
    /// Controls whether invalidation applies to the current user's entries or globally shared entries.
    /// </summary>
    /// <remarks>
    /// Defaults to <see cref="HandlerCacheScope.Global"/>: invalidation is a mutation reacting to a state change,
    /// and the caller performing the mutation is usually <b>not</b> the user whose cached read must be evicted (an
    /// admin editing another user's record, for example). A <see cref="HandlerCacheScope.CurrentUser"/> default
    /// would invalidate only the mutator's own tag and leave every affected user permanently stale, so the safe
    /// default is over-invalidation (Global). A <see cref="HandlerCacheScope.Global"/>-scoped invalidation evicts
    /// the globally shared entries <b>and</b> every user's <see cref="HandlerCacheScope.CurrentUser"/>-scoped
    /// entries for the listed tags (user-scoped entries also carry the global tag namespace precisely so this
    /// pairing works). Set <see cref="HandlerCacheScope.CurrentUser"/> explicitly only for a genuinely per-user
    /// cache the mutating caller also owns — it clears the invoking user's entries and nothing else.
    /// <para>
    /// Under ambient tenant scoping an invalidation inside a tenant clears that tenant's entries (and cross-tenant
    /// entries cached under a system scope) and leaves other tenants' entries cached. From a system scope, or with
    /// no tenant resolved, it clears the listed tags in every tenant.
    /// </para>
    /// </remarks>
    public HandlerCacheScope Scope { get; init; } = HandlerCacheScope.Global;
}
