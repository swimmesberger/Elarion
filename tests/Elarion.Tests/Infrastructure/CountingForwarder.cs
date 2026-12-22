using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Elarion.Tests.Infrastructure;

/// <summary>
/// Stands between a host and its PostgreSQL server and counts the bytes the server sends. Npgsql's own metric
/// (<c>db.client.operation.npgsql.bytes_read</c>) leaves out what it reads straight into a caller's buffer, which is
/// most of a large value.
/// </summary>
public sealed class CountingForwarder : IAsyncDisposable {
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _serverHost;
    private readonly int _serverPort;
    private readonly Task _accepting;
    private long _received;

    public CountingForwarder(string connectionString) {
        var server = new NpgsqlConnectionStringBuilder(connectionString);
        _serverHost = server.Host!;
        _serverPort = server.Port;
        _listener.Start();
        ConnectionString = new NpgsqlConnectionStringBuilder(connectionString) {
            Host = "127.0.0.1", Port = ((IPEndPoint)_listener.LocalEndpoint).Port
        }.ConnectionString;
        _accepting = AcceptAsync();
    }

    /// <summary>The same database, reached through this forwarder.</summary>
    public string ConnectionString { get; }

    /// <summary>
    /// The bytes the server has sent so far. A chunk is counted before it is passed on, so what the client has is in it.
    /// </summary>
    public long Received => Interlocked.Read(ref _received);

    public async ValueTask DisposeAsync() {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        _stop.Dispose();
    }

    private async Task AcceptAsync() {
        var connections = new List<Task>();
        try {
            while (true) connections.Add(ForwardAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException) {
            await Task.WhenAll(connections);
        }
    }

    private async Task ForwardAsync(TcpClient client) {
        using var server = new TcpClient();
        using (client) {
            try {
                await server.ConnectAsync(_serverHost, _serverPort, _stop.Token);
                client.NoDelay = server.NoDelay = true;
                // Either side closing ends the connection for both.
                await await Task.WhenAny(
                    CopyAsync(client.GetStream(), server.GetStream(), false),
                    CopyAsync(server.GetStream(), client.GetStream(), true));
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException) {
                // The pool, the server or the end of the test closed the connection.
            }
        }
    }

    private async Task CopyAsync(NetworkStream from, NetworkStream to, bool count) {
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await from.ReadAsync(buffer, _stop.Token)) > 0) {
            if (count) Interlocked.Add(ref _received, read);
            await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
        }
    }
}
