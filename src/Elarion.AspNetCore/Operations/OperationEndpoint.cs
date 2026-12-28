using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Serialization;
using Elarion.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.AspNetCore;

/// <summary>
/// One operation called at its own URL (ADR-0161): the body is the request DTO, the answer the response DTO with
/// <c>200</c> or <c>204</c>, and every failure a problem details body with the status of <see cref="HttpAppErrorMapper"/>.
/// The call runs in the request scope, so the current user <c>UseElarion()</c> set and the idempotency key of the
/// <c>Idempotency-Key</c> header reach the handler pipeline.
/// </summary>
internal sealed class OperationEndpoint {
    private static readonly string[] JsonContentTypes = ["application/json"];

    private readonly OperationRoute _route;
    private readonly JsonTypeInfo _requestType;
    private readonly JsonTypeInfo _responseType;
    private readonly bool _hasValue;

    internal OperationEndpoint(OperationRoute route, JsonSerializerOptions options) {
        _route = route;
        _requestType = options.GetTypeInfo(route.RequestType);
        _responseType = options.GetTypeInfo(route.ResponseType);
        _hasValue = HasValue(route.ResponseType, _responseType);
    }

    /// <summary>Whether a success answers <c>200</c> with a body; <see langword="false"/> answers <c>204</c>.</summary>
    internal bool AnswersWithBody => _hasValue;

    // An operation without a value answers 204: the framework's Unit, or a response with no member to write, as an
    // [HttpEndpoint] decides it.
    private static bool HasValue(Type responseType, JsonTypeInfo typeInfo) {
        return responseType != typeof(Abstractions.Results.Unit)
               && !(typeInfo.Kind == JsonTypeInfoKind.Object && typeInfo.Properties.Count == 0);
    }

    internal async Task InvokeAsync(HttpContext context) {
        BuildHeader.Write(context);
        // Refused before the body is read: a body that is not JSON is the shape of a cross-site form or a no-cors fetch,
        // which a browser sends without a CORS preflight and with the site's cookies.
        if (!context.Request.HasJsonContentType()) {
            await RefuseNotJsonAsync(context).ConfigureAwait(false);
            return;
        }

        var services = context.RequestServices;
        var ct = context.RequestAborted;
        try {
            SeedIdempotencyKey(context);
            // Before the body is read (ADR-0286): a caller over the limit costs neither the read nor the deserialization.
            if (await _route.AdmitAsync(services, new CallerAddress(context.Connection.RemoteIpAddress), ct)
                    .ConfigureAwait(false) is { } limited) {
                await ElarionHttpResults.ToProblem(limited).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            ElarionRequestLimits.Apply(context);
            (object? Value, AppError? Refusal) request;
            try {
                request = await ReadRequestAsync(context).ConfigureAwait(false);
            }
            catch (BadHttpRequestException exception) when (ElarionRequestLimits.IsTooLarge(exception)) {
                if (await _route.EvaluateGateAsync(services, ct).ConfigureAwait(false) is { } gateDenial)
                    await ElarionHttpResults.ToProblem(gateDenial).ExecuteAsync(context).ConfigureAwait(false);
                else
                    await ElarionRequestLimits.WriteTooLargeAsync(context).ConfigureAwait(false);
                return;
            }

            if (request.Refusal is { } refusal) {
                // A caller the operation would refuse anyway does not learn its request's shape: the authentication or
                // authorization answer comes first.
                var denial = await _route.EvaluateGateAsync(services, ct).ConfigureAwait(false);
                await ElarionHttpResults.ToProblem(denial ?? refusal).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            var result = await _route.InvokeAsync(request.Value!, services, ct).ConfigureAwait(false);
            if (!result.IsSuccess) {
                await ElarionHttpResults.ToProblem(result.Error).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            if (!_hasValue) {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(context.Response.Body, result.Value, _responseType, ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (!context.Response.HasStarted
                                          && ElarionHttpResults.IsUnexpected(
                                              context, exception, UnexpectedErrorTransports.Rpc)) {
            await ElarionHttpResults.ToUnexpectedProblem(context, exception, _route.Name, UnexpectedErrorTransports.Rpc)
                .ExecuteAsync(context).ConfigureAwait(false);
        }
        catch when (!context.Response.HasStarted) {
            // Left to the host, whose exception handler clears the header written above.
            BuildHeader.WriteAtStart(context);
            throw;
        }
    }

    private async Task<(object? Value, AppError? Refusal)> ReadRequestAsync(HttpContext context) {
        // No body counts as {}: an operation whose request has no required member may be called without one.
        if (context.Request.ContentLength == 0)
            return Deserialize(EmptyObject);

        JsonDocument document;
        try {
            document = await JsonDocument.ParseAsync(context.Request.Body, default, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (JsonException) {
            const string message = "The request body is not JSON.";
            return (null, AppError.Validation(message, data: new ValidationErrorData {
                Errors = [message], FieldErrors = new Dictionary<string, string[]> { [string.Empty] = [message] }
            }));
        }

        using (document) {
            return Deserialize(document.RootElement);
        }
    }

    private (object? Value, AppError? Refusal) Deserialize(JsonElement body) {
        try {
            if (body.Deserialize(_requestType) is { } value)
                return (value, null);

            const string message = "The request body is null; an operation takes an object.";
            return (null, AppError.Validation(message, data: new ValidationErrorData {
                Errors = [message], FieldErrors = new Dictionary<string, string[]> { [string.Empty] = [message] }
            }));
        }
        catch (JsonException exception) {
            var refusal = RequestBodyRefusal.Describe(body, _requestType, exception);
            return (null, AppError.Validation(RequestBodyRefusal.Summarize(refusal), data: refusal));
        }
    }

    // The Idempotency-Key header keys the one call of this request; the idempotency decorator reads it from the scope.
    private void SeedIdempotencyKey(HttpContext context) {
        if (!_route.Idempotent || ReadIdempotencyKey(context.Request) is not { } key)
            return;

        var dispatch = new DispatchScopeContext();
        dispatch.Set<ClaimsPrincipal>(context.User);
        dispatch.Set(new IdempotencyKey(key));
        context.RequestServices.SeedScope(dispatch);
    }

    private static string? ReadIdempotencyKey(HttpRequest request) {
        return request.Headers.TryGetValue(IdempotencyKeyNames.HttpHeader, out var value)
               && value.Count > 0 && !string.IsNullOrWhiteSpace(value[0])
            ? value[0]
            : null;
    }

    /// <summary>
    /// The endpoint for a request under the prefix that no operation's endpoint took: a name the wire does not serve
    /// answers <c>404</c>, a command called under <c>QUERY</c> answers <c>405</c>, and an operation called with a body
    /// that is not JSON answers <c>415</c> (routing set the operation's endpoint aside for its content type).
    /// </summary>
    internal static Task RefuseUnmatchedAsync(HttpContext context) {
        BuildHeader.Write(context);
        var name = context.Request.RouteValues["operation"] as string ?? string.Empty;
        var dispatcher = context.RequestServices.GetRequiredService<OperationDispatcher>();
        if (!dispatcher.TryGetRoute(name, OperationTransports.Rpc, out var route))
            return RefuseAsync(context, StatusCodes.Status404NotFound, ErrorCodes.OperationNotFound,
                $"There is no operation named '{name}'.");

        if (HttpMethods.Equals(context.Request.Method, HttpMethods.Query) && !IsQuery(route)) {
            context.Response.Headers.Allow = HttpMethods.Post;
            return RefuseAsync(context, StatusCodes.Status405MethodNotAllowed, ErrorCodes.MethodNotAllowed,
                $"The operation '{route.Name}' is a command and is called with POST.");
        }

        return RefuseNotJsonAsync(context);
    }

    /// <summary>Whether the operation is a query (an <c>IQuery</c> request), served under <c>QUERY</c> as well.</summary>
    internal static bool IsQuery(OperationRoute route) {
        return typeof(IQuery).IsAssignableFrom(route.RequestType);
    }

    private static Task RefuseNotJsonAsync(HttpContext context) {
        return RefuseAsync(context, StatusCodes.Status415UnsupportedMediaType, ErrorCodes.UnsupportedMediaType,
            "An operation is called with Content-Type: application/json.");
    }

    private static Task RefuseAsync(HttpContext context, int status, string code, string detail) {
        return Results.Problem(detail, statusCode: status,
                extensions: new Dictionary<string, object?> { [HttpAppErrorMapper.CodeExtensionName] = code })
            .ExecuteAsync(context);
    }

    private static readonly JsonElement EmptyObject = ParseEmptyObject();

    private static JsonElement ParseEmptyObject() {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    internal static IReadOnlyList<string> ContentTypes => JsonContentTypes;
}
