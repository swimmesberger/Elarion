using System.Collections.Concurrent;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Connections;

/// <summary>
/// Ends a connection as <see cref="ClientConnectionCloseReason.Revoked"/> when the sign-in behind it no longer holds (spec
/// 0141): it enters each connection that somebody signed in on into the node's <see cref="IOpenSignIns"/>, when it registers or
/// is promoted, and takes it out when it is gone. Without <see cref="IOpenSignIns"/> no check is registered, and it does nothing.
/// </summary>
internal sealed class ClientConnectionSignIns(IServiceProvider services, ILogger<ClientConnectionSignIns>? logger = null)
    : IClientConnectionObserver {
    private readonly ILogger _logger = logger ?? NullLogger<ClientConnectionSignIns>.Instance;
    private readonly IOpenSignIns? _signIns = services.GetService<IOpenSignIns>();
    private readonly ConcurrentDictionary<string, IOpenSignIn> _open = new(StringComparer.Ordinal);

    // Not a constructor parameter: the registry asks for its observers, and this is one.
    private IClientConnectionRegistry Registry => services.GetRequiredService<IClientConnectionRegistry>();

    /// <inheritdoc />
    public async ValueTask OnConnectedAsync(IClientConnectionSink connection, CancellationToken ct = default) {
        if (_signIns is null) return;

        var current = connection.Connection;
        // Not the caller's token: a connection stays registered when its promotion is cancelled now, and would be in no list.
        var signIn = await _signIns.OpenAsync(current.Principal, $"connection {current.ConnectionId}", CancellationToken.None)
            .ConfigureAwait(false);
        if (signIn is null) {
            await CloseAsync(connection).ConfigureAwait(false);
            return;
        }

        // A connection's edges are told in order, so the entry of the anonymous connection it was is there by now.
        if (_open.TryRemove(current.ConnectionId, out var previous)) previous.Dispose();
        _open[current.ConnectionId] = signIn;
        signIn.Ended.Register(() => _ = CloseAsync(connection));
    }

    /// <inheritdoc />
    public ValueTask OnDisconnectedAsync(ClientConnection connection, ClientConnectionEnd end,
        CancellationToken ct = default) {
        if (_open.TryRemove(connection.ConnectionId, out var signIn)) signIn.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask OnIdentityPromotedAsync(ClientConnection previous, ClientConnection current,
        CancellationToken ct = default) {
        return Registry.TryGet(current.ConnectionId, out var connection)
            ? OnConnectedAsync(connection, ct)
            : ValueTask.CompletedTask;
    }

    private async Task CloseAsync(IClientConnectionSink connection) {
        try {
            // No caller's token: once decided, the connection ends.
            await connection.CloseAsync(ClientConnectionCloseReason.Revoked, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) {
            _logger.LogWarning(ex, "Closing connection {ConnectionId} failed after its sign-in ended.",
                connection.Connection.ConnectionId);
        }
    }
}
