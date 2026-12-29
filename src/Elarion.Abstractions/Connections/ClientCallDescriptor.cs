using System.ComponentModel;

namespace Elarion.Abstractions.Connections;

/// <summary>
/// One client call the application declares. The generated registration of a module adds it for each record marked with
/// <see cref="ClientCallAttribute"/>; application code does not.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class ClientCallDescriptor {
    private protected ClientCallDescriptor() { }

    /// <summary>The name the client knows the call by.</summary>
    public required string Name { get; init; }

    /// <summary>How long a caller waits that sets no time of its own.</summary>
    public required TimeSpan Timeout { get; init; }

    /// <summary>The record with the arguments.</summary>
    public abstract Type CallType { get; }

    /// <summary>What the client answers.</summary>
    public abstract Type ResultType { get; }

    /// <summary>
    /// Invokes the call on a connection in its declared types, so that a codec may write any encoding and not only JSON.
    /// </summary>
    public abstract ValueTask<object?> InvokeAsync(
        IClientConnectionSink connection, object call, ClientInvokeOptions options, CancellationToken cancellationToken);
}

/// <summary>A <see cref="ClientCallDescriptor"/> with the types of its call.</summary>
/// <typeparam name="TCall">The record with the arguments.</typeparam>
/// <typeparam name="TResult">What the client answers.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ClientCallDescriptor<TCall, TResult> : ClientCallDescriptor where TCall : class, IClientCall<TResult> {
    /// <inheritdoc />
    public override Type CallType => typeof(TCall);

    /// <inheritdoc />
    public override Type ResultType => typeof(TResult);

    /// <inheritdoc />
    public override async ValueTask<object?> InvokeAsync(
        IClientConnectionSink connection, object call, ClientInvokeOptions options, CancellationToken cancellationToken) {
        return await connection.InvokeAsync<TCall, TResult>(Name, (TCall)call, options, cancellationToken)
            .ConfigureAwait(false);
    }
}
