using System.Security.Claims;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Results;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion;

/// <summary>Creates a dispatch scope for a request-driven stream and keeps it alive for enumeration.</summary>
public static class StreamOperationInvoker {
    /// <summary>
    /// Starts a stream operation through its way in, <see cref="IStreamOperation{TRequest,TItem}"/> (ADR-0246), which
    /// checks who may call, in a fresh seeded scope. A rejected startup disposes the scope before
    /// returning; an accepted invocation owns it until enumeration ends or <see cref="StreamOperationInvocation{TItem}.DisposeAsync"/> is called.
    /// </summary>
    /// <remarks>
    /// The stream ends with the sign-in of the <see cref="ClaimsPrincipal"/> in <paramref name="context"/> (spec 0141): one
    /// whose sign-in no longer holds is refused as unauthorized before the handler runs, and one whose sign-in ends later
    /// gets a <see cref="SignInEndedException"/> from the enumeration.
    /// </remarks>
    public static async ValueTask<Result<StreamOperationInvocation<TItem>>> InvokeAsync<TRequest, TItem>(
        IServiceProvider rootProvider,
        TRequest request,
        DispatchScopeContext? context = null,
        CancellationToken ct = default)
        where TRequest : notnull {
        ArgumentNullException.ThrowIfNull(rootProvider);

        IOpenSignIn? signIn = null;
        if (context is not null && context.TryGet<ClaimsPrincipal>(out var caller) && caller is not null
            && rootProvider.GetService<IOpenSignIns>() is { } signIns) {
            signIn = await signIns.OpenAsync(caller, "stream " + typeof(TRequest).Name, ct).ConfigureAwait(false);
            if (signIn is null) return AppError.Unauthorized(SignInEnded);
        }

        DispatchScopeLease? scope = null;
        try {
            // A transport is always a caller's entry (ADR-0245): it calls the way in, which checks who may call.
            scope = new DispatchScopeLease(rootProvider.CreateDispatchScope(context), signIn);
            var operation = scope.ServiceProvider.GetRequiredService<IStreamOperation<TRequest, TItem>>();
            var start = await operation.HandleAsync(request, ct).ConfigureAwait(false);
            if (!start.IsSuccess) {
                await scope.DisposeAsync().ConfigureAwait(false);
                return start.Error!;
            }

            return new StreamOperationInvocation<TItem>(start.Value!, scope, signIn?.Ended ?? CancellationToken.None);
        }
        catch {
            if (scope is null) signIn?.Dispose();
            else await scope.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>What a caller is told whose sign-in no longer holds.</summary>
    internal const string SignInEnded = "The sign-in is no longer valid.";

    /// <summary>
    /// Fully inferred stream start for requests implementing the self-typed marker
    /// <see cref="IStreamRequest{TSelf, TItem}"/>: both generic arguments are inferred from
    /// <paramref name="request"/>. Dispatches through the same typed resolution as
    /// <see cref="InvokeAsync{TRequest, TItem}(IServiceProvider, TRequest, DispatchScopeContext?, CancellationToken)"/>.
    /// </summary>
    public static ValueTask<Result<StreamOperationInvocation<TItem>>> InvokeAsync<TRequest, TItem>(
        IServiceProvider rootProvider,
        IStreamRequest<TRequest, TItem> request,
        DispatchScopeContext? context = null,
        CancellationToken ct = default)
        where TRequest : notnull, IStreamRequest<TRequest, TItem> {
        ArgumentNullException.ThrowIfNull(request);

        return InvokeAsync<TRequest, TItem>(rootProvider, (TRequest)request, context, ct);
    }
}

/// <summary>
/// An accepted stream plus the dispatch scope that owns its scoped services. Enumerating to any terminal state
/// disposes the scope exactly once; callers that never enumerate must dispose this lease explicitly.
/// </summary>
public sealed class StreamOperationInvocation<TItem> : IAsyncEnumerable<TItem>, IAsyncDisposable {
    private readonly IAsyncEnumerable<TItem> _stream;
    private readonly DispatchScopeLease _scope;
    private readonly object _gate = new();
    private int _state; // 0 = available, 1 = enumerating, 2 = disposal requested
    private Task? _disposeTask;
    private TaskCompletionSource? _enumerationCompletion;

    internal StreamOperationInvocation(IAsyncEnumerable<TItem> stream, DispatchScopeLease scope,
        CancellationToken signInEnded) {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _scope = scope;
        SignInEnded = signInEnded;
    }

    /// <summary>
    /// Cancelled when the caller's sign-in no longer holds. The enumeration then throws; a transport whose answer can also
    /// stand still, such as one that waits for a slow client, ends that answer with this.
    /// </summary>
    public CancellationToken SignInEnded { get; }

    /// <summary>What the enumeration throws when the sign-in ended, for a transport with an exception of its own.</summary>
    internal Func<Exception> SignInEndedFailure { get; set; } = static () => new SignInEndedException();

    /// <inheritdoc />
    public IAsyncEnumerator<TItem> GetAsyncEnumerator(CancellationToken cancellationToken = default) {
        IAsyncEnumerator<TItem> inner;
        CancellationTokenSource? either = null;
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_state == 2, this);
            if (_state != 0)
                throw new InvalidOperationException("A stream handler invocation can only be enumerated once.");
            _state = 1;
            try {
                if (SignInEnded.CanBeCanceled) {
                    either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, SignInEnded);
                    cancellationToken = either.Token;
                }

                inner = _stream.GetAsyncEnumerator(cancellationToken);
            }
            catch {
                either?.Dispose();
                _state = 2;
                _disposeTask = _scope.DisposeAsync().AsTask();
                throw;
            }
        }

        return new Enumerator(this, inner, either);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() {
        Task disposal;
        lock (_gate) {
            if (_state == 0) {
                _state = 2;
                (_stream as IStreamInvocationObservation)?.Abandon();
                disposal = _disposeTask ??= _scope.DisposeAsync().AsTask();
            }
            else if (_state == 1) {
                _state = 2;
                disposal = (_enumerationCompletion ??=
                    new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            else if (_disposeTask is not null) {
                disposal = _disposeTask;
            }
            else {
                disposal = (_enumerationCompletion ??=
                    new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
        }

        await disposal.ConfigureAwait(false);
    }

    private async ValueTask CompleteEnumerationAsync() {
        Task disposal;
        TaskCompletionSource? completion;
        lock (_gate) {
            _state = 2;
            disposal = _disposeTask ??= _scope.DisposeAsync().AsTask();
            completion = _enumerationCompletion;
        }

        try {
            await disposal.ConfigureAwait(false);
            completion?.TrySetResult();
        }
        catch (Exception exception) {
            completion?.TrySetException(exception);
            throw;
        }
    }

    // The token source joins the caller's token with the end of the sign-in.
    private sealed class Enumerator(StreamOperationInvocation<TItem> owner, IAsyncEnumerator<TItem> inner,
        CancellationTokenSource? either) : IAsyncEnumerator<TItem> {
        private int _completed;

        public TItem Current => inner.Current;

        public async ValueTask<bool> MoveNextAsync() {
            try {
                var moved = await inner.MoveNextAsync().ConfigureAwait(false);
                // Whether the handler looked at its token or had one more item, or ended because of it.
                if (owner.SignInEnded.IsCancellationRequested) throw owner.SignInEndedFailure();
                if (!moved)
                    await FinishAsync().ConfigureAwait(false);
                return moved;
            }
            catch (OperationCanceledException) when (owner.SignInEnded.IsCancellationRequested) {
                await FinishAsync().ConfigureAwait(false);
                throw owner.SignInEndedFailure();
            }
            catch {
                await FinishAsync().ConfigureAwait(false);
                throw;
            }
        }

        public ValueTask DisposeAsync() {
            return FinishAsync();
        }

        // The iterator may use scoped services in its finally block. Its cleanup therefore has to finish before
        // releasing the dispatch scope, regardless of whether enumeration ended normally, faulted, or cancelled.
        // This also makes an external invocation.DisposeAsync wait for one exact terminal cleanup path.
        private async ValueTask FinishAsync() {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
                return;

            // The iterator's finally blocks run here, as a step of the stream.
            try {
                await inner.DisposeAsync().ConfigureAwait(false);
            }
            finally {
                either?.Dispose();
                await owner.CompleteEnumerationAsync().ConfigureAwait(false);
            }
        }
    }
}

internal sealed class DispatchScopeLease(AsyncServiceScope scope, IOpenSignIn? signIn = null) : IAsyncDisposable {
    private readonly object _gate = new();
    private Task? _disposeTask;

    public IServiceProvider ServiceProvider => scope.ServiceProvider;

    public ValueTask DisposeAsync() {
        Task disposal;
        lock (_gate) {
            disposal = _disposeTask ??= DisposeCoreAsync();
        }

        return new ValueTask(disposal);
    }

    private async Task DisposeCoreAsync() {
        signIn?.Dispose();
        await scope.DisposeAsync().ConfigureAwait(false);
    }
}
