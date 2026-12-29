using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Elarion.Tests.Infrastructure;

/// <summary>
/// Stands where a connection pooler in transaction mode would, such as PgBouncer: every client logs in to the server
/// itself, and from then on all clients share <b>one</b> server connection, which a client holds for one transaction at a
/// time. What a client leaves in the session is therefore what the next one finds, on every run, where a real pooler hands
/// the same connection on only as its load has it.
/// </summary>
/// <remarks>
/// As PgBouncer does (<c>welcome_client</c> in its <c>proto.c</c>), it answers a login with a process id of its own making
/// and never passes the server's on. It knows neither encryption nor <c>COPY</c>.
/// </remarks>
internal sealed class TransactionPooler : IAsyncDisposable {
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _free = new(1, 1);
    private readonly string _host;
    private readonly int _port;
    private readonly Task _accepting;
    private TcpClient? _server;

    public TransactionPooler(string host, int port) {
        _host = host;
        _port = port;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accepting = AcceptAsync();
    }

    /// <summary>The port on <c>127.0.0.1</c> that clients connect to.</summary>
    public int Port { get; }

    public async ValueTask DisposeAsync() {
        await _stop.CancelAsync();
        _listener.Dispose();
        await _accepting;
        _server?.Dispose();
        _free.Dispose();
        _stop.Dispose();
    }

    private async Task AcceptAsync() {
        var open = new List<Task>();
        try {
            while (true) open.Add(ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) {
            // Disposed: the open clients end with the token.
        }

        await Task.WhenAll(open);
    }

    private async Task ServeAsync(TcpClient accepted) {
        using var tcp = accepted;
        tcp.NoDelay = true;
        var client = tcp.GetStream();
        Lease? lease = null;
        try {
            await LogInAsync(client);
            while (true) {
                var message = await ReadAsync(client);
                if (message.Type == 'X') return;

                if (lease is null || !lease.TryAdd(message.Type)) {
                    await _free.WaitAsync(_stop.Token);
                    lease = new Lease();
                    lease.TryAdd(message.Type);
                    lease.Answers = PassAnswersAsync(client, lease);
                }

                await WriteAsync(_server!.GetStream(), message);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) {
            // The client is gone, or the pooler is disposed.
        }
        finally {
            if (lease?.Answers is { } answers) await answers;
        }
    }

    // The server's answers go to the client that holds the connection, until its transaction is over.
    private async Task PassAnswersAsync(NetworkStream client, Lease lease) {
        try {
            var server = _server!.GetStream();
            while (true) {
                var message = await ReadAsync(server);
                var over = message.Type == 'Z' && lease.IsOver(message.Body[0]);
                if (over) _free.Release();
                await WriteAsync(client, message);
                if (over) return;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) {
            // The client is gone, or the pooler is disposed.
        }
    }

    // Passes the login through to a server connection of its own. The first one stays as the connection all clients share.
    private async Task LogInAsync(NetworkStream client) {
        var startUp = await ReadStartUpAsync(client);
        var tcp = new TcpClient { NoDelay = true };
        var kept = false;
        try {
            await tcp.ConnectAsync(_host, _port, _stop.Token);
            var server = tcp.GetStream();
            await server.WriteAsync(startUp, _stop.Token);
            while (true) {
                var message = await ReadAsync(server);
                if (message.Type == 'K')
                    BinaryPrimitives.WriteInt32BigEndian(message.Body, RandomNumberGenerator.GetInt32(1, int.MaxValue));
                if (message.Type == 'Z') kept = Interlocked.CompareExchange(ref _server, tcp, null) is null;
                await WriteAsync(client, message);
                if (message.Type == 'Z') return;

                // An authentication request that waits for the client: a password, or a step of SCRAM.
                if (message.Type == 'R' && BinaryPrimitives.ReadInt32BigEndian(message.Body) is 3 or 5 or 10 or 11)
                    await WriteAsync(server, await ReadAsync(client));
            }
        }
        finally {
            if (!kept) tcp.Dispose();
        }
    }

    // A request for TLS or GSS encryption has eight bytes and comes before the start-up packet; it is declined.
    private async Task<byte[]> ReadStartUpAsync(NetworkStream client) {
        while (true) {
            var length = new byte[4];
            await client.ReadExactlyAsync(length, _stop.Token);
            var packet = new byte[BinaryPrimitives.ReadInt32BigEndian(length)];
            length.CopyTo(packet, 0);
            await client.ReadExactlyAsync(packet.AsMemory(4), _stop.Token);
            if (packet.Length > 8) return packet;

            await client.WriteAsync("N"u8.ToArray(), _stop.Token);
        }
    }

    private async Task<Message> ReadAsync(NetworkStream from) {
        var head = new byte[5];
        await from.ReadExactlyAsync(head, _stop.Token);
        var body = new byte[BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(1)) - 4];
        await from.ReadExactlyAsync(body, _stop.Token);
        return new Message((char)head[0], body);
    }

    private async Task WriteAsync(NetworkStream to, Message message) {
        var packet = new byte[5 + message.Body.Length];
        packet[0] = (byte)message.Type;
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(1), 4 + message.Body.Length);
        message.Body.CopyTo(packet, 5);
        await to.WriteAsync(packet, _stop.Token);
    }

    private readonly record struct Message(char Type, byte[] Body);

    /// <summary>One client's hold on the server connection: from its first message to the end of the transaction.</summary>
    private sealed class Lease {
        private readonly Lock _gate = new();
        private int _awaited;
        private bool _open;
        private bool _over;

        public Task? Answers { get; set; }

        /// <summary>Counts a message of the client; <see langword="false"/> when the hold is over already.</summary>
        public bool TryAdd(char type) {
            lock (_gate) {
                if (_over) return false;

                // Sync and Query are answered with one ReadyForQuery each; anything else waits for the Sync after it.
                _open = type is not ('S' or 'Q');
                if (!_open) _awaited++;
                return true;
            }
        }

        /// <summary>Whether a ReadyForQuery with <paramref name="status"/> ends the hold: idle, and nothing under way.</summary>
        public bool IsOver(byte status) {
            lock (_gate) {
                _awaited--;
                _over = status == (byte)'I' && _awaited == 0 && !_open;
                return _over;
            }
        }
    }
}
