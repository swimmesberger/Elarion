using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// Told about every command the SQL tier creates: the statements of the session surface, the generated key statements
/// and inserts. The test fixture's statement log is one (ADR-0154): it counts the same statement text run many times on
/// one session's connection, which is a query per row. Statements an EF Core context sends are not seen here.
/// </summary>
public interface ISqlCommandListener {
    /// <summary>
    /// A command was created with its text and parameters, on <see cref="DbCommand.Connection"/>, and is about to run.
    /// Called on the caller's thread; keep it cheap, never run the command and never throw.
    /// </summary>
    /// <param name="command">The command.</param>
    void OnCommand(DbCommand command);
}

/// <summary>
/// The process-wide list of <see cref="ISqlCommandListener"/>s. Empty by default, and then a created command costs one
/// field read; only diagnostics add a listener, a test fixture above all (ADR-0154).
/// </summary>
public static class SqlCommandListeners {
    private static readonly Lock Gate = new();
    private static volatile ISqlCommandListener[] _listeners = [];

    /// <summary>Adds <paramref name="listener"/> until the returned handle is disposed.</summary>
    /// <param name="listener">The listener.</param>
    /// <returns>Removes the listener when disposed.</returns>
    public static IDisposable Add(ISqlCommandListener listener) {
        ArgumentNullException.ThrowIfNull(listener);
        lock (Gate) _listeners = [.. _listeners, listener];

        return new Subscription(listener);
    }

    /// <summary>Whether any listener is added.</summary>
    internal static bool Any => _listeners.Length > 0;

    /// <summary>Tells every listener about <paramref name="command"/>.</summary>
    internal static void Notify(DbCommand command) {
        var listeners = _listeners;
        if (listeners.Length == 0) return;

        foreach (var listener in listeners) listener.OnCommand(command);
    }

    private sealed class Subscription(ISqlCommandListener listener) : IDisposable {
        private bool _disposed;

        public void Dispose() {
            lock (Gate) {
                if (_disposed) return;

                _disposed = true;
                _listeners = [.. _listeners.Where(l => !ReferenceEquals(l, listener))];
            }
        }
    }
}
