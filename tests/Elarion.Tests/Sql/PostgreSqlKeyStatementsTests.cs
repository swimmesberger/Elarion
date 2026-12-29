using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Docker-gated PostgreSQL fixture for the key statements: creates their tables once.</summary>
public sealed class PostgreSqlKeyStatementsFixture : IAsyncLifetime {
    private PostgreSqlTestDatabases? _databases;
    private NpgsqlDataSource? _dataSource;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public NpgsqlDataSource DataSource => _dataSource ?? throw new InvalidOperationException("Fixture unavailable.");

    public string ConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync() {
        try {
            _databases = await PostgreSqlTestDatabases.OpenAsync();
            ConnectionString = await _databases.CreateAsync();
            _dataSource = NpgsqlDataSource.Create(ConnectionString);

            await using var command = _dataSource.CreateCommand(
                """
                CREATE TABLE key_orders (
                    id uuid PRIMARY KEY,
                    customer text NOT NULL,
                    status text NOT NULL,
                    shipped_at timestamptz NULL,
                    version int NOT NULL
                );
                -- Before the first row: PostgreSQL uses no index that was built over updated rows while an older transaction runs
                -- anywhere on the server, and other tests share it.
                CREATE INDEX key_orders_customer ON key_orders (customer);

                CREATE TABLE key_order_lines (
                    order_id uuid NOT NULL,
                    line int NOT NULL,
                    sku text NOT NULL,
                    quantity int NOT NULL,
                    PRIMARY KEY (order_id, line)
                );

                CREATE TABLE key_countries (
                    code text PRIMARY KEY,
                    name text NOT NULL
                );

                CREATE TABLE key_events (
                    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    name text NOT NULL,
                    source text NOT NULL DEFAULT 'system',
                    name_length int GENERATED ALWAYS AS (length(name)) STORED
                );

                CREATE TABLE key_documents (
                    id uuid PRIMARY KEY,
                    title text NOT NULL
                );

                CREATE TABLE key_counters (
                    name text PRIMARY KEY,
                    value int NOT NULL
                );

                CREATE TABLE key_line_notes (
                    id uuid PRIMARY KEY,
                    order_id uuid NOT NULL,
                    line int NOT NULL,
                    text text NOT NULL
                );

                CREATE TABLE key_categories (
                    id uuid PRIMARY KEY,
                    parent_id uuid NULL REFERENCES key_categories (id),
                    name text NOT NULL
                );

                CREATE TABLE key_tickets (
                    id uuid PRIMARY KEY,
                    title text NOT NULL
                );

                CREATE TABLE key_ticket_comments (
                    id uuid PRIMARY KEY,
                    ticket_id uuid NOT NULL REFERENCES key_tickets (id),
                    body text NOT NULL
                );
                """);
            await command.ExecuteNonQueryAsync();

            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
        if (_databases is not null) await _databases.DisposeAsync();
    }
}

/// <summary>The acceptance scenarios of spec 0010 on PostgreSQL, and the one that needs <c>xmin</c>.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlKeyStatementsTests(PostgreSqlKeyStatementsFixture fixture)
    : SqlKeyStatementsTests, IClassFixture<PostgreSqlKeyStatementsFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    [Fact]
    public async Task UpdateRow_XminVersion_FirstOfTwoSucceedsWithTheNewVersion_SecondGetsAConflict() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        KeyDocument stored;
        await using (var setup = NewSession())
            stored = await setup.InsertAsync(new KeyDocument { Id = Guid.CreateVersion7(), Title = "draft" }, Ct);
        stored.Version.Should().NotBe(0u, "the insert reads xmin back");

        await using var first = NewSession();
        await using var second = NewSession();
        var loadedByFirst = (await first.FindAsync(KeyDocument.ByKey(stored.Id), Ct))!;
        var loadedBySecond = (await second.FindAsync(KeyDocument.ByKey(stored.Id), Ct))!;

        var firstResult = await first.UpdateAsync(loadedByFirst with { Title = "first" }, Ct);
        var secondResult = await second.UpdateAsync(loadedBySecond with { Title = "second" }, Ct);

        firstResult.IsSuccess.Should().BeTrue();
        firstResult.Value.Title.Should().Be("first");
        firstResult.Value.Version.Should().NotBe(loadedByFirst.Version);
        secondResult.Error.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        (await first.FindAsync(KeyDocument.ByKey(stored.Id), Ct)).Should().Be(firstResult.Value);
    }

    [Fact]
    public async Task ACommandTheTierComposes_RunsOnPostgreSqlWithPositionalParameters() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var id = Guid.CreateVersion7();
        await using (var setup = NewSession())
            await setup.InsertAsync(new KeyDocument { Id = id, Title = "draft" }, Ct);
        await using var connection = await fixture.DataSource.OpenConnectionAsync(Ct);
        // An interpolated statement, and a named parameter composed onto it afterwards, as the tenant filter is.
        var command = new SqlStatement($"SELECT title FROM key_documents WHERE id = {id}").CreateCommand(connection);
        command.CommandText += " AND title = @title";
        command.Parameters.Add(new NpgsqlParameter("title", "draft"));

        await using (command) {
            await using var reader = await command.RunReaderAsync(Ct);

            (await reader.ReadAsync(Ct)).Should().BeTrue();
            reader.GetString(0).Should().Be("draft");
            command.CommandText.Should().Be("SELECT title FROM key_documents WHERE id = $1 AND title = $2");
            command.Parameters.Cast<NpgsqlParameter>().Select(parameter => parameter.ParameterName).Should().AllBe("");
        }
    }

    [Fact]
    public async Task ANullOfANullableColumn_RunsTheStatementPreparedForItsValues() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        // Prepared after two runs; Npgsql matches a prepared statement by the types of its parameters.
        var builder = new NpgsqlDataSourceBuilder(fixture.ConnectionString);
        builder.ConnectionStringBuilder.MaxAutoPrepare = 8;
        builder.ConnectionStringBuilder.AutoPrepareMinUsages = 2;
        await using var dataSource = builder.Build();
        await using var connection = await dataSource.OpenConnectionAsync(Ct);
        var root = Guid.CreateVersion7();
        await InsertAsync(connection, new KeyCategory { Id = root, Name = "root" });
        await InsertAsync(connection, new KeyCategory { Id = Guid.CreateVersion7(), ParentId = root, Name = "child" });

        // The generated binder declares the null's type, so the statement prepared for a parent serves no parent too.
        (await InsertAsync(connection, new KeyCategory { Id = Guid.CreateVersion7(), Name = "no parent" }))
            .Should().BeTrue();
        (await InsertAsync(connection, new KeyCategory { Id = Guid.CreateVersion7(), ParentId = root, Name = "parent" }))
            .Should().BeTrue();

        // An untyped null of the same text runs unprepared, however often: what the declared type avoids.
        for (var run = 0; run < 3; run++) {
            await using var untyped = new NpgsqlCommand(
                "INSERT INTO key_categories (id, parent_id, name) VALUES ($1, $2, $3)", connection);
            untyped.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
            untyped.Parameters.Add(new NpgsqlParameter { Value = DBNull.Value });
            untyped.Parameters.Add(new NpgsqlParameter { Value = "untyped" });
            await untyped.ExecuteNonQueryAsync(Ct);
            untyped.IsPrepared.Should().BeFalse();
        }
    }

    // Runs the record's generated insert as the tier does; answers whether it ran prepared.
    private static async Task<bool> InsertAsync<T>(NpgsqlConnection connection, T row) where T : ISqlRecord<T> {
        await using var command = connection.CreateCommand();
        command.CommandText = T.InsertCommandText;
        T.BindInsertParameters(command, row);
        await command.RunNonQueryAsync(Ct);
        return command.IsPrepared;
    }

    [Fact]
    public async Task XminVersion_FindWithVersionAndPartialUpdateByRow_CompareIt() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        await using var session = NewSession();
        var stored = await session.InsertAsync(new KeyDocument { Id = Guid.CreateVersion7(), Title = "draft" }, Ct);

        (await session.FindAsync(KeyDocument.ByKey(stored.Id), stored.Version, Ct)).Value.Should().Be(stored);
        var changed = await session.UpdateAsync(stored, KeyDocument.Set.Title("changed"));
        var stale = await session.UpdateAsync(stored, KeyDocument.Set.Title("stale"));
        var staleDelete = await session.DeleteAsync(stored, Ct);

        changed.Value.Title.Should().Be("changed");
        stale.Error.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        staleDelete.Error.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        (await session.FindAsync(KeyDocument.ByKey(stored.Id), stored.Version, Ct)).Error.Code
            .Should().Be(ErrorCodes.ConcurrencyConflict);
        (await session.DeleteAsync(changed.Value, Ct)).IsSuccess.Should().BeTrue();
    }
}
