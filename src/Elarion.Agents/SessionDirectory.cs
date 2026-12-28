using Elarion.Abstractions.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Agents;

/// <summary>
/// The store of a host that registered none: files in <paramref name="path"/>. A default that brings a database's store
/// tells it by this type from a file-system store the host registered itself, which stays (spec 0155, FR-013).
/// </summary>
internal sealed class SessionDirectory(string path) {
    /// <summary>The factory the store is registered with.</summary>
    public IAgentSessionStore CreateStore(IServiceProvider services) {
        return new FileSystemAgentSessionStore(path);
    }

    /// <summary>Whether <paramref name="descriptor"/> is the registration of a store that stands in for a missing one.</summary>
    public static bool IsStandIn(ServiceDescriptor descriptor) {
        return descriptor.ImplementationFactory?.Target is SessionDirectory;
    }
}
