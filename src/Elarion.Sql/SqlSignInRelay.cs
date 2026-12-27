using Elarion.Abstractions.Identity;

namespace Elarion.Sql;

/// <summary>
/// The <see cref="ISignInRelay"/> of the nodes that share one database, on its <see cref="ISqlHints"/> (spec 0141). A database
/// provider registers it beside its hints.
/// </summary>
/// <param name="hints">The hints between the nodes.</param>
public sealed class SqlSignInRelay(ISqlHints hints) : ISignInRelay {
    /// <summary>The channel of the ids.</summary>
    public const string Channel = "elarion_sign_ins";

    /// <inheritdoc />
    public void Send(string userId) {
        hints.Send(Channel, userId);
    }

    /// <inheritdoc />
    public IAsyncDisposable Listen(ISignInRelayListener listener) {
        ArgumentNullException.ThrowIfNull(listener);
        return hints.Listen(Channel, new Forward(listener));
    }

    private sealed class Forward(ISignInRelayListener listener) : ISqlHintListener {
        public void Received(string name) {
            listener.Changed(name);
        }

        public void Listening() {
            listener.Listening();
        }
    }
}
