namespace Elarion.Abstractions.Caching;

/// <summary>
/// The tags under which the <c>[Cacheable]</c> handlers of one assembly keep their results. Generated code registers it with the host, also
/// for the modules that are switched off, so that a command knows whether what it writes is cached anywhere.
/// </summary>
/// <param name="tags">The tags, without duplicates. None says that the assembly's tags are known.</param>
public sealed class HandlerCacheTags(params string[] tags) {
    /// <summary>The tags, without duplicates.</summary>
    public IReadOnlyList<string> Tags { get; } = tags;
}
