using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.AspNetCore;

/// <summary>
/// Whether the host mapped its operations (ADR-0161): <c>MapElarionOperations</c> marks it, a second call fails, and
/// <c>MapElarion()</c> maps them at <c>/rpc</c> only when nothing mapped them before. The composition entry registers it
/// when a composed module has an operation on the operation wire.
/// </summary>
public sealed class ElarionOperationsMap {
    private readonly Lock _gate = new();

    /// <summary>Whether <c>MapElarionOperations</c> has mapped the operations.</summary>
    public bool IsMapped { get; private set; }

    /// <summary>The prefix the operations were mapped at, relative to the route builder it was called on.</summary>
    public string? Prefix { get; private set; }

    internal void MarkMapped(string prefix) {
        lock (_gate) {
            if (IsMapped)
                throw new InvalidOperationException(
                    $"The operations are mapped once per host, and were mapped at '{Prefix}' already. Call "
                    + "MapElarionOperations once, before MapElarion() when they belong under another prefix than /rpc.");

            IsMapped = true;
            Prefix = prefix;
        }
    }
}
