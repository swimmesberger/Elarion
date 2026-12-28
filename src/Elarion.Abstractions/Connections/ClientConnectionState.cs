using System.ComponentModel;

namespace Elarion.Abstractions.Connections;

/// <summary>
/// The atomic source of immutable snapshots for one live connection. Adapters create it with their initial
/// snapshot and expose it through <see cref="IClientConnectionSink.ConnectionState"/>; application code reads
/// <see cref="Current"/>, while the registry alone can publish a normalized or promoted replacement: it holds the
/// <see cref="Registration"/> that <see cref="TryRegister"/> gave it.
/// </summary>
public sealed class ClientConnectionState {
    private readonly Lock _gate = new();
    private ClientConnection _current;
    private Registration? _registration;

    /// <summary>Creates state for an adapter's initial connection snapshot.</summary>
    /// <param name="initial">The initial snapshot, normalized by the registry during registration.</param>
    public ClientConnectionState(ClientConnection initial) {
        ArgumentNullException.ThrowIfNull(initial);
        _current = initial;
    }

    /// <summary>The current immutable snapshot. Capture this property once at an operation boundary.</summary>
    public ClientConnection Current => Volatile.Read(ref _current);

    /// <summary>
    /// Whether the registry currently owns this connection lifecycle. Adapters and connection helpers use
    /// this to reject work that raced unregistration; only the registry changes it.
    /// </summary>
    public bool IsRegistered => Volatile.Read(ref _registration) is not null;

    /// <summary>Whether the connection is registered and still has the identity of that revision.</summary>
    /// <param name="identityRevision">The <see cref="ClientConnection.IdentityRevision"/> somebody captured.</param>
    public bool IsCurrent(long identityRevision) {
        lock (_gate) {
            return _registration is not null && _current.IdentityRevision == identityRevision;
        }
    }

    /// <summary>
    /// Registers the connection, for a registry. Whoever gets the registration alone can change the state from then on.
    /// </summary>
    /// <param name="expected">The snapshot <paramref name="normalized"/> was made from.</param>
    /// <param name="normalized">The snapshot to publish.</param>
    /// <returns>The registration, or <see langword="null"/> when the connection is registered or has another snapshot by now.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Registration? TryRegister(ClientConnection expected, ClientConnection normalized) {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(normalized);
        lock (_gate) {
            if (_registration is not null || !ReferenceEquals(_current, expected)) return null;

            _current = normalized;
            var registration = new Registration(this);
            Volatile.Write(ref _registration, registration);
            return registration;
        }
    }

    /// <summary>What a registry changes the state of a connection with that it registered.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class Registration {
        private readonly ClientConnectionState _state;

        internal Registration(ClientConnectionState state) {
            _state = state;
        }

        /// <summary>Publishes the snapshot of a connection whose identity is known now.</summary>
        /// <param name="expected">The snapshot <paramref name="updated"/> was made from.</param>
        /// <param name="updated">The snapshot to publish.</param>
        /// <returns><see langword="false"/> when the registration ended or the connection has another snapshot by now.</returns>
        public bool TryPromote(ClientConnection expected, ClientConnection updated) {
            ArgumentNullException.ThrowIfNull(expected);
            ArgumentNullException.ThrowIfNull(updated);
            lock (_state._gate) {
                if (!ReferenceEquals(_state._registration, this) || !ReferenceEquals(_state._current, expected)) return false;

                _state._current = updated;
                return true;
            }
        }

        /// <summary>Ends the registration. The last snapshot stays readable.</summary>
        public void End() {
            lock (_state._gate) {
                if (ReferenceEquals(_state._registration, this)) Volatile.Write(ref _state._registration, null);
            }
        }
    }
}
