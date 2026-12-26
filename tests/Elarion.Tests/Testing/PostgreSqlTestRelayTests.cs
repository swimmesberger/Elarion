using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Elarion.Testing.PostgreSql;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Testing;

/// <summary>
/// Spec 0118, FR-009: the relay passes bytes, so a server that sends back what it gets stands in for the database.
/// </summary>
public sealed class PostgreSqlTestRelayTests : IDisposable {
    private readonly TcpListener _server = new(IPAddress.Loopback, 0);

    public PostgreSqlTestRelayTests() {
        _server.Start();
        _ = EchoAsync();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ConnectionString => $"Host=127.0.0.1;Port={((IPEndPoint)_server.LocalEndpoint).Port};Database=app;Username=u;Password=p";

    public void Dispose() {
        _server.Dispose();
    }

    [Fact]
    public async Task ACut_BreaksOpenConnections_AndRefusesNewOnes_UntilItIsRestored() {
        await using var relay = new PostgreSqlTestRelay(ConnectionString);
        using var open = await ConnectAsync(relay);
        (await EchoedAsync(open, 1)).Should().Be(1);

        relay.Cut();

        var read = () => EchoedAsync(open, 2);
        await read.Should().ThrowAsync<IOException>();
        var connect = () => ConnectAsync(relay);
        await connect.Should().ThrowAsync<SocketException>();

        relay.Restore();
        using var again = await ConnectAsync(relay);
        (await EchoedAsync(again, 3)).Should().Be(3);
    }

    [Fact]
    public async Task AFreeze_KeepsConnectionsOpen_AndWhatWasSentArrivesWhenItIsRestored() {
        await using var relay = new PostgreSqlTestRelay(ConnectionString);
        using var open = await ConnectAsync(relay);
        (await EchoedAsync(open, 1)).Should().Be(1);

        relay.Freeze();
        using var accepted = await ConnectAsync(relay);
        var answer = EchoedAsync(open, 2);
        var other = EchoedAsync(accepted, 3);
        await Task.Delay(200, Ct);
        answer.IsCompleted.Should().BeFalse();
        other.IsCompleted.Should().BeFalse();

        relay.Restore();
        (await answer).Should().Be(2);
        (await other).Should().Be(3);
    }

    [Fact]
    public async Task TheConnectionString_KeepsEverythingButTheServersAddress() {
        await using var relay = new PostgreSqlTestRelay(ConnectionString);

        var through = new NpgsqlConnectionStringBuilder(relay.ConnectionString);

        through.Database.Should().Be("app");
        through.Password.Should().Be("p");
        through.Port.Should().NotBe(((IPEndPoint)_server.LocalEndpoint).Port);
    }

    [Theory]
    [InlineData("Host=a,b;Database=app")]
    [InlineData("Host=/var/run/postgresql;Database=app")]
    [InlineData("Database=app")]
    public void AServerItCannotStandInFrontOf_IsRefused(string connectionString) {
        var act = () => new PostgreSqlTestRelay(connectionString);

        act.Should().Throw<ArgumentException>();
    }

    private static async Task<TcpClient> ConnectAsync(PostgreSqlTestRelay relay) {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, new NpgsqlConnectionStringBuilder(relay.ConnectionString).Port, Ct);
        return client;
    }

    private static async Task<int> EchoedAsync(TcpClient client, byte value) {
        var stream = client.GetStream();
        await stream.WriteAsync(new[] { value }, Ct);
        var buffer = new byte[1];
        return await stream.ReadAsync(buffer, Ct) == 0 ? throw new IOException("closed") : buffer[0];
    }

    private async Task EchoAsync() {
        try {
            while (true) {
                var client = await _server.AcceptTcpClientAsync();
                _ = Task.Run(async () => {
                    using (client) await client.GetStream().CopyToAsync(client.GetStream());
                });
            }
        }
        catch (Exception exception) when (exception is SocketException or InvalidOperationException) {
            // The test is over.
        }
    }
}
