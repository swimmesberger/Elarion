using System.Reflection;
using System.Text.Json.Nodes;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Pipeline;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Elarion.AspNetCore.OpenApi.Transformers;

/// <summary>
/// Advertises the idempotency contract on operations whose handler is <c>[Idempotent]</c>: an
/// <c>Idempotency-Key</c> header parameter and the <c>x-elarion-idempotent</c> vendor extension. In the document of an HTTP API
/// the parameter is required when the handler refuses a call without a key; in the default document it is optional, because
/// the application's own client attaches the key to every call and no caller writes it (ADR-0026). The signal is
/// the inert <see cref="ElarionIdempotentEndpointMetadata"/> the generator attaches to the endpoint, read here off
/// the operation's <c>ApiDescription</c>. Server-side enforcement is unaffected — it stays the pipeline
/// <c>IdempotencyDecorator</c> fed by <c>UseElarionIdempotencyKey</c>; this transformer only documents it.
/// </summary>
internal sealed class ElarionIdempotencyOperationTransformer : IOpenApiOperationTransformer {
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken) {
        var isIdempotent = context.Description.ActionDescriptor.EndpointMetadata
            .OfType<ElarionIdempotentEndpointMetadata>()
            .Any();
        if (!isIdempotent) return Task.CompletedTask;

        operation.Parameters ??= [];
        var alreadyPresent = operation.Parameters.Any(parameter =>
            string.Equals(parameter.Name, IdempotencyKeyNames.HttpHeader, StringComparison.OrdinalIgnoreCase));
        var isRequired = IsRequired(context);
        if (!alreadyPresent)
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

        operation.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);
        operation.Extensions[ElarionOpenApiExtensionNames.Idempotent] = new JsonNodeExtension(JsonValue.Create(true));

        return Task.CompletedTask;
    }

    private static bool IsRequired(OpenApiOperationTransformerContext context) {
        return string.Equals(context.Description.GroupName, context.DocumentName, StringComparison.Ordinal)
               && context.Description.ActionDescriptor.EndpointMetadata.OfType<HttpEndpointContract>().FirstOrDefault() is { } contract
               // A key in the request itself needs no header.
               && !typeof(IIdempotentRequest).IsAssignableFrom(contract.RequestType)
               && context.ApplicationServices.GetKeyedService<HandlerMetadata>(contract.RequestType)?.HandlerType
                   .GetCustomAttribute<IdempotentAttribute>(false) is { KeyRequired: true };
    }
}
