using Elarion.Abstractions.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Connections.Tcp;

/// <summary>
/// One connection of the TCP adapter over a stream that is open already: a pair in memory, a serial port, a tunnel. It has the
/// lifecycle of an accepted socket: TLS when the options ask for it, handshake, registration, receive loop, close.
/// </summary>
/// <example>
/// <code>
/// await TcpStreamConnection.RunAsync(port.BaseStream, handler, registry,
///     new ElarionTcpConnectionOptions { Framer = framer, Transport = "serial" }, cancellationToken: ct);
/// </code>
/// </example>
public static class TcpStreamConnection {
    /// <summary>
    /// Runs the connection until the peer ends it, it is closed or <paramref name="cancellationToken"/> is cancelled, and disposes
    /// <paramref name="stream"/>. A failure ends the connection and is logged; the task does not fail.
    /// </summary>
    /// <param name="stream">The open stream, which reads and writes at the same time.</param>
    /// <param name="handler">Makes the session of the connection.</param>
    /// <param name="registry">Where the connection registers once its handshake succeeded.</param>
    /// <param name="options">The options of the connection, with a <see cref="ElarionTcpConnectionOptions.Framer"/>.</param>
    /// <param name="defaultInvokeTimeout">How long a client call waits that sets no time; the default of <see cref="ElarionConnectionsOptions"/> without one.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="logger">Where failures of the codec are logged.</param>
    /// <param name="cancellationToken">Closes the connection as a stop of the host does.</param>
    /// <exception cref="ArgumentException">The options have no framer, or a value out of its range.</exception>
    public static Task RunAsync(Stream stream, TcpConnectionHandler handler, IClientConnectionRegistry registry,
        ElarionTcpConnectionOptions options, TimeSpan? defaultInvokeTimeout = null, TimeProvider? timeProvider = null,
        ILogger? logger = null, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);
        TcpConnectionServiceCollectionExtensions.ValidateShared(options);
        return TcpConnectionRunner.RunAsync(stream, new TcpConnectionPeer(null, null), stream, null, options, handler, registry,
            defaultInvokeTimeout ?? new ElarionConnectionsOptions().DefaultInvokeTimeout, timeProvider ?? TimeProvider.System,
            logger ?? NullLogger.Instance, cancellationToken);
    }
}
