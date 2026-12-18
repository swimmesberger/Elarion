using Elarion.Abstractions.Hosting;
using Elarion.AspNetCore.OpenApi;
using Microsoft.AspNetCore.OpenApi;

// The composition entry's options live beside IHostApplicationBuilder, so they are in scope wherever the host composes.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>The OpenAPI option of the composition entry (ADR-0152).</summary>
public static class OpenApiElarionBuilderExtensions {
    /// <summary>
    /// Configures the OpenAPI document of the host's <c>[HttpEndpoint]</c> operations. The document exists whenever the
    /// package is referenced; this names it and adds the host's own configuration, which also applies to the document of
    /// each HTTP API (<see cref="OpenApiOptions.DocumentName"/> tells them apart).
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="configure">Extra configuration, applied after Elarion's transformers.</param>
    /// <param name="documentName">The document's name, served at <c>/openapi/{name}.json</c>.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UseOpenApi(
        this IElarionBuilder elarion,
        Action<OpenApiOptions>? configure = null,
        string documentName = "v1") {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentException.ThrowIfNullOrEmpty(documentName);
        var settings = elarion.Options<ElarionOpenApiSettings>();
        settings.DocumentName = documentName;
        settings.Configure += configure;
        return elarion;
    }
}
