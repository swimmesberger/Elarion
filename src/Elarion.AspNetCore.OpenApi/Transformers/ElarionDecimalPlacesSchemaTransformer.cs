using Elarion.Abstractions.Validation;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Elarion.AspNetCore.OpenApi.Transformers;

/// <summary>
/// Sets the JSON Schema <c>multipleOf</c> keyword on property schemas carrying <see cref="MaxDecimalPlacesAttribute"/>,
/// as the JSON-RPC schema exporter does (ADR-0128), so the OpenAPI document and the RPC/MCP schemas agree. The attribute
/// is read through the schema's <see cref="System.Text.Json.Serialization.Metadata.JsonPropertyInfo.AttributeProvider"/>,
/// the channel Microsoft's own DataAnnotations mapping uses. <see cref="DecimalRangeAttribute"/> needs no transformer:
/// it is a <see cref="System.ComponentModel.DataAnnotations.RangeAttribute"/>, which that mapping already reads.
/// </summary>
internal sealed class ElarionDecimalPlacesSchemaTransformer : IOpenApiSchemaTransformer {
    public Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken) {
        if (context.JsonPropertyInfo?.AttributeProvider is { } provider &&
            provider.GetCustomAttributes(typeof(MaxDecimalPlacesAttribute), false)
                is [MaxDecimalPlacesAttribute places, ..])
            schema.MultipleOf = places.Step;

        return Task.CompletedTask;
    }
}
