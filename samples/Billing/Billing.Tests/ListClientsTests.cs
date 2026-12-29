using AwesomeAssertions;
using Billing.Application.Modules.Clients.Handlers;
using Elarion.Abstractions.Identity;
using Elarion.Sql;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// <c>clients.list</c>, which a link to a client reads the client's name from: every client of the account and nobody
/// else's. Docker-free: the handler's statement runs on an in-memory SQLite database through the connection bridge of the
/// SQL session.
/// </summary>
public sealed class ListClientsTests : IAsyncLifetime {
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() {
        await _connection.OpenAsync(Ct);
        await using var command = _connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE clients (id TEXT NOT NULL, owner_id TEXT NOT NULL, number TEXT NOT NULL, name TEXT NOT NULL,
                                  email TEXT NOT NULL, created_at TEXT NOT NULL, tier TEXT NOT NULL DEFAULT 'Free');
            INSERT INTO clients (id, owner_id, number, name, email, created_at) VALUES
              ('00000000-0000-0000-0000-000000000001', 'me',    'C-000001', 'Acme Corporation', 'a@example.com', '2026-01-01T00:00:00+00:00'),
              ('00000000-0000-0000-0000-000000000002', 'me',    'C-000002', 'Acorn Bakery',     'b@example.com', '2026-01-01T00:00:00+00:00'),
              ('00000000-0000-0000-0000-000000000003', 'me',    'C-000003', '100% Organic',     'c@example.com', '2026-01-01T00:00:00+00:00'),
              ('00000000-0000-0000-0000-000000000004', 'other', 'C-000004', 'Acme Rival',       'd@example.com', '2026-01-01T00:00:00+00:00');
            """;
        await command.ExecuteNonQueryAsync(Ct);
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task It_lists_every_client_of_the_account() {
        var handler = new ListClients(_connection.AsSqlSession(), new User("me"));

        var result = await handler.HandleAsync(new ListClients.Query(), Ct);

        result.Value.Clients.Select(c => c.Name).Should().Equal("Acme Corporation", "Acorn Bakery", "100% Organic");
    }

    private sealed class User(string id) : ICurrentUser {
        public string UserId => id;
        public string? Email => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => true;
        public bool IsInRole(string role) => false;
    }
}
