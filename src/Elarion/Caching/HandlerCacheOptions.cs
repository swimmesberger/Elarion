using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Elarion.Caching;

/// <summary>How much a node keeps of the results of <c>[Cacheable]</c> handlers.</summary>
public sealed class HandlerCacheOptions {
    /// <summary>The configuration key of <see cref="MemoryLimitMegabytes"/>.</summary>
    public const string MemoryLimitKey = "Elarion:Caching:MemoryLimitMegabytes";

    /// <summary>The largest result that is kept, in bytes of JSON. A larger one is answered and computed again.</summary>
    internal const int MaxEntryBytes = 1024 * 1024;

    /// <summary>
    /// How much memory the kept results take on a node, 64 MB by default. At the limit the results go first that nobody has asked for the
    /// longest. <c>0</c> keeps nothing, and callers that ask the same at the same time still share one computation.
    /// </summary>
    public int MemoryLimitMegabytes { get; set; } = 64;
}

/// <summary>Reads <see cref="HandlerCacheOptions"/> from the host's configuration, which wins over code.</summary>
internal sealed class HandlerCacheConfiguration(IConfiguration? configuration) : IPostConfigureOptions<HandlerCacheOptions> {
    public void PostConfigure(string? name, HandlerCacheOptions options) {
        if (configuration?[HandlerCacheOptions.MemoryLimitKey] is { Length: > 0 } limit)
            options.MemoryLimitMegabytes = int.TryParse(limit, System.Globalization.CultureInfo.InvariantCulture, out var value)
                ? value
                : throw new InvalidOperationException(
                    $"The configuration value '{HandlerCacheOptions.MemoryLimitKey}' is '{limit}'. It is a whole number of megabytes.");

        if (options.MemoryLimitMegabytes < 0)
            throw new InvalidOperationException($"'{HandlerCacheOptions.MemoryLimitKey}' is {options.MemoryLimitMegabytes}. It is 0 or more.");
    }
}
