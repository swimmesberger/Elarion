using AwesomeAssertions;
using Elarion.Abstractions.Protection;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.Protection;

/// <summary>Spec 0056, "Keep a credential in a SQL record": the SQL tier stores a protected value's payload as text.</summary>
public abstract class ProtectedColumnSqlTests {
    private const string Plaintext = "sk-live-123";

    private readonly IColumnProtector _protector = ProtectionTestKeys.Ephemeral();

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    private protected abstract SqlSession NewSession();

    private static string Purpose(Guid id) => $"tests.protected_upstreams.secret/{id}";

    private ProtectedUpstream NewRow(string? secret = Plaintext) {
        var id = Guid.CreateVersion7();
        return new ProtectedUpstream {
            Id = id,
            Name = "upstream",
            Token = _protector.Protect($"tests.protected_upstreams.token/{id}", "token-" + id),
            Secret = secret is null ? null : _protector.Protect(Purpose(id), secret)
        };
    }

    private string Unprotect(ProtectedUpstream row) {
        return _protector.Unprotect(Purpose(row.Id), row.Secret!).Plaintext;
    }

    private async Task<ProtectedUpstream?> LoadAsync(Guid id) {
        await using var session = NewSession();
        return await session.FindAsync(ProtectedUpstream.ByKey(id), Ct);
    }

    private async Task<string?> RawSecretAsync(Guid id) {
        await using var session = NewSession();
        return await session.QueryValueOrDefaultAsync<string>($"SELECT secret FROM protected_upstreams WHERE id = {id}", Ct);
    }

    [Fact]
    public async Task InsertAndFind_RoundTripsTheProtectedValue() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var row = NewRow();
        await using (var session = NewSession())
            await session.InsertAsync(row, Ct);

        var found = await LoadAsync(row.Id);

        found.Should().Be(row);
        Unprotect(found!).Should().Be(Plaintext);
    }

    [Fact]
    public async Task TheColumn_HoldsThePayload_NeverThePlaintext() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var row = NewRow();
        await using (var session = NewSession())
            await session.InsertAsync(row, Ct);

        var raw = await RawSecretAsync(row.Id);

        raw.Should().Be(row.Secret!.Stored).And.NotContain(Plaintext);
    }

    [Fact]
    public async Task ANullProtectedValue_IsStoredAndReadAsNull() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var row = NewRow(secret: null);
        await using (var session = NewSession())
            await session.InsertAsync(row, Ct);

        (await LoadAsync(row.Id))!.Secret.Should().BeNull();
        (await RawSecretAsync(row.Id)).Should().BeNull();
    }

    [Fact]
    public async Task SetByKey_WritesANewProtectedValue() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var row = NewRow();
        await using (var session = NewSession())
            await session.InsertAsync(row, Ct);
        var replaced = _protector.Protect(Purpose(row.Id), "sk-live-456");

        await using (var session = NewSession())
            (await session.UpdateAsync(ProtectedUpstream.ByKey(row.Id), ProtectedUpstream.Set.Secret(replaced)))
                .Should().BeTrue();

        Unprotect((await LoadAsync(row.Id))!).Should().Be("sk-live-456");
    }

    [Fact]
    public async Task InsertManyAndCopyIn_RoundTripProtectedValues() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        ProtectedUpstream[] many = [NewRow(), NewRow(secret: null)];
        ProtectedUpstream[] copied = [NewRow(), NewRow(secret: null)];
        await using (var session = NewSession()) {
            (await session.InsertManyAsync(many, cancellationToken: Ct)).Should().Be(2);
            (await session.CopyInAsync(copied, Ct)).Should().Be(2);
        }

        foreach (var row in many.Concat(copied))
            (await LoadAsync(row.Id)).Should().Be(row);
        Unprotect((await LoadAsync(many[0].Id))!).Should().Be(Plaintext);
        Unprotect((await LoadAsync(copied[0].Id))!).Should().Be(Plaintext);
    }

    [Fact]
    public async Task AHandWrittenStatement_BindsTheStoredText() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var row = NewRow();
        await using (var session = NewSession())
            await session.InsertAsync(row, Ct);
        var replaced = _protector.Protect(Purpose(row.Id), "sk-live-789");

        await using (var session = NewSession())
            await session.ExecuteAsync($"UPDATE protected_upstreams SET secret = {replaced} WHERE id = {row.Id}", Ct);

        (await RawSecretAsync(row.Id)).Should().Be(replaced.Stored);
        Unprotect((await LoadAsync(row.Id))!).Should().Be("sk-live-789");
    }

    [Fact]
    public async Task AColumnHoldingAPlaintext_FailsTheRead() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var row = NewRow();
        await using (var session = NewSession()) {
            await session.InsertAsync(row, Ct);
            await session.ExecuteAsync($"UPDATE protected_upstreams SET secret = {Plaintext} WHERE id = {row.Id}", Ct);
        }

        var read = () => LoadAsync(row.Id);

        (await read.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().NotContain(Plaintext);
    }
}

/// <summary>The SQL-tier scenarios on SQLite (in-process, a database file per test class instance).</summary>
public sealed class SqliteProtectedColumnSqlTests : ProtectedColumnSqlTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_protected_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteProtectedColumnSqlTests() {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE protected_upstreams (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                token TEXT NOT NULL,
                secret TEXT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    protected override bool IsAvailable => true;

    protected override string SkipReason => "";

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString)));
    }

    public void Dispose() {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }
}

/// <summary>Docker-gated PostgreSQL with the protected-columns table.</summary>
public sealed class PostgreSqlProtectedColumnFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private ServiceProvider? _services;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public string ConnectionString => _container?.GetConnectionString() ?? throw new InvalidOperationException("Fixture unavailable.");

    public NpgsqlDataSource DataSource =>
        _services?.GetRequiredService<NpgsqlDataSource>() ?? throw new InvalidOperationException("Fixture unavailable.");

    public async ValueTask InitializeAsync() {
        try {
            var container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
            _container = container;
            await using (var setup = NpgsqlDataSource.Create(container.GetConnectionString())) {
                await using var command = setup.CreateCommand(
                    """
                    CREATE TABLE protected_upstreams (
                        id uuid PRIMARY KEY,
                        name text NOT NULL,
                        token text NOT NULL,
                        secret text NULL
                    );
                    """);
                await command.ExecuteNonQueryAsync();
            }

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddElarionPostgreSql(container.GetConnectionString());
            _services = services.BuildServiceProvider();
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        if (_services is not null) await _services.DisposeAsync();
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}

/// <summary>The SQL-tier scenarios on PostgreSQL, the copy included.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlProtectedColumnSqlTests(PostgreSqlProtectedColumnFixture fixture)
    : ProtectedColumnSqlTests, IClassFixture<PostgreSqlProtectedColumnFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }
}
