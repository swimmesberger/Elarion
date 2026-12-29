using System.Collections.Concurrent;
using Elarion.Abstractions.Caching;

namespace Elarion.Caching;

/// <summary>
/// Under which tags the queries of the host cache: what its assemblies registered (<see cref="HandlerCacheTags"/>), of modules that are
/// switched off too, and what a policy used since. A host that registered nothing, because it does not use the generated composition, counts
/// every tag as cached.
/// </summary>
internal sealed class HandlerCacheTagRegistry {
    private readonly ConcurrentDictionary<string, bool> _tags = new(StringComparer.Ordinal);
    private readonly bool _isUnknown = true;

    public HandlerCacheTagRegistry(IEnumerable<HandlerCacheTags> registered) {
        foreach (var assembly in registered) {
            _isUnknown = false;
            foreach (var tag in assembly.Tags) _tags[tag] = true;
        }
    }

    public bool Contains(IReadOnlyList<string> tags) {
        if (_isUnknown) return true;

        foreach (var tag in tags)
            if (_tags.ContainsKey(tag)) return true;
        return false;
    }

    public void Saw(IReadOnlyList<string> tags) {
        foreach (var tag in tags)
            if (!_tags.ContainsKey(tag)) _tags[tag] = true;
    }
}
