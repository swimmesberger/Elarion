using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.AspNetCore.OpenApi.OpenApiPackageDefaults")]

namespace Elarion.AspNetCore.OpenApi;

/// <summary>
/// The default registration of <c>Elarion.AspNetCore.OpenApi</c> (ADR-0152): the OpenAPI document of the host's
/// <c>[HttpEndpoint]</c> operations, registered whenever the package is referenced and served (anonymous) by
/// <c>app.MapElarion()</c> at <c>/openapi/{documentName}.json</c>, and one document per HTTP API the routes declare,
/// named after it and holding its routes only (ADR-0233). <c>UseOpenApi</c> configures them.
/// </summary>
public sealed class OpenApiPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    /// <remarks>Called by the generated composition of every host that references this package; an application does
    /// not call it.</remarks>
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        var settings = elarion.Options<ElarionOpenApiSettings>();
        elarion.Services.AddElarionOpenApi(settings.DocumentName, settings.Configure);
        AddHttpApiDocuments(elarion.Services, settings);
        elarion.Services.AddSingleton<IElarionEndpointContributor, OpenApiEndpointContributor>();
    }

    // One document per HTTP API (ADR-0233), registered after the composition's HTTP API map: the routes MapElarionHttpApi
    // maps carry the HTTP API's name as their group name, so the default document, which keeps the routes of no group
    // name and of its own, leaves them out, and an HTTP API's document keeps them only.
    private static void AddHttpApiDocuments(IServiceCollection services, ElarionOpenApiSettings settings) {
        if (services.LastOrDefault(static d => d.ServiceType == typeof(ElarionHttpApiMap))?.ImplementationInstance
            is not ElarionHttpApiMap map)
            return;

        // Microsoft names a document in lower case, so two names apart only in case would be one document.
        var documents = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { settings.DocumentName };
        foreach (var name in map.Names) {
            if (!documents.Add(name))
                throw new InvalidOperationException(string.Equals(name, settings.DocumentName, StringComparison.OrdinalIgnoreCase)
                    ? $"The HTTP API '{name}' has the name of the default OpenAPI document, so the two documents would be "
                      + "one: rename the HTTP API, or name the default document with UseOpenApi(documentName: …)."
                    : $"The HTTP API '{name}' differs from another only in case, and OpenAPI documents are named in lower "
                      + "case: rename one of them.");

            services.AddElarionOpenApi(name, options => {
                options.ShouldInclude = description => string.Equals(description.GroupName, name, StringComparison.Ordinal);
                settings.Configure?.Invoke(options);
            });
            OpenApiBuildTimeDocument.Register(services, name, isHttpApi: true);
        }
    }

    private sealed class OpenApiEndpointContributor : IElarionEndpointContributor {
        public void Map(IEndpointRouteBuilder endpoints) {
            endpoints.MapOpenApi().AllowAnonymous();
        }
    }
}

/// <summary>The OpenAPI document's settings in the composition entry (ADR-0152).</summary>
public sealed class ElarionOpenApiSettings {
    /// <summary>The document's name, served at <c>/openapi/{name}.json</c>. Defaults to <c>v1</c>.</summary>
    public string DocumentName { get; set; } = "v1";

    /// <summary>
    /// Extra configuration of the document and of each HTTP API's document, applied after Elarion's transformers;
    /// <see cref="OpenApiOptions.DocumentName"/> tells them apart.
    /// </summary>
    public Action<OpenApiOptions>? Configure { get; set; }
}
