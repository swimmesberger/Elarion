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
/// <c>app.MapElarion()</c> at <c>/openapi/{documentName}.json</c>. <c>UseOpenApi</c> configures it.
/// </summary>
public sealed class OpenApiPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    /// <remarks>Called by the generated composition of every host that references this package; an application does
    /// not call it.</remarks>
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        var settings = elarion.Options<ElarionOpenApiSettings>();
        elarion.Services.AddElarionOpenApi(settings.DocumentName, settings.Configure);
        elarion.Services.AddSingleton<IElarionEndpointContributor, OpenApiEndpointContributor>();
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

    /// <summary>Extra configuration of the document, applied after Elarion's transformers.</summary>
    public Action<OpenApiOptions>? Configure { get; set; }
}
