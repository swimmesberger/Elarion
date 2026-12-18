using Elarion.AspNetCore;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Elarion.AspNetCore.OpenApi;

/// <summary>
/// One OpenAPI document for the build-time export (ADR-0236), at the path it is served at. It is the document
/// <c>MapOpenApi()</c> serves, transformers applied, without the <c>servers</c> a request adds.
/// </summary>
internal sealed class OpenApiBuildTimeDocument(string documentName) : IBuildTimeDocument {
    // Microsoft keys a document's services and options by its name in lower case, and serves it under that name.
    private readonly string _name = documentName.ToLowerInvariant();

    public string Path => $"openapi/{_name}.json";

    public async Task WriteAsync(IServiceProvider services, Stream destination, CancellationToken cancellationToken) {
        var document = await services.GetRequiredKeyedService<IOpenApiDocumentProvider>(_name)
            .GetOpenApiDocumentAsync(cancellationToken).ConfigureAwait(false);
        var version = services.GetRequiredService<IOptionsMonitor<OpenApiOptions>>().Get(_name).OpenApiVersion;
        await document.SerializeAsJsonAsync(destination, version, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Registers the document once, however often its name is added.</summary>
    public static void Register(IServiceCollection services, string documentName) {
        var document = new OpenApiBuildTimeDocument(documentName);
        if (services.Any(d => d.ServiceType == typeof(IBuildTimeDocument)
                              && d.ImplementationInstance is OpenApiBuildTimeDocument existing
                              && existing.Path == document.Path))
            return;

        services.AddSingleton<IBuildTimeDocument>(document);
    }
}
