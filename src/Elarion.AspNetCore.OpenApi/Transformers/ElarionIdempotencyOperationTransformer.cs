using System.Text.Json.Nodes;
using Elarion.Abstractions;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Pipeline;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Elarion.AspNetCore.OpenApi.Transformers;

/// <summary>
/// Advertises the idempotency contract on operations whose handler is <c>[Idempotent]</c>: an
/// <c>Idempotency-Key</c> header parameter and the <c>x-elarion-idempotent</c> vendor extension. In the document of an
/// HTTP API the parameter is required where the handler refuses a call without a key; in the default document it is
/// optional, because the application's own client attaches the key and no caller writes it (ADR-0026). The signal is
/// the inert <see cref="ElarionIdempotentEndpointMetadata"/> the generator attaches to the endpoint, read here off
/// the operation's <c>ApiDescription</c>. Server-side enforcement is unaffected — it stays the pipeline
/// <c>IdempotencyDecorator</c> fed by <c>UseElarionIdempotencyKey</c>; this transformer only documents it.
/// </summary>
internal sealed class ElarionIdempotencyOperationTransformer : IOpenApiOperationTransformer {
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken) {
        var idempotent = context.Description.ActionDescriptor.EndpointMetadata
            .OfType<ElarionIdempotentEndpointMetadata>()
            .FirstOrDefault();
        if (idempotent is null) return Task.CompletedTask;

        operation.Parameters ??= [];
        var alreadyPresent = operation.Parameters.Any(parameter =>
            string.Equals(parameter.Name, IdempotencyKeyNames.HttpHeader, StringComparison.OrdinalIgnoreCase));
        if (!alreadyPresent) {
            var isRequired = IsHttpApiDocument(context) && RefusesCallWithoutHeader(idempotent, context.ApplicationServices);
            operation.Parameters.Add(new OpenApiParameter {
                Name = IdempotencyKeyNames.HttpHeader,
                In = ParameterLocation.Header,
                Required = isRequired,
                Description =
                    (isRequired ? "Idempotency key. " : "Optional idempotency key. ")
                    + "Repeating a request with the same key returns the original outcome "
                    + "instead of executing again, so a retry after a network failure is safe.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            });
        }

        operation.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);
        operation.Extensions[ElarionOpenApiExtensionNames.Idempotent] = new JsonNodeExtension(JsonValue.Create(true));

        return Task.CompletedTask;
    }

    // The routes of an HTTP API carry its name as their group name (ADR-0233); ASP.NET Core lower-cases a document's name.
    private static bool IsHttpApiDocument(OpenApiOperationTransformerContext context) {
        return string.Equals(context.Description.GroupName, context.DocumentName, StringComparison.OrdinalIgnoreCase);
    }

    // What the IdempotencyDecorator does with a call that has no header: it is attached to a command only (ELIDEM002), takes a
    // key the request itself carries, and refuses the call unless the handler says KeyRequired = false.
    private static bool RefusesCallWithoutHeader(ElarionIdempotentEndpointMetadata idempotent, IServiceProvider services) {
        return idempotent.RequestType is { } requestType
               && typeof(ICommand).IsAssignableFrom(requestType)
               && !typeof(IIdempotentRequest).IsAssignableFrom(requestType)
               && services.GetKeyedService<HandlerMetadata>(requestType)?.GetAttribute<IdempotentAttribute>()
                   is { KeyRequired: true };
    }
}
