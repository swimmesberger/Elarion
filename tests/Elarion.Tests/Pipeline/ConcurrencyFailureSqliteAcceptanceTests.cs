using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.Sqlite;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// Spec 0011 on SQLite: a database another connection keeps busy for longer than the driver waits answers a command
/// with <c>concurrency.locked</c>, on the SQL tier and on EF Core alike, with nothing but the provider's registration.
/// </summary>
public sealed class ConcurrencyFailureSqliteAcceptanceTests : IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_busy_" + Guid.CreateVersion7().ToString("N") + ".db");

    // One second is the shortest wait Microsoft.Data.Sqlite allows before it reports a busy database.
    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false, DefaultTimeout = 1 }.ConnectionString;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ConcurrencyFailureSqliteAcceptanceTests() {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE notes (id TEXT PRIMARY KEY, text TEXT NOT NULL);";
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task ABusyDatabaseOnTheSqlTier_IsLocked() {
        var services = new ServiceCollection();
        services.AddElarionSqlite(ConnectionString);
        services.AddElarionSqlUnitOfWork();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var decorator = Decorate(scope.ServiceProvider, new Handler(async ct =>
            await session.ExecuteAsync($"INSERT INTO notes (id, text) VALUES ({NewId()}, 'mine')", ct)));

        await using var holder = await HoldTheWriteLockAsync();
        var result = await decorator.HandleAsync(new Command(), Ct);

        result.Error.Kind.Should().Be(ErrorKind.Conflict);
        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyLocked);
    }

    [Fact]
    public async Task ABusyDatabaseOnEfCore_IsLocked() {
        var services = new ServiceCollection();
        services.AddDbContext<NotesContext>(options => options.UseSqlite(ConnectionString, sqlite => sqlite.CommandTimeout(1)));
        services.AddElarionSqliteUnitOfWork<NotesContext>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NotesContext>();
        var decorator = Decorate(scope.ServiceProvider, new Handler(async ct => {
            context.Notes.Add(new Note { Id = NewId(), Text = "mine" });
            await context.SaveChangesAsync(ct);
        }));

        await using var holder = await HoldTheWriteLockAsync();
        var result = await decorator.HandleAsync(new Command(), Ct);

        result.Error.Kind.Should().Be(ErrorKind.Conflict);
        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyLocked);
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-journal", _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    // Another connection's write transaction: until it ends, every other writer finds the database busy.
    private async Task<SqliteConnection> HoldTheWriteLockAsync() {
        var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "BEGIN IMMEDIATE; INSERT INTO notes (id, text) VALUES ('holder', 'theirs');";
        await command.ExecuteNonQueryAsync(Ct);
        return connection;
    }

    private static TransactionDecorator<Command, Result<string>> Decorate(
        IServiceProvider services, IHandler<Command, Result<string>> handler) {
        return new TransactionDecorator<Command, Result<string>>(
            handler,
            services.GetRequiredService<IUnitOfWork>(),
            services.GetServices<IUnitOfWorkFailureTranslator>(),
            services.GetServices<IConcurrencyFailureClassifier>());
    }

    private static string NewId() {
        return Guid.CreateVersion7().ToString("N");
    }

    private sealed record Command : ICommand;

    private sealed class Handler(Func<CancellationToken, Task> work) : IHandler<Command, Result<string>> {
        public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
            await work(ct);
            return Result<string>.Success("done");
        }
    }

    private sealed class Note {
        public required string Id { get; init; }

        public required string Text { get; init; }
    }

    private sealed class NotesContext(DbContextOptions<NotesContext> options) : DbContext(options) {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) {
            modelBuilder.Entity<Note>(builder => {
                builder.ToTable("notes");
                builder.HasKey(note => note.Id);
                builder.Property(note => note.Id).HasColumnName("id");
                builder.Property(note => note.Text).HasColumnName("text");
            });
        }
    }
}
