using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore.HostProvider;

/// <summary>
/// Spec 0052 on a real database: a context registered without a provider (<c>AddElarionDbContext&lt;T&gt;()</c>) is
/// created with the host's provider on the SQL session and commits with it; on SQLite a table in a schema is named
/// <c>{schema}_{name}</c>; a context with a provider delegate of its own keeps it. One subclass per database.
/// </summary>
public abstract class HostDbContextProviderTests {
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The host's provider delegate for this database.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder options, DbConnection connection);

    /// <summary>Registers this database for the SQL session.</summary>
    protected abstract void AddDatabase(IServiceCollection services);

    /// <summary>How many rows the table holds, read on a connection of its own.</summary>
    protected abstract Task<long> CountAsync(string table, string id);

    /// <summary>The name of a module's table in this database: <c>schema.table</c>, or <c>schema_table</c> on SQLite.</summary>
    protected abstract string ModuleTable(string schema, string table);

    protected abstract void SkipIfUnavailable();

    private ServiceProvider Host(Action<IServiceCollection> configure) {
        var services = new ServiceCollection();
        services.AddLogging();
        AddDatabase(services);
        configure(services);
        return services.BuildServiceProvider();
    }

    // The module's own delegate adds an interceptor, not a naming convention: interceptors are not part of EF Core's
    // internal service provider, and every distinct options shape adds one to a process-wide cache EF Core caps at 20.
    private ServiceProvider ModuleHost(CommandCounter? counter = null) {
        return Host(services => {
            services.AddElarionDbContextProvider(UseProvider);
            services.AddElarionDbContext<ModuleDbContext>(options => options.AddInterceptors(counter ?? new CommandCounter()));
        });
    }

    // Compose a module's context on the host's database: a save through it commits with the session.
    [Fact]
    public async Task AModulesContext_TakesTheHostsProvider_AndCommitsWithTheSession() {
        SkipIfUnavailable();
        var id = NewId();
        await using var provider = ModuleHost();

        await using (var scope = provider.CreateAsyncScope()) {
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            await using var transaction = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            var context = scope.ServiceProvider.GetRequiredService<ModuleDbContext>();
            context.Entries.Add(new Entry { Id = id, EntryText = "saved" });
            await context.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
        }

        (await CountAsync(ModuleTable("time_tracking", "entries"), id)).Should().Be(1);
    }

    // The session rolls back: neither the context's write nor the session's own is in the database.
    [Fact]
    public async Task AModulesContext_RollsBackWithTheSession() {
        SkipIfUnavailable();
        var contextId = NewId();
        var sessionId = NewId();
        await using var provider = ModuleHost();
        var table = ModuleTable("time_tracking", "entries");

        await using (var scope = provider.CreateAsyncScope()) {
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            await using var transaction = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            var context = scope.ServiceProvider.GetRequiredService<ModuleDbContext>();
            context.Entries.Add(new Entry { Id = contextId, EntryText = "context" });
            await context.SaveChangesAsync(Ct);
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            // The table name is the test's own constant per database, never input.
#pragma warning disable ELSQL042
            await session.ExecuteAsync(
                $"INSERT INTO {SqlStatement.Verbatim(table)} (id, entry_text) VALUES ({sessionId}, 'session')", Ct);
#pragma warning restore ELSQL042
            // Disposed without a commit: the session rolls back.
        }

        (await CountAsync(table, contextId)).Should().Be(0);
        (await CountAsync(table, sessionId)).Should().Be(0);
    }

    // The module's own options apply over the host's provider, and a table with an explicit schema maps as one in the
    // model's default schema does.
    [Fact]
    public async Task AModulesContext_KeepsItsOwnOptions_AndMapsEverySchema() {
        SkipIfUnavailable();
        var id = NewId();
        var counter = new CommandCounter();
        await using var provider = ModuleHost(counter);

        await using (var scope = provider.CreateAsyncScope()) {
            var context = scope.ServiceProvider.GetRequiredService<ModuleDbContext>();
            context.Tags.Add(new Tag { Id = id, TagName = "billable" });
            await context.SaveChangesAsync(Ct);
            (await context.Tags.CountAsync(tag => tag.Id == id, Ct)).Should().Be(1);
        }

        (await CountAsync(ModuleTable("catalog", "tags"), id)).Should().Be(1);
        counter.Commands.Should().BeGreaterThan(0);
    }

    // A table without a schema keeps its name.
    [Fact]
    public async Task APlainContext_WithTheHostsProvider_KeepsItsTableNames() {
        SkipIfUnavailable();
        var id = NewId();
        await using var provider = Host(services => {
            services.AddElarionDbContextProvider(UseProvider);
            services.AddElarionDbContext<PlainDbContext>();
        });

        await using (var scope = provider.CreateAsyncScope()) {
            var context = scope.ServiceProvider.GetRequiredService<PlainDbContext>();
            context.Notes.Add(new Note { Id = id, Text = "plain" });
            await context.SaveChangesAsync(Ct);
        }

        (await CountAsync("notes", id)).Should().Be(1);
    }

    // A context that chooses its own provider keeps it: the host's delegate is not called for it, and its names are
    // EF Core's own (on SQLite, the schema left out).
    [Fact]
    public async Task AContextWithItsOwnProvider_IgnoresTheHostsProvider_AndKeepsEfCoresNames() {
        SkipIfUnavailable();
        var id = NewId();
        var hostCalls = 0;
        await using var provider = Host(services => {
            services.AddElarionDbContextProvider((options, connection) => {
                hostCalls++;
                UseProvider(options, connection);
            });
            services.AddElarionDbContext<ModuleDbContext>(UseProvider);
        });

        await using (var scope = provider.CreateAsyncScope()) {
            var context = scope.ServiceProvider.GetRequiredService<ModuleDbContext>();
            context.Entries.Add(new Entry { Id = id, EntryText = "own" });
            await context.SaveChangesAsync(Ct);
        }

        hostCalls.Should().Be(0);
        (await CountAsync(OwnProviderTable("time_tracking", "entries"), id)).Should().Be(1);
    }

    /// <summary>EF Core's own name of a table in a schema: SQLite's provider leaves the schema out.</summary>
    protected abstract string OwnProviderTable(string schema, string table);

    private static string NewId() {
        return Guid.CreateVersion7().ToString("N");
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlHostDbContextProviderTests(PostgreSqlHostProviderFixture fixture)
    : HostDbContextProviderTests, IClassFixture<PostgreSqlHostProviderFixture> {
    protected override void UseProvider(DbContextOptionsBuilder options, DbConnection connection) {
        options.UseNpgsql(connection);
    }

    protected override void AddDatabase(IServiceCollection services) {
        services.AddElarionPostgreSql(fixture.ConnectionString);
    }

    protected override async Task<long> CountAsync(string table, string id) {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table} WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    protected override string ModuleTable(string schema, string table) {
        return schema + "." + table;
    }

    protected override string OwnProviderTable(string schema, string table) {
        return schema + "." + table;
    }

    protected override void SkipIfUnavailable() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
    }
}

public sealed class SqliteHostDbContextProviderTests : HostDbContextProviderTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_host_provider_" + Guid.CreateVersion7().ToString("N") + ".db");

    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    public SqliteHostDbContextProviderTests() {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        // The module's SQLite scripts prefix its schema (ADR-0143); "entries" is where EF Core alone would write.
        command.CommandText = """
            CREATE TABLE time_tracking_entries (id TEXT PRIMARY KEY, entry_text TEXT NOT NULL);
            CREATE TABLE catalog_tags (id TEXT PRIMARY KEY, tag_name TEXT NOT NULL);
            CREATE TABLE entries (id TEXT PRIMARY KEY, entry_text TEXT NOT NULL);
            CREATE TABLE notes (id TEXT PRIMARY KEY, text TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    protected override void UseProvider(DbContextOptionsBuilder options, DbConnection connection) {
        options.UseSqlite(connection);
    }

    protected override void AddDatabase(IServiceCollection services) {
        services.AddElarionSqlite(ConnectionString);
    }

    protected override async Task<long> CountAsync(string table, string id) {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table} WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    protected override string ModuleTable(string schema, string table) {
        return schema + "_" + table;
    }

    protected override string OwnProviderTable(string schema, string table) {
        return table;
    }

    protected override void SkipIfUnavailable() {
    }

    // The host forgot the provider: resolving the context outside the composition entry names it and the fix.
    [Fact]
    public async Task AContextTakingTheHostsProvider_WithoutOne_ThrowsOnResolve_NamingTheContextAndTheFix() {
        var services = new ServiceCollection();
        services.AddElarionSqlite(ConnectionString);
        services.AddElarionDbContext<ModuleDbContext>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var act = () => scope.ServiceProvider.GetRequiredService<ModuleDbContext>().Model;

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("ModuleDbContext takes its EF Core provider from the host*AddElarionDbContextProvider*");
    }

    [Fact]
    public void NamingTheProviderTwice_Throws() {
        var services = new ServiceCollection();
        services.AddElarionDbContextProvider(UseProvider);

        var act = () => services.AddElarionDbContextProvider(UseProvider);

        act.Should().Throw<InvalidOperationException>().WithMessage("The host names its EF Core provider twice*");
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-journal", _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }
}

/// <summary>One PostgreSQL container with the module's schemas and a plain table, created as its scripts would.</summary>
public sealed class PostgreSqlHostProviderFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public string ConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync() {
        try {
            _container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
            return;
        }

        ConnectionString = _container.GetConnectionString();
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            CREATE SCHEMA time_tracking;
            CREATE SCHEMA catalog;
            CREATE TABLE time_tracking.entries (id text PRIMARY KEY, entry_text text NOT NULL);
            CREATE TABLE catalog.tags (id text PRIMARY KEY, tag_name text NOT NULL);
            CREATE TABLE notes (id text PRIMARY KEY, text text NOT NULL);
            """, connection);
        await command.ExecuteNonQueryAsync();
        IsAvailable = true;
    }

    public async ValueTask DisposeAsync() {
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}

/// <summary>A packaged module's context: its tables in its schema, one in a schema named explicitly.</summary>
public sealed class ModuleDbContext(DbContextOptions<ModuleDbContext> options) : DbContext(options) {
    public DbSet<Entry> Entries => Set<Entry>();

    public DbSet<Tag> Tags => Set<Tag>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.HasDefaultSchema("time_tracking");
        modelBuilder.Entity<Entry>(entry => {
            entry.ToTable("entries");
            entry.Property(e => e.Id).HasColumnName("id");
            entry.Property(e => e.EntryText).HasColumnName("entry_text");
        });
        modelBuilder.Entity<Tag>(tag => {
            tag.ToTable("tags", "catalog");
            tag.Property(t => t.Id).HasColumnName("id");
            tag.Property(t => t.TagName).HasColumnName("tag_name");
        });
    }
}

/// <summary>A context without a schema.</summary>
public sealed class PlainDbContext(DbContextOptions<PlainDbContext> options) : DbContext(options) {
    public DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<Note>(note => {
            note.ToTable("notes");
            note.Property(n => n.Id).HasColumnName("id");
            note.Property(n => n.Text).HasColumnName("text");
        });
    }
}

/// <summary>Counts the commands a context runs, to show its own options apply.</summary>
public sealed class CommandCounter : DbCommandInterceptor {
    private int _commands;

    public int Commands => _commands;

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result) {
        Interlocked.Increment(ref _commands);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default) {
        Interlocked.Increment(ref _commands);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default) {
        Interlocked.Increment(ref _commands);
        return ValueTask.FromResult(result);
    }
}

public sealed class Entry {
    public required string Id { get; init; }

    public required string EntryText { get; init; }
}

public sealed class Tag {
    public required string Id { get; init; }

    public required string TagName { get; init; }
}

public sealed class Note {
    public required string Id { get; init; }

    public required string Text { get; init; }
}
