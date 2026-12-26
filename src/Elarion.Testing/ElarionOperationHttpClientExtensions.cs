using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Elarion.Testing;

/// <summary>Calls operations of a host over HTTP, as its web UI does.</summary>
public static class ElarionOperationHttpClientExtensions {
    // With a resolver of its own: the test project of a Native AOT application has the serializer's reflection switched off.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only the annotated CallOperationAsync reads it.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Only the annotated CallOperationAsync reads it.")]
    private static JsonSerializerOptions Json => field ??= new JsonSerializerOptions(JsonSerializerDefaults.Web) {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    /// <summary>
    /// Calls an operation on the operation wire and returns the status and the JSON it answers, whatever the status is. For
    /// the client of any Elarion host: <see cref="ElarionHostProcess.Client"/>, or one of a host in the test's process.
    /// </summary>
    /// <param name="client">The client, with the host's address as its base address.</param>
    /// <param name="operation">The operation's name, for example <c>orders.place</c>.</param>
    /// <param name="input">
    /// The input, for example an anonymous object; written as JSON with camel-case names. <see langword="null"/> sends an
    /// empty object.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <param name="prefix">Where the host maps its operations.</param>
    [RequiresUnreferencedCode("The input is written as JSON by reflection.")]
    [RequiresDynamicCode("The input is written as JSON by reflection.")]
    public static async Task<ElarionOperationAnswer> CallOperationAsync(this HttpClient client, string operation,
        object? input = null, CancellationToken cancellationToken = default, string prefix = "/rpc") {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        using var content = JsonContent.Create(input ?? new object(), options: Json);
        using var answer = await client.PostAsync($"{prefix.TrimEnd('/')}/{operation}", content, cancellationToken)
            .ConfigureAwait(false);
        var text = await answer.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var isJson = text.Length > 0 && answer.Content.Headers.ContentType?.MediaType is { } type
                                     && (type.EndsWith("/json", StringComparison.OrdinalIgnoreCase)
                                         || type.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
        return new ElarionOperationAnswer {
            Status = answer.StatusCode, Text = text, Body = isJson ? JsonElement.Parse(text) : default
        };
    }
}

/// <summary>What a host answered to an operation.</summary>
public sealed record ElarionOperationAnswer {
    /// <summary>The HTTP status.</summary>
    public required HttpStatusCode Status { get; init; }

    /// <summary>The JSON of the answer or of the error; <see cref="JsonValueKind.Undefined"/> when there is none.</summary>
    public required JsonElement Body { get; init; }

    /// <summary>The answer's text, for one that is no JSON.</summary>
    public required string Text { get; init; }

    /// <summary>Takes the answer apart: <c>var (status, body) = await client.CallOperationAsync(…)</c>.</summary>
    public void Deconstruct(out HttpStatusCode status, out JsonElement body) {
        status = Status;
        body = Body;
    }
}
