using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Elarion.AspNetCore;

/// <summary>
/// Copies the canonical Elarion JSON knobs and source-generated resolver chain onto the ASP.NET Core
/// minimal-API JSON options. Runs as an ordinary <see cref="IConfigureOptions{TOptions}"/> so any host
/// <c>ConfigureHttpJsonOptions</c> registered afterwards composes on top of it.
/// </summary>
internal sealed class ElarionHttpJsonConfigureOptions(IElarionJsonSerialization serialization)
    : IConfigureOptions<HttpJsonOptions> {
    public void Configure(HttpJsonOptions options) {
        var canonical = serialization.Options;
        var target = options.SerializerOptions;

        target.PropertyNamingPolicy = canonical.PropertyNamingPolicy;
        target.PropertyNameCaseInsensitive = canonical.PropertyNameCaseInsensitive;
        target.DefaultIgnoreCondition = canonical.DefaultIgnoreCondition;
        target.RespectNullableAnnotations = canonical.RespectNullableAnnotations;
        target.RespectRequiredConstructorParameters = canonical.RespectRequiredConstructorParameters;

        // Prepend the canonical resolvers so they win first-match over any ASP.NET default resolver, preserving
        // their internal order. The frozen canonical options are only read here.
        var index = 0;
        foreach (var resolver in canonical.TypeInfoResolverChain)
            if (!target.TypeInfoResolverChain.Contains(resolver))
                target.TypeInfoResolverChain.Insert(index++, resolver);
    }
}
