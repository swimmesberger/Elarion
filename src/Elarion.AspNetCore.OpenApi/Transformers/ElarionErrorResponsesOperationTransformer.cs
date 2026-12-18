using System.Globalization;
using System.Text.Json.Nodes;
using Elarion.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Elarion.AspNetCore.OpenApi.Transformers;

/// <summary>
/// Describes each problem response of an operation by the codes its handler declares for that status (ADR-0235): the
/// schema of a status with one code fixes <c>code</c> to it and types <c>data</c> with the code's payload, and the schema
/// of a status with several codes is a <c>oneOf</c> of such members, so a client generated from the document branches on
/// <c>error.code</c> and reads <c>error.data</c> without a cast. The signal is the
/// <see cref="ElarionErrorContractMetadata"/> the generated mapping and the operation wire attach; a route mapped by hand
/// without it keeps the shared ProblemDetails schema, whose <c>code</c> and <c>data</c> stay loose.
/// </summary>
/// <remarks>
/// Each member is the response's own schema (the ProblemDetails component, or the validation problem's for <c>400</c>)
/// narrowed with <c>allOf</c>, so the standard members and <c>errors</c> stay where they are. Every route can answer
/// <c>400</c> with <c>validation</c> and <c>500</c> with <c>internal</c>, so those codes are added when the contract
/// does not list them. OpenAPI 3.0 has no <c>const</c>: there the codes of a status are an <c>enum</c> on <c>code</c>,
/// and <c>data</c> stays untyped.
/// </remarks>
internal sealed class ElarionErrorResponsesOperationTransformer(IOptionsMonitor<OpenApiOptions> options)
    : IOpenApiOperationTransformer {
    private const string ProblemContentType = "application/problem+json";

    public async Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken) {
        if (context.Description.ActionDescriptor.EndpointMetadata.OfType<ElarionErrorContractMetadata>().LastOrDefault()
                is not { } metadata
            || operation.Responses is not { } responses)
            return;

        var narrows = options.Get(context.DocumentName).OpenApiVersion
            is not (OpenApiSpecVersion.OpenApi2_0 or OpenApiSpecVersion.OpenApi3_0);
        foreach (var (status, errors) in ErrorsByStatus(metadata.Errors)) {
            if (!responses.TryGetValue(status.ToString(CultureInfo.InvariantCulture), out var response)
                || response.Content is not { } content
                || !content.TryGetValue(ProblemContentType, out var media)
                || media is not OpenApiMediaType problem
                || problem.Schema is not { } problemSchema)
                continue;

            problem.Schema = narrows
                ? await NarrowAsync(problemSchema, errors, context, cancellationToken).ConfigureAwait(false)
                : Enumerate(problemSchema, errors);
        }
    }

    // The declared errors by the status their kind answers with, each status's codes in ordinal order, with the codes
    // every route can answer whatever its handler declares.
    private static SortedDictionary<int, List<ErrorContract>> ErrorsByStatus(IReadOnlyList<ErrorContract> declared) {
        var byStatus = new SortedDictionary<int, List<ErrorContract>>();
        foreach (var error in declared.Concat([
                     new ErrorContract { Code = ErrorCodes.Validation, Kind = ErrorKind.Validation },
                     new ErrorContract { Code = ErrorCodes.Internal, Kind = ErrorKind.Internal }
                 ])) {
            var status = HttpAppErrorMapper.MapToStatusCode(error.Kind);
            if (!byStatus.TryGetValue(status, out var errors))
                byStatus[status] = errors = [];
            // A code is described once per status: the first declaration wins, and the implicit ones come last.
            if (!errors.Any(existing => string.Equals(existing.Code, error.Code, StringComparison.Ordinal)))
                errors.Add(error);
        }

        foreach (var errors in byStatus.Values)
            errors.Sort(static (a, b) => string.CompareOrdinal(a.Code, b.Code));
        return byStatus;
    }

    private static async Task<IOpenApiSchema> NarrowAsync(
        IOpenApiSchema problemSchema,
        List<ErrorContract> errors,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken) {
        var members = new List<IOpenApiSchema>(errors.Count);
        foreach (var error in errors)
            members.Add(await MemberAsync(problemSchema, error, context, cancellationToken).ConfigureAwait(false));

        return members.Count == 1 ? members[0] : new OpenApiSchema { OneOf = members };
    }

    private static async Task<OpenApiSchema> MemberAsync(
        IOpenApiSchema problemSchema,
        ErrorContract error,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken) {
        var narrowing = new OpenApiSchema {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal) {
                [HttpAppErrorMapper.CodeExtensionName] = new OpenApiSchema {
                    Type = JsonSchemaType.String,
                    Const = error.Code
                }
            },
            Required = new HashSet<string>(StringComparer.Ordinal) { HttpAppErrorMapper.CodeExtensionName }
        };
        // A validation payload travels as the standard `errors` map, never as `data` (HttpAppErrorMapper.Extensions).
        if (error.DataType is { } dataType && dataType != typeof(ValidationErrorData)) {
            narrowing.Properties[HttpAppErrorMapper.DataExtensionName] =
                await context.GetOrCreateSchemaAsync(dataType, null, cancellationToken).ConfigureAwait(false);
            narrowing.Required.Add(HttpAppErrorMapper.DataExtensionName);
        }

        var member = new OpenApiSchema { AllOf = [problemSchema, narrowing] };
        if (error.Decision is { } decision) {
            var node = new JsonObject {
                ["options"] = new JsonArray([.. decision.Options.Select(static option => (JsonNode?)JsonValue.Create(option))])
            };
            if (decision.PerItem)
                node["perItem"] = true;
            member.Extensions = new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal) {
                [ElarionOpenApiExtensionNames.Decision] = new JsonNodeExtension(node)
            };
        }

        return member;
    }

    private static OpenApiSchema Enumerate(IOpenApiSchema problemSchema, List<ErrorContract> errors) {
        return new OpenApiSchema {
            AllOf = [
                problemSchema,
                new OpenApiSchema {
                    Type = JsonSchemaType.Object,
                    Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal) {
                        [HttpAppErrorMapper.CodeExtensionName] = new OpenApiSchema {
                            Type = JsonSchemaType.String,
                            Enum = [.. errors.Select(static error => (JsonNode)JsonValue.Create(error.Code))]
                        }
                    },
                    Required = new HashSet<string>(StringComparer.Ordinal) { HttpAppErrorMapper.CodeExtensionName }
                }
            ]
        };
    }
}
