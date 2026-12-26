using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Elarion.Testing.PostgreSql;

/// <summary>
/// A relay in front of a PostgreSQL server that a test can cut, freeze and restore, to see what the application does while its
/// database is down or hangs. The application gets <see cref="ConnectionString"/> instead of the database's own; other tests on
/// the same server notice nothing.
/// </summary>
/// <example>
/// <code>
/// await using var relay = new PostgreSqlTestRelay(database.ConnectionString);
/// // … start the application with relay.ConnectionString …
/// relay.Cut();
/// await host.WaitForHealthAsync(HttpStatusCode.ServiceUnavailable, cancellationToken);
/// relay.Restore();
/// await host.WaitForHealthAsync(cancellationToken);
/// </code>
/// </example>
public sealed class PostgreSqlTestRelay : IAsyncDisposable {
    private readonly Lock _lock = new();
    private readonly string _host;
    private readonly int _databasePort;
    private readonly int _port;
    private readonly HashSet<TcpClient> _connections = [];
    private readonly HashSet<Task> _work = [];
    private TcpListener? _listener;

    // Completed while bytes may pass.
    private TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Starts a relay in front of the server <paramref name="connectionString"/> names.</summary>
    /// <param name="connectionString">The database's connection string: one host, reached over TCP.</param>
    /// <exception cref="ArgumentException">It names several hosts, or a socket file.</exception>
    public PostgreSqlTestRelay(string connectionString) {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var database = new NpgsqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrEmpty(database.Host) || database.Host.Contains(',') || database.Host[0] is '/' or '@')
            throw new ArgumentException("The relay needs a connection string with one host, reached over TCP.",
                nameof(connectionString));

        // A port in the host's name wins over the setting, as in Npgsql.
        (_host, _databasePort) = database.Host.Split(':') is [var name, var port]
            ? (name, int.Parse(port, System.Globalization.CultureInfo.InvariantCulture))
            : (database.Host, database.Port);
        _open.SetResult();
        _port = Listen(0);
        database.Host = "127.0.0.1";
        database.Port = _port;
        ConnectionString = database.ConnectionString;
    }

    /// <summary>The connection string that leads through the relay.</summary>
    public string ConnectionString { get; }

    /// <summary>The database is down: open connections break, and new ones are refused.</summary>
    public void Cut() {
        TcpClient[] connections;
        lock (_lock) {
            _listener?.Dispose();
            _listener = null;
            connections = [.. _connections];
            _connections.Clear();
        }

        foreach (var connection in connections) connection.Dispose();
        // What a frozen connection still held goes nowhere now.
        Volatile.Read(ref _open).TrySetResult();
    }

    /// <summary>
    /// The database hangs: connections stay open and new ones are accepted, and no byte passes until <see cref="Restore"/>.
    /// </summary>
    public void Freeze() {
        lock (_lock) {
            if (_open.Task.IsCompleted)
                Volatile.Write(ref _open, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }
    }

    /// <summary>
    /// The database is back: new connections are accepted, and what a frozen connection held arrives. A connection that was cut
    /// stays broken.
    /// </summary>
    public void Restore() {
        bool isCut;
        lock (_lock) isCut = _listener is null;
        if (isCut) Listen(_port);
        Volatile.Read(ref _open).TrySetResult();
    }

    /// <summary>Cuts the relay for good.</summary>
    public async ValueTask DisposeAsync() {
        Cut();
        Task[] work;
        lock (_lock) work = [.. _work];
        await Task.WhenAll(work);
    }

    private int Listen(int port) {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        lock (_lock) _listener = listener;
        Follow(AcceptAsync(listener));
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private void Follow(Task work) {
        lock (_lock) {
            _work.RemoveWhere(static done => done.IsCompleted);
            _work.Add(work);
        }
    }

    private async Task AcceptAsync(TcpListener listener) {
        try {
            while (true) Follow(RelayAsync(await listener.AcceptTcpClientAsync(), listener));
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException or InvalidOperationException) {
            // The relay was cut.
        }
    }

    private async Task RelayAsync(TcpClient application, TcpListener listener) {
        var database = new TcpClient();
        try {
            // Accepted in the moment of a cut: it belongs to what was cut.
            lock (_lock) {
                if (_listener != listener) return;
                _connections.Add(application);
                _connections.Add(database);
            }

            await database.ConnectAsync(_host, _databasePort);
            var up = PassAsync(application.GetStream(), database.GetStream());
            var down = PassAsync(database.GetStream(), application.GetStream());
            await Task.WhenAny(up, down);
            application.Dispose();
            database.Dispose();
            await Task.WhenAll(up, down);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException
                                              or InvalidOperationException) {
            // The relay was cut, or one side hung up.
        }
        finally {
            application.Dispose();
            database.Dispose();
            lock (_lock) {
                _connections.Remove(application);
                _connections.Remove(database);
            }
        }
    }

    private async Task PassAsync(NetworkStream from, NetworkStream to) {
        var buffer = new byte[16 * 1024];
        while (await from.ReadAsync(buffer) is var count and > 0) {
            await Volatile.Read(ref _open).Task;
            await to.WriteAsync(buffer.AsMemory(0, count));
        }
    }
}
