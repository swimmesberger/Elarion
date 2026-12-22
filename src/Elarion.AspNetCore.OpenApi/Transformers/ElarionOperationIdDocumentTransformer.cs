using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Elarion.AspNetCore.OpenApi.Transformers;

/// <summary>
/// Settles the operation ids of the document. An operation of the operation wire (ADR-0161) keeps its operation name,
/// dot included, as its <c>operationId</c>: the name is its URL and its identity on every transport. A query of the
/// wire is described twice in OpenAPI 3.2, under <c>query</c> and <c>post</c>; the <c>query</c> operation carries the id
/// and the <c>post</c> alternative none, as ids are unique in a document. A document of an earlier version describes
/// the query under <c>post</c> alone, with its id. A streamed file answers <c>HEAD</c> with the endpoint of its
/// <c>GET</c> (ADR-0257), which every HTTP client expects of a download: the document describes the <c>get</c> alone.
/// </summary>
/// <remarks>
/// Every other endpoint is named by the generator after the handler's fully-qualified type name (e.g.
/// <c>Billing.Invoicing.GetInvoice</c>), which OpenAPI uses verbatim as the <c>operationId</c>. For those this
/// transformer strips the namespace and a trailing <c>Handler</c>/<c>Endpoint</c> suffix (→ <c>GetInvoice</c>). It
/// runs as a document transformer so it can de-collide: if two operations would normalize to the same id, both keep
/// their original (unique) id — correctness over prettiness.
/// </remarks>
internal sealed class ElarionOperationIdDocumentTransformer(IOptionsMonitor<OpenApiOptions> options)
    : IOpenApiDocumentTransformer {
    private static readonly string[] StrippedSuffixes = ["Handler", "Endpoint"];
    private static readonly HttpMethod Query = new("QUERY");

    public Task TransformAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken) {
        if (document.Paths is null) return Task.CompletedTask;

        var wire = context.DescriptionGroups
            .SelectMany(static group => group.Items)
            .Select(static description => description.ActionDescriptor.EndpointMetadata
                .OfType<ElarionOperationEndpointMetadata>().FirstOrDefault()?.Operation)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        // A version before 3.2 has no query operation: the query is described under post alone, with its id.
        var describesQuery = options.Get(context.DocumentName).OpenApiVersion
            is not (OpenApiSpecVersion.OpenApi2_0 or OpenApiSpecVersion.OpenApi3_0 or OpenApiSpecVersion.OpenApi3_1);
        foreach (var pathItem in document.Paths.Values) {
            if (pathItem.Operations is not { } byMethod
                || !byMethod.TryGetValue(Query, out var query) || query.OperationId is not { } id || !wire.Contains(id))
                continue;

            if (!describesQuery)
                byMethod.Remove(Query);
            else if (byMethod.TryGetValue(HttpMethod.Post, out var post) && post.OperationId == id)
                post.OperationId = null;
        }

        foreach (var pathItem in document.Paths.Values)
            if (pathItem.Operations is { } byMethod
                && byMethod.TryGetValue(HttpMethod.Head, out var head) && head.OperationId is { } headId
                && byMethod.TryGetValue(HttpMethod.Get, out var get) && get.OperationId == headId)
                byMethod.Remove(HttpMethod.Head);

        var operations = document.Paths.Values
            .Where(pathItem => pathItem.Operations is not null)
            .SelectMany(pathItem => pathItem.Operations!.Values)
            .Where(operation => !string.IsNullOrEmpty(operation.OperationId) && !wire.Contains(operation.OperationId))
            .ToList();

        var candidates =
            operations.ToDictionary(operation => operation, operation => Normalize(operation.OperationId!));

        var occurrences = candidates.Values
            .GroupBy(candidate => candidate, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        foreach (var operation in operations) {
            var candidate = candidates[operation];
            if (occurrences[candidate] == 1) operation.OperationId = candidate;
        }

        return Task.CompletedTask;
    }

    private static string Normalize(string operationId) {
        var lastDot = operationId.LastIndexOf('.');
        var simple = lastDot >= 0 ? operationId[(lastDot + 1)..] : operationId;

        foreach (var suffix in StrippedSuffixes)
            if (simple.Length > suffix.Length && simple.EndsWith(suffix, StringComparison.Ordinal)) {
                simple = simple[..^suffix.Length];
                break;
            }

        return simple;
    }
}
