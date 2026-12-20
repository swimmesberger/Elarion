using System.Globalization;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.Logging;

namespace Elarion.Pipeline;

/// <summary>
/// Serves a stream operation that admits its caller without a check of its own (<c>[AllowAnonymous]</c>) as an
/// <see cref="ApplicationCall"/>: its start and every step of its sequence, so what it sends in process runs on behalf of
/// the application, as for a stream operation that <see cref="StreamAuthorizationDecorator{TRequest,TItem}"/> admitted
/// (ADR-0245, FR-018). The generator attaches it in the authorization decorator's place.
/// </summary>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TItem">The item type.</typeparam>
/// <param name="inner">The next stream handler in the pipeline.</param>
public sealed class StreamApplicationCallDecorator<TRequest, TItem>(IStreamHandler<TRequest, TItem> inner)
    : IStreamHandler<TRequest, TItem> {
    /// <inheritdoc />
    public ValueTask<Result<IAsyncEnumerable<TItem>>> HandleAsync(TRequest request, CancellationToken ct) {
        return ApplicationCallStream.StartAsync(inner, request, ct);
    }
}

/// <summary>
/// Guards a stream handler that is no operation (it carries no <c>[Operation]</c>, ADR-0245): a caller that requests it
/// outside an <see cref="ApplicationCall"/> is refused before the stream starts, with the <c>forbidden</c> answer a
/// missing permission gives, as <see cref="StreamAuthorizationDecorator{TRequest,TItem}"/> refuses one; the warning, the
/// activity's outcome and the denial counter are those of
/// <see cref="ApplicationCallGuardDecorator{TRequest,TResponse}"/>. Inside an application call it runs.
/// </summary>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TItem">The item type.</typeparam>
/// <param name="inner">The next stream handler in the pipeline.</param>
/// <param name="metadata">The stream handler's compile-time facts.</param>
/// <param name="options">The authorization options, for the forbidden message; the default message without them.</param>
/// <param name="loggerFactory">Writes the warning of a refused call; none without it.</param>
public sealed class StreamApplicationCallGuardDecorator<TRequest, TItem>(
    IStreamHandler<TRequest, TItem> inner,
    StreamHandlerMetadata metadata,
    AuthorizationOptions? options = null,
    ILoggerFactory? loggerFactory = null
) : IStreamHandler<TRequest, TItem> {
    private readonly ILogger _logger = ApplicationCallGuard.Logger(loggerFactory);

    /// <inheritdoc />
    public ValueTask<Result<IAsyncEnumerable<TItem>>> HandleAsync(TRequest request, CancellationToken ct) {
        if (ApplicationCall.IsActive)
            return inner.HandleAsync(request, ct);

        ApplicationCallGuard.Refuse(_logger, metadata.HandlerType);
        var format = options?.ForbiddenMessageFormat ?? new AuthorizationOptions().ForbiddenMessageFormat;
        return ValueTask.FromResult<Result<IAsyncEnumerable<TItem>>>(AppError.Forbidden(
            string.Format(CultureInfo.InvariantCulture, format, ApplicationCallGuard.Requirement)));
    }
}

/// <summary>
/// Runs a stream as an <see cref="ApplicationCall"/>: its start, and every step of the sequence it answers, since a step
/// of an async iterator runs in the execution context of the code that enumerates, not of the one that started it, and a
/// mark set in an iterator does not survive a <c>yield</c>.
/// </summary>
internal static class ApplicationCallStream {
    public static async ValueTask<Result<IAsyncEnumerable<TItem>>> StartAsync<TRequest, TItem>(
        IStreamHandler<TRequest, TItem> inner, TRequest request, CancellationToken ct) {
        Result<IAsyncEnumerable<TItem>> start;
        using (ApplicationCall.Begin())
            start = await inner.HandleAsync(request, ct).ConfigureAwait(false);

        return start.IsSuccess ? Result<IAsyncEnumerable<TItem>>.Success(new Stream<TItem>(start.Value!)) : start;
    }

    private sealed class Stream<TItem>(IAsyncEnumerable<TItem> inner) : IAsyncEnumerable<TItem> {
        public IAsyncEnumerator<TItem> GetAsyncEnumerator(CancellationToken cancellationToken = default) {
            using (ApplicationCall.Begin())
                return new Enumerator<TItem>(inner.GetAsyncEnumerator(cancellationToken));
        }
    }

    private sealed class Enumerator<TItem>(IAsyncEnumerator<TItem> inner) : IAsyncEnumerator<TItem> {
        public TItem Current => inner.Current;

        public async ValueTask<bool> MoveNextAsync() {
            using var call = ApplicationCall.Begin();
            return await inner.MoveNextAsync().ConfigureAwait(false);
        }

        // The iterator's finally blocks run here, as a step of the stream.
        public async ValueTask DisposeAsync() {
            using var call = ApplicationCall.Begin();
            await inner.DisposeAsync().ConfigureAwait(false);
        }
    }
}
