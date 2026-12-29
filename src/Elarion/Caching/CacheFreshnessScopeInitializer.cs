using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Dispatch;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Caching;

/// <summary>The scope's <see cref="ICacheFreshness"/>: current unless a transport opened the scope and its caller did not ask for it.</summary>
internal sealed class ScopedCacheFreshness : ICacheFreshness {
    private bool? _mustBeCurrent;

    /// <inheritdoc />
    public bool MustBeCurrent => _mustBeCurrent ?? true;

    // What the caller said stays when the scope is seeded again, as the endpoint of an idempotent operation does for the key.
    public void Seed(CacheFreshness? asked) {
        if (asked is not null) _mustBeCurrent = asked.MustBeCurrent;
        else _mustBeCurrent ??= false;
    }
}

/// <summary>Tells the scope of a dispatched call what its caller said about cached answers.</summary>
internal sealed class CacheFreshnessScopeInitializer : IDispatchScopeInitializer {
    /// <inheritdoc />
    public void Initialize(IServiceProvider callScope, DispatchScopeContext context) {
        context.TryGet<CacheFreshness>(out var asked);
        callScope.GetService<ScopedCacheFreshness>()?.Seed(asked);
    }
}
