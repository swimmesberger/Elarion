using System.Text.Json.Serialization;
using Elarion.Abstractions.Identity;
using Elarion.AspNetCore.ProxyIdentity;
using Elarion.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration of the optional <c>proxyIdentity</c> session section.</summary>
public static class ProxyIdentitySessionServiceCollectionExtensions {
    /// <summary>
    /// Adds the <c>proxyIdentity</c> section (<see cref="ProxyIdentitySection"/>) to the client-capability snapshot.
    /// Requires <c>AddElarionProxyIdentity</c> and <c>AddElarionSession</c>.
    /// </summary>
    public static IServiceCollection AddElarionProxyIdentitySessionSection(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        // The section reads the identity captured on the request, also from a JSON-RPC or MCP call's dispatch scope.
        services.AddHttpContextAccessor();
        return services.AddElarionClientSnapshotContributor<ProxyIdentitySessionContributor, ProxyIdentitySection>(
            ProxyIdentitySessionJsonContext.Default);
    }
}
