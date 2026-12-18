using Elarion.AspNetCore.OpenApi;
using Elarion.AspNetCore.OpenApi.Transformers;
using Microsoft.AspNetCore.OpenApi;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers OpenAPI document generation for Elarion <c>[HttpEndpoint]</c> handlers on top of
/// <c>Microsoft.AspNetCore.OpenApi</c>. This is the opt-in sibling that brings the REST transport to
/// schema/contract parity with JSON-RPC: it wires the canonical Elarion JSON serialization into the OpenAPI
/// schema pipeline (so body schemas resolve through the same source-generated contexts every other transport
/// uses, with reflection off), keeps the module tags the generator emits, normalizes operation ids, and
/// advertises the <c>Idempotency-Key</c> contract for <c>[Idempotent]</c> handlers.
/// </summary>
/// <remarks>
/// Call <c>app.MapOpenApi()</c> (from <c>Microsoft.AspNetCore.OpenApi</c>) to serve the generated document. Each
/// document is also a document of the build-time export (ADR-0236): with <c>Elarion.AspNetCore.SchemaGeneration</c>
/// and <c>&lt;ElarionGenerateSchema&gt;true&lt;/…&gt;</c>, the build writes it to <c>openapi/{name}.json</c> in the
/// same start of the host as <c>rpc-schema.json</c>.
/// </remarks>
public static class ElarionOpenApiServiceCollectionExtensions {
    /// <summary>Adds the default Elarion OpenAPI document (unnamed, served at <c>/openapi/v1.json</c>).</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureOptions">Optional extra configuration applied after the Elarion transformers.</param>
    public static IServiceCollection AddElarionOpenApi(
        this IServiceCollection services,
        Action<OpenApiOptions>? configureOptions = null) {
        return services.AddElarionOpenApi("v1", configureOptions);
    }

    /// <summary>Adds an Elarion OpenAPI document with the given <paramref name="documentName"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="documentName">The OpenAPI document name (served at <c>/openapi/{documentName}.json</c>).</param>
    /// <param name="configureOptions">Optional extra configuration applied after the Elarion transformers.</param>
    public static IServiceCollection AddElarionOpenApi(
        this IServiceCollection services,
        string documentName,
        Action<OpenApiOptions>? configureOptions = null) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(documentName);

        // Align ASP.NET's HTTP JSON options with the canonical Elarion serialization — the base HTTP transport
        // wiring that makes schema generation (and request-body binding) resolve through the source-gen contexts
        // with reflection off. Idempotent, and shared with any [HttpEndpoint] host that calls it directly.
        services.AddElarionHttpJson();

        services.AddOpenApi(documentName, options => {
            // OperationId cleanup has full-document visibility (it de-collides), so it is a document transformer.
            options.AddDocumentTransformer<ElarionOperationIdDocumentTransformer>();
            // Idempotency is per-operation: it reads the generator's endpoint marker off the ApiDescription.
            options.AddOperationTransformer<ElarionIdempotencyOperationTransformer>();
            // File downloads are per-operation too: the generator's marker turns the 200 response into an
            // explicit binary payload (type: string, format: binary) client generators understand.
            options.AddOperationTransformer<ElarionFileResponseOperationTransformer>();
            // Error contract per operation (ADR-0235): each problem response is narrowed to the codes the handler
            // declares for its status, each with its payload, from the contract the route carries.
            options.AddOperationTransformer<ElarionErrorResponsesOperationTransformer>();
            // Security (ADR-0238): each operation's requirement from its handler and its route's authorization, and
            // the schemes it names, described by their registered descriptions or by their handlers.
            options.AddOperationTransformer<ElarionSecurityOperationTransformer>();
            // [EmailAddress] parity: Microsoft's DataAnnotations mapping stops short of email, but the JSON-RPC
            // schema exporter emits format:"email" — keep the two documents in agreement (ADR-0027).
            options.AddSchemaTransformer<ElarionEmailFormatSchemaTransformer>();
            // [AllowedValues] parity: same story — the RPC/MCP schemas emit the enum keyword for a declared
            // value set (e.g. a configuration-variant vocabulary); mirror it onto the OpenAPI document.
            options.AddSchemaTransformer<ElarionAllowedValuesSchemaTransformer>();
            // [MaxDecimalPlaces] (ADR-0128): the RPC/MCP schemas emit multipleOf for a decimal's scale; mirror it.
            options.AddSchemaTransformer<ElarionDecimalPlacesSchemaTransformer>();
            // Error contract (ADR-0080): every Elarion ProblemDetails carries a stable `code` and, for a typed
            // payload, `data` — document both so generated clients can branch on the code without a cast.
            options.AddSchemaTransformer<ElarionProblemDetailsSchemaTransformer>();
            // An UploadedFile serializes through its converter as the staged blob's id: document it as the marked
            // string the JSON-RPC schema exports (ADR-0105), not as an opaque schema, with a member's declared
            // [UploadLimits] (ADR-0100) and the items of a list of them.
            options.AddSchemaTransformer<ElarionUploadedFileSchemaTransformer>();
            configureOptions?.Invoke(options);
        });
        // The build-time export writes the document with the schema, from the same inert start of the host.
        OpenApiBuildTimeDocument.Register(services, documentName);

        return services;
    }
}
