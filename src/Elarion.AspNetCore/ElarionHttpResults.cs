using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using Elarion;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.AspNetCore;

/// <summary>
/// Translates an Elarion <see cref="Result{T}"/> into an ASP.NET Core <see cref="IResult"/>: success values
/// become <c>200 OK</c> (or <c>204 No Content</c>, or <c>201 Created</c> for an
/// <see cref="ElarionCreated{T}"/> envelope), and an <see cref="AppError"/> becomes an RFC 7807
/// ProblemDetails response whose status code comes from <see cref="HttpAppErrorMapper"/>.
/// </summary>
/// <remarks>
/// These helpers are invoked by the code emitted by <c>Elarion.Generators.AppModuleDiscoveryGenerator</c>; they
/// are public so the generated endpoint lambdas can call them. Validation failures carrying
/// <see cref="ValidationErrorData"/> are surfaced through the standard ProblemDetails <c>errors</c> map.
/// <para>
/// A successful value is written with <see cref="TypedResults.Ok{TValue}(TValue)"/>, so it serializes through the
/// minimal-API <c>Microsoft.AspNetCore.Http.Json</c> options. Call
/// <see cref="ElarionHttpJsonServiceCollectionExtensions.AddElarionHttpJson"/> (which
/// <c>AddElarionOpenApi</c> also does) to align those options with the canonical
/// <c>IElarionJsonSerialization</c> configuration, so REST output matches the JSON-RPC/MCP transports for the
/// same DTO and resolves through the source-generated contexts with reflection off. The same call registers
/// ASP.NET's ProblemDetails services, whose source-generated <c>ProblemDetailsJsonContext</c> is what lets the
/// <see cref="ToProblem"/> error legs serialize with reflection off.
/// </para>
/// </remarks>
public static class ElarionHttpResults {
    /// <summary>Returns <c>200 OK</c> with <paramref name="result"/>'s value on success, otherwise a ProblemDetails failure.</summary>
    public static IResult ToResult<T>(Result<T> result) {
        return result.IsSuccess ? TypedResults.Ok(result.Value) : ToProblem(result.Error);
    }

    /// <summary>
    /// Returns <c>204 No Content</c> on success, otherwise a ProblemDetails failure: the answer of a command that answers
    /// nothing, as <c>IOperationSender.SendAsync(command, ct)</c> returns it for a plain <see cref="ICommand"/>.
    /// </summary>
    public static IResult ToResult(Result result) {
        return result.IsSuccess ? TypedResults.NoContent() : ToProblem(result.Error);
    }

    /// <summary>Returns <c>204 No Content</c> on success, otherwise a ProblemDetails failure. Used when the response type is empty.</summary>
    public static IResult ToNoContentResult<T>(Result<T> result) {
        return result.IsSuccess ? TypedResults.NoContent() : ToProblem(result.Error);
    }

    /// <summary>
    /// Returns <c>201 Created</c> with the envelope's inner value as the body (and its
    /// <see cref="ElarionCreated{T}.Location"/> as the <c>Location</c> header when set) on success, otherwise a
    /// ProblemDetails failure. Used when the handler's response type is <see cref="ElarionCreated{T}"/> — the
    /// envelope is peeled here, so it never appears on the wire.
    /// </summary>
    public static IResult ToCreatedResult<T>(Result<ElarionCreated<T>> result) {
        if (!result.IsSuccess) return ToProblem(result.Error);

        var created = result.Value;
        return TypedResults.Created(created.Location, created.Value);
    }

    /// <summary>
    /// Returns the file content of a successful <see cref="ElarionFile"/> result as a real file response (the
    /// payload's bytes with its content type, and a <c>Content-Disposition: attachment</c> download name when
    /// set), otherwise a ProblemDetails failure. Used when the handler's response type is <see cref="ElarionFile"/>.
    /// </summary>
    /// <remarks>
    /// The response carries <c>X-Content-Type-Options: nosniff</c>, like every file response of the framework: the
    /// browser takes the declared content type and never sniffs the bytes into a type it renders. It carries the file's
    /// <see cref="ElarionFile.CacheControl"/> when one is set.
    /// </remarks>
    public static IResult ToFileResult(Result<ElarionFile> result) {
        if (!result.IsSuccess) return ToProblem(result.Error);

        var file = result.Value;
        return new ElarionFileHttpResult(TypedResults.Bytes(file.Bytes, file.ContentType, file.FileName), file.CacheControl);
    }

    /// <summary>
    /// Streams the content of a successful <see cref="ElarionStreamedFile"/> result to the response body, otherwise a
    /// ProblemDetails failure. Used when the handler's response type is <see cref="ElarionStreamedFile"/>.
    /// </summary>
    /// <remarks>
    /// The response states the file's <c>Content-Disposition</c> (attachment or inline, with its file name), its
    /// <c>ETag</c>, <c>Last-Modified</c> and <c>Cache-Control</c> when set, and <c>X-Content-Type-Options:
    /// nosniff</c>; a matching <c>If-None-Match</c> or <c>If-Modified-Since</c> answers <c>304</c> without writing the
    /// content. A <see cref="ElarionStreamedFile.FromRanges"/> file, and a seekable stream whose file states an entity tag
    /// or a modification time, answers one byte <c>Range</c> with <c>206</c>. Map the endpoint for <c>HEAD</c> as well as
    /// <c>GET</c>: it answers the headers alone. The file is disposed with the response. A failure after the first byte
    /// aborts the connection, so the client never mistakes a truncated file for a complete one.
    /// </remarks>
    public static IResult ToStreamedFileResult(Result<ElarionStreamedFile> result) {
        return result.IsSuccess ? new ElarionStreamedFileHttpResult(result.Value) : ToProblem(result.Error);
    }

    /// <summary>
    /// Returns a lazy SSE result for a request-driven <see cref="IStreamHandler{TRequest,TItem}"/>. Bind the
    /// request with a direct minimal-API <c>MapGet</c> lambda in the host compilation, where ASP.NET Core owns
    /// route and query binding. The decorated stream is started only when ASP.NET executes this result; startup
    /// failures remain normal ProblemDetails responses, and an accepted invocation owns its scope until
    /// enumeration completes, faults, or is cancelled.
    /// </summary>
    /// <typeparam name="TRequest">The handler request type.</typeparam>
    /// <typeparam name="TItem">The streamed item type, present in a canonical source-generated JSON context.</typeparam>
    /// <param name="request">The request passed to the generated stream-handler pipeline.</param>
    public static IResult ToStreamResult<TRequest, TItem>(TRequest request)
        where TRequest : notnull {
        return new StreamHandlerSseResult<TRequest, TItem>(request, SseKeepAlive.Event);
    }

    /// <summary>
    /// Returns a lazy SSE result for a request-driven <see cref="IStreamHandler{TRequest,TItem}"/>, as
    /// <see cref="ToStreamResult{TRequest,TItem}(TRequest)"/> does, with the keep-alive written in the style
    /// <paramref name="keepAlive"/> names.
    /// </summary>
    /// <remarks>
    /// <see cref="SseKeepAlive.Comment"/> is for a stream whose clients parse every event's data, a protocol such as
    /// AG-UI: each item is one <c>data:</c> frame with no event name, and the keep-alive is an SSE comment, which every
    /// parser skips.
    /// </remarks>
    /// <typeparam name="TRequest">The handler request type.</typeparam>
    /// <typeparam name="TItem">The streamed item type, present in a canonical source-generated JSON context.</typeparam>
    /// <param name="request">The request passed to the generated stream-handler pipeline.</param>
    /// <param name="keepAlive">How the stream keeps an idle connection open.</param>
    public static IResult ToStreamResult<TRequest, TItem>(TRequest request, SseKeepAlive keepAlive)
        where TRequest : notnull {
        return new StreamHandlerSseResult<TRequest, TItem>(request, keepAlive);
    }

    /// <summary>
    /// Returns a lazy SSE result for a stream handler that reads a journal (<see cref="IJournalReader{T}"/>, ADR-0275). Each
    /// value is an event whose <c>id:</c> is its number, so a browser that reconnects, to whatever node, goes on behind the
    /// last one it got.
    /// </summary>
    /// <remarks>
    /// An item without a value is an event <c>elarion.keepAlive</c> with an id. When the position is lost the answer is a 409,
    /// after which <c>EventSource</c> does not try again by itself: load the state and open a new one.
    /// </remarks>
    /// <example>
    /// <code>
    /// endpoints.MapGet("orders/{orderId}/stream", static (Guid orderId) =>
    ///     ElarionHttpResults.ToJournalStreamResult&lt;WatchOrder.Query, OrderUpdate&gt;(after => new(orderId, after)));
    /// </code>
    /// </example>
    /// <typeparam name="TRequest">The handler request type.</typeparam>
    /// <typeparam name="TItem">What an item's value is, present in a canonical source-generated JSON context.</typeparam>
    /// <param name="request">
    /// Makes the request from the position the caller reached: its <c>Last-Event-ID</c> header, or its query value
    /// <c>after</c>, or <see langword="null"/>.
    /// </param>
    public static IResult ToJournalStreamResult<TRequest, TItem>(Func<long?, TRequest> request)
        where TRequest : notnull
        where TItem : class {
        ArgumentNullException.ThrowIfNull(request);
        return new JournalStreamSseResult<TRequest, TItem>(request);
    }

    /// <summary>Converts an <see cref="AppError"/> into an RFC 7807 ProblemDetails <see cref="IResult"/>.</summary>
    public static IResult ToProblem(AppError error) {
        var statusCode = HttpAppErrorMapper.MapToStatusCode(error.Kind);

        if (error is { Kind: ErrorKind.Validation, Data: ValidationErrorData validation }) {
            // Field-keyed errors surface under their wire-named field paths; a flat message list (no field
            // structure) falls back to the empty, non-field-specific key.
            var errors = validation.FieldErrors is { } fieldErrors
                ? new Dictionary<string, string[]>(fieldErrors)
                : new Dictionary<string, string[]> { [string.Empty] = [.. validation.Errors] };
            return Results.ValidationProblem(
                errors, error.Message, statusCode: statusCode, extensions: HttpAppErrorMapper.Extensions(error));
        }

        // Leave the title null so ASP.NET fills the canonical reason phrase for the status code.
        var problem = Results.Problem(
            error.Message, statusCode: statusCode, extensions: HttpAppErrorMapper.Extensions(error));
        return error is { Kind: ErrorKind.RateLimited, Data: RateLimitedData { RetryAfterSeconds: { } seconds } }
            ? new RetryLaterHttpResult(problem, seconds)
            : problem;
    }

    // A problem that says when to come back: the seconds are in the body's data and in the header every client knows.
    private sealed class RetryLaterHttpResult(IResult problem, int seconds) : IResult, IStatusCodeHttpResult {
        public int? StatusCode => StatusCodes.Status429TooManyRequests;

        public Task ExecuteAsync(HttpContext httpContext) {
            httpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            return problem.ExecuteAsync(httpContext);
        }
    }

    /// <summary>
    /// Whether a generated endpoint answers <paramref name="exception"/> itself — everything except the cancellation of
    /// an aborted request, which is the client leaving, not a server failure, and gets no response, and an exception
    /// <see cref="UnexpectedErrorOptions.LeaveToHost"/> hands to the host's exception handling. Used as the catch's
    /// filter, so an exception left to the host propagates with its stack intact.
    /// </summary>
    public static bool IsUnexpected(HttpContext context, Exception exception) {
        return IsUnexpected(context, exception, UnexpectedErrorTransports.Http);
    }

    internal static bool IsUnexpected(HttpContext context, Exception exception, string transport) {
        ArgumentNullException.ThrowIfNull(context);
        if (exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested) return false;

        return !UnexpectedErrorOptions.LeavesToHost(new UnexpectedErrorContext {
            Exception = exception,
            Transport = transport,
            Operation = context.GetEndpoint()?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName,
            Services = context.RequestServices
        });
    }

    /// <summary>
    /// The <c>500</c> ProblemDetails a generated <c>[HttpEndpoint]</c> answers for an exception that escaped the
    /// handler pipeline: the <see cref="UnexpectedErrorOptions"/> message as <c>detail</c>, the code
    /// <see cref="ErrorCodes.Internal"/> and the support reference as the <c>reference</c> member — the same answer
    /// the JSON-RPC and MCP transports give. The exception is logged at error level with the reference and recorded
    /// on the current activity; it does not reach the host's exception-handling middleware unless
    /// <see cref="UnexpectedErrorOptions.LeaveToHost"/> says so.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="exception">The exception the endpoint caught.</param>
    /// <param name="operation">The endpoint name, passed to the options hooks and the log.</param>
    public static IResult ToUnexpectedProblem(HttpContext context, Exception exception, string operation) {
        return ToUnexpectedProblem(context, exception, operation, UnexpectedErrorTransports.Http);
    }

    internal static IResult ToUnexpectedProblem(
        HttpContext context, Exception exception, string operation, string transport) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(exception);

        var unexpected = UnexpectedErrorOptions.Describe(new UnexpectedErrorContext {
            Exception = exception, Transport = transport, Operation = operation,
            Services = context.RequestServices
        });
        context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(UnexpectedErrorLoggerCategory)
            .LogError(exception, "Unhandled exception in HTTP endpoint {Endpoint} (reference {ErrorReference})",
                operation, unexpected.Reference);
        if (Activity.Current is { } activity) {
            activity.AddException(exception);
            activity.SetTag("elarion.error.reference", unexpected.Reference);
        }

        var extensions = new Dictionary<string, object?> { [HttpAppErrorMapper.CodeExtensionName] = ErrorCodes.Internal };
        if (unexpected.Reference is { } reference) extensions[HttpAppErrorMapper.ReferenceExtensionName] = reference;

        return Results.Problem(unexpected.Message, statusCode: StatusCodes.Status500InternalServerError,
            extensions: extensions);
    }

    private const string UnexpectedErrorLoggerCategory = "Elarion.AspNetCore.HttpEndpoints";

    /// <summary>
    /// Adds the ProblemDetails response metadata (for OpenAPI) of the statuses <paramref name="errors"/> map to, with
    /// <c>400</c> (validation) and <c>500</c>, and the contract itself as <see cref="ElarionErrorContractMetadata"/>, so
    /// the OpenAPI document describes each status by the codes declared for it (ADR-0235). The generated
    /// <c>[HttpEndpoint]</c> mapping and the operation wire call it with the handler's error contract.
    /// </summary>
    /// <remarks>
    /// Generic over the builder because the generated <c>[HttpEndpoint]</c> registrations use the AOT-safe
    /// <c>Map*(string, RequestDelegate)</c> overloads, which return <see cref="IEndpointConventionBuilder"/>
    /// rather than <see cref="RouteHandlerBuilder"/> (ADR-0071).
    /// </remarks>
    /// <param name="builder">The endpoint.</param>
    /// <param name="errors">The handler's declared errors (<see cref="OperationRoute.Errors"/>).</param>
    public static TBuilder ProducesElarionErrors<TBuilder>(this TBuilder builder, IReadOnlyList<ErrorContract> errors)
        where TBuilder : IEndpointConventionBuilder {
        ArgumentNullException.ThrowIfNull(errors);
        // Every route that binds a request can answer 400 with `validation`, and every route 500 with `internal`, whatever
        // its handler declares; the other statuses are the ones its declared kinds map to (ADR-0235).
        builder.WithMetadata(new ElarionErrorContractMetadata(errors)).ProducesValidationProblem();
        foreach (var status in errors
                     .Select(static error => HttpAppErrorMapper.MapToStatusCode(error.Kind))
                     .Where(static status => status is not (StatusCodes.Status400BadRequest
                         or StatusCodes.Status500InternalServerError))
                     .Distinct()
                     .Order())
            builder.ProducesProblem(status);

        return builder.ProducesProblem(StatusCodes.Status500InternalServerError);
    }

    /// <summary>
    /// Adds the ProblemDetails response metadata (for OpenAPI) covering every status code an Elarion handler
    /// failure can produce: 400 validation, 401, 403, 404, 409, 422, 429, and 500. For a route mapped by hand, whose
    /// errors are not declared; a route that knows its handler's error contract uses the overload that takes it.
    /// </summary>
    public static TBuilder ProducesElarionErrors<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder {
        return builder
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status500InternalServerError);
    }

    /// <summary>
    /// Limits the request body of the endpoint to <paramref name="maxBytes"/>, as the generated mapping of a handler with
    /// <see cref="RequestLimitsAttribute"/> does, and documents the <c>413</c> answer.
    /// </summary>
    public static TBuilder LimitElarionRequestBody<TBuilder>(this TBuilder builder, long maxBytes)
        where TBuilder : IEndpointConventionBuilder {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        return builder
            .WithMetadata(new ElarionRequestLimitMetadata(maxBytes))
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);
    }

    private sealed class StreamHandlerSseResult<TRequest, TItem>(TRequest request, SseKeepAlive keepAlive) : IResult
        where TRequest : notnull {
        public Task ExecuteAsync(HttpContext context) {
            return StreamAsync<TRequest, TItem>(context, request, async items => {
                var typeInfo = context.RequestServices.GetRequiredService<IElarionJsonSerialization>().GetTypeInfo<TItem>();
                if (keepAlive is SseKeepAlive.Comment)
                    await StreamEndpointRouteBuilderExtensions.WriteHandlerStreamWithCommentsAsync(
                        context, items, typeInfo, TimeOf(context), context.RequestAborted).ConfigureAwait(false);
                else
                    await StreamEndpointRouteBuilderExtensions.CreateHandlerStreamResult(
                            items, typeInfo, TimeOf(context), context.RequestAborted)
                        .ExecuteAsync(context)
                        .ConfigureAwait(false);
            });
        }
    }

    private sealed class JournalStreamSseResult<TRequest, TItem>(Func<long?, TRequest> request) : IResult
        where TRequest : notnull
        where TItem : class {
        public Task ExecuteAsync(HttpContext context) {
            // A position that cannot be read must not become a start at the end, which would skip entries silently.
            if (!StreamEndpointRouteBuilderExtensions.TryReadResumePoint(context.Request, out var after))
                return ToProblem(AppError.Validation("The position of the stream is no number.")).ExecuteAsync(context);

            return StreamAsync<TRequest, JournalItem<TItem>>(context, request(after), items => {
                var typeInfo = context.RequestServices.GetRequiredService<IElarionJsonSerialization>().GetTypeInfo<TItem>();
                return StreamEndpointRouteBuilderExtensions.CreateJournalStreamResult(items, typeInfo, TimeOf(context), context.RequestAborted)
                    .ExecuteAsync(context);
            });
        }
    }

    private static TimeProvider TimeOf(HttpContext context) {
        return context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
    }

    private static async Task StreamAsync<TRequest, TItem>(HttpContext context, TRequest request, Func<IAsyncEnumerable<TItem>, Task> write)
        where TRequest : notnull {
        var dispatch = new DispatchScopeContext();
        dispatch.Set<ClaimsPrincipal>(context.User);
        dispatch.Set(new CallerAddress(context.Connection.RemoteIpAddress));
        dispatch.SetCacheFreshness(context.Request);
        var started = await StreamOperationInvoker.InvokeAsync<TRequest, TItem>(
            context.RequestServices, request, dispatch, context.RequestAborted).ConfigureAwait(false);
        if (!started.IsSuccess) {
            await ToProblem(started.Error).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await using var invocation = started.Value;
        // At once, also while a write waits for a client that does not read. The client must see a broken stream and not a
        // complete one (spec 0141, FR-004).
        await using var ending = invocation.SignInEnded.Register(context.Abort);
        try {
            await write(invocation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) {
            // Browser disconnects are normal termination; disposing the result releases the stream scope.
        }
        catch (SignInEndedException) {
            // Logged where the check said so.
            context.Abort();
        }
        catch (Exception ex) {
            // SSE cannot change to an HTTP problem once items have been written. Abort to make the terminal
            // fault visible to the client instead of falsely signalling a clean completion.
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Elarion.AspNetCore.Streams")
                .LogError(ex, "The stream of '{Request}' failed; its connection is closed.", typeof(TRequest).Name);
            context.Abort();
        }
    }
}

/// <summary>How an SSE stream keeps an idle connection open.</summary>
public enum SseKeepAlive {
    /// <summary>
    /// An event named <c>elarion.keepAlive</c> with empty data, every 15 seconds; Elarion's streams and client events
    /// use it, and a client may listen for it.
    /// </summary>
    Event,

    /// <summary>
    /// An SSE comment (<c>: keep-alive</c>) every 15 seconds, which every SSE parser skips; items are <c>data:</c>
    /// frames without an event name. For a stream whose clients parse every frame, such as an AG-UI run.
    /// </summary>
    Comment
}
