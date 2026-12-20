using AwesomeAssertions;
using Billing.Application.Modules.Clients.Handlers;
using Elarion.Abstractions.Identity;
using Elarion.Sql;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The search text of <c>clients.list</c>, which the invoice form's client picker sends as the person types: a prefix of
/// the name or the number, case ignored, the text's own wildcards matched as text. Docker-free: the handler's statements
/// run on an in-memory SQLite database through the connection bridge of the SQL session.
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

    private async Task<IReadOnlyList<string>> NamesAsync(string? search) {
        var handler = new ListClients(_connection.AsSqlSession(), new User("me"));
        var result = await handler.HandleAsync(new ListClients.Query(search), Ct);
        result.IsSuccess.Should().BeTrue();
        return result.Value.Clients.Select(c => c.Name).ToList();
    }

    [Fact]
    public async Task Without_a_search_it_lists_every_client_of_the_account() {
        (await NamesAsync(null)).Should().Equal("Acme Corporation", "Acorn Bakery", "100% Organic");
        (await NamesAsync("  ")).Should().Equal("Acme Corporation", "Acorn Bakery", "100% Organic");
    }

    [Fact]
    public async Task It_matches_the_start_of_the_name_ignoring_case() {
        (await NamesAsync("ac")).Should().Equal("Acme Corporation", "Acorn Bakery");
        (await NamesAsync("ACME")).Should().Equal("Acme Corporation");
        (await NamesAsync("corp")).Should().BeEmpty();
    }

    [Fact]
    public async Task It_matches_the_start_of_the_number() =>
        (await NamesAsync("c-000002")).Should().Equal("Acorn Bakery");

    [Fact]
    public async Task A_wildcard_in_the_search_matches_itself() {
        (await NamesAsync("100%")).Should().Equal("100% Organic");
        (await NamesAsync("%")).Should().BeEmpty();
        (await NamesAsync("_")).Should().BeEmpty();
    }

    private sealed class User(string id) : ICurrentUser {
        public string UserId => id;
        public string? Email => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => true;
        public bool IsInRole(string role) => false;
    }
}
