using Elarion.AspNetCore;
using Microsoft.AspNetCore.Http;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Exempts endpoints from the cross-origin request protection.</summary>
public static class CrossOriginProtectionEndpointConventionBuilderExtensions {
    /// <summary>
    /// Exempts the endpoints of <paramref name="builder"/> from the cross-origin request protection. Use it only for routes
    /// that authenticate every request with their own non-ambient credential.
    /// </summary>
    /// <param name="builder">The endpoint convention builder.</param>
    /// <param name="pathPrefix">The routes' path prefix, so the protection also exempts them when it runs before routing.</param>
    public static TBuilder DisableElarionCrossOriginProtection<TBuilder>(this TBuilder builder, PathString pathPrefix = default)
        where TBuilder : IEndpointConventionBuilder {
        ArgumentNullException.ThrowIfNull(builder);
        var metadata = new CrossOriginProtectionExemptMetadata(pathPrefix);
        builder.Add(endpoint => endpoint.Metadata.Add(metadata));
        return builder;
    }
}
