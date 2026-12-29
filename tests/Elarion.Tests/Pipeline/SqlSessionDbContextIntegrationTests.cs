using System.Data;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// Integration tests for an EF Core context on the SQL session (ADR-0142, spec 0015) against real PostgreSQL: the
/// session's unit of work saves the enlisted context's changes on commit (so a handler that forgot to save still
/// persists), and a nested scope on an already open transaction joins it via a savepoint instead of throwing,
/// committing/rolling back only its own writes.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SqlSessionDbContextIntegrationTests(PostgreSqlUnitOfWorkFixture fixture)
    : IClassFixture<PostgreSqlUnitOfWorkFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewId() {
        return Guid.NewGuid().ToString("N");
    }

    [Fact]
    public async Task Commit_FlushesPendingChanges_WhenHandlerForgotToSave() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var id = NewId();

        await using (var session = fixture.CreateSession()) {
            var context = session.Context;
            var uow = session.UnitOfWork;
            await using var scope = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
            // Mutate but deliberately never call SaveChangesAsync — the commit must flush it (H1).
            context.Widgets.Add(new WidgetRow { Id = id, Name = "unsaved" });
            await scope.CommitAsync(Ct);
        }

        await using var verify = fixture.CreateContext();
        (await verify.Widgets.CountAsync(w => w.Id == id, Ct)).Should().Be(1);
    }

    [Fact]
    public async Task NestedScope_JoinsAmbientTransaction_BothCommit() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var outerId = NewId();
        var innerId = NewId();

        await using (var session = fixture.CreateSession()) {
            var context = session.Context;
            var uow = session.UnitOfWork;
            await using var outer = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
            context.Widgets.Add(new WidgetRow { Id = outerId, Name = "outer" });
            await context.SaveChangesAsync(Ct);

            // A nested transactional handler on the SAME DbContext/scope (as through IHandlerSender) must not
            // throw "transaction already open" (C3): it joins with a savepoint.
            await using (var inner = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                context.Widgets.Add(new WidgetRow { Id = innerId, Name = "inner" });
                await inner.CommitAsync(Ct);
            }

            await outer.CommitAsync(Ct);
        }

        await using var verify = fixture.CreateContext();
        (await verify.Widgets.CountAsync(w => w.Id == outerId || w.Id == innerId, Ct)).Should().Be(2);
    }

    [Fact]
    public async Task NestedScope_AppliesLockTimeout_AndCommitRestoresTheAmbientValue() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await using var session = fixture.CreateSession();
        var context = session.Context;
        var uow = session.UnitOfWork;
        await using var outer = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var ambient = await CurrentLockTimeoutAsync(context);

        // A nested [Idempotent] command must not block unbounded on the claim row while holding outer locks:
        // the nested branch applies the requested lock_timeout too.
        await using (var inner = await uow.BeginAsync(
                         new UnitOfWorkOptions { LockTimeout = TimeSpan.FromSeconds(1) }, Ct)) {
            (await CurrentLockTimeoutAsync(context)).Should().Be("1s");
            await inner.CommitAsync(Ct);
        }

        // SET LOCAL persists to the end of the physical transaction — the nested commit must restore the
        // ambient value so the outer scope's statements are unaffected.
        (await CurrentLockTimeoutAsync(context)).Should().Be(ambient);
        await outer.CommitAsync(Ct);
    }

    [Fact]
    public async Task NestedScope_Rollback_RevertsTheLockTimeout() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await using var session = fixture.CreateSession();
        var context = session.Context;
        var uow = session.UnitOfWork;
        await using var outer = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var ambient = await CurrentLockTimeoutAsync(context);

        await using (var inner = await uow.BeginAsync(
                         new UnitOfWorkOptions { LockTimeout = TimeSpan.FromSeconds(1) }, Ct)) {
            (await CurrentLockTimeoutAsync(context)).Should().Be("1s");
            // Rolling back to the savepoint (created before the SET LOCAL) reverts the timeout implicitly.
            await inner.RollbackAsync(Ct);
        }

        (await CurrentLockTimeoutAsync(context)).Should().Be(ambient);
        await outer.CommitAsync(Ct);
    }

    private static Task<string> CurrentLockTimeoutAsync(UnitOfWorkDbContext context) {
        return context.Database
            .SqlQueryRaw<string>("SELECT current_setting('lock_timeout') AS \"Value\"")
            .SingleAsync(Ct);
    }

    [Fact]
    public async Task NestedScope_Rollback_DiscardsOnlyInnerWrites() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var outerId = NewId();
        var innerId = NewId();

        await using (var session = fixture.CreateSession()) {
            var context = session.Context;
            var uow = session.UnitOfWork;
            await using var outer = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
            context.Widgets.Add(new WidgetRow { Id = outerId, Name = "outer" });
            await context.SaveChangesAsync(Ct);

            await using (var inner = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                context.Widgets.Add(new WidgetRow { Id = innerId, Name = "inner" });
                await context.SaveChangesAsync(Ct);
                // Inner fails: roll back to the savepoint, discarding only the inner write.
                await inner.RollbackAsync(Ct);
            }

            await outer.CommitAsync(Ct);
        }

        await using var verify = fixture.CreateContext();
        (await verify.Widgets.CountAsync(w => w.Id == outerId, Ct)).Should().Be(1);
        (await verify.Widgets.CountAsync(w => w.Id == innerId, Ct)).Should().Be(0);
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, true, null)]
    [InlineData(false, true, IsolationLevel.Serializable)]
    [InlineData(true, false, null)]
    [InlineData(true, false, IsolationLevel.ReadCommitted)]
    [InlineData(true, true, null)]
    public async Task Spec0152_FR001_BeginningATransactionOnTheContext_IsRefused_AndNamesTheUnitOfWork(
        bool insideAUnitOfWork, bool synchronously, IsolationLevel? level) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var id = NewId();

        await using (var session = fixture.CreateSession()) {
            var database = session.Context.Database;
            await using var scope = insideAUnitOfWork
                ? await session.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
                : null;
            Func<Task> begin = (synchronously, level) switch {
                (true, null) => () => Task.FromResult(database.BeginTransaction()),
                (true, { } isolation) => () => Task.FromResult(database.BeginTransaction(isolation)),
                (false, null) => () => database.BeginTransactionAsync(Ct),
                (false, { } isolation) => () => database.BeginTransactionAsync(isolation, Ct)
            };

            (await begin.Should().ThrowAsync<InvalidOperationException>())
                .Which.Message.Should().Contain(nameof(UnitOfWorkDbContext)).And.Contain("IUnitOfWork.BeginAsync")
                .And.Contain("migration plan");

            // The refusal leaves the unit of work as it was: what the context writes still commits with it.
            session.Context.Widgets.Add(new WidgetRow { Id = id, Name = "after the refusal" });
            if (scope is null) await session.Context.SaveChangesAsync(Ct);
            else await scope.CommitAsync(Ct);
        }

        await using var verify = fixture.CreateContext();
        (await verify.Widgets.CountAsync(w => w.Id == id, Ct)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0152_FR002_SaveChanges_WritesAllRowsOrNone_AndTheContextStaysGuarded(bool synchronously) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        string taken = NewId(), fresh = NewId(), saved = NewId(), savedToo = NewId();
        await using (var seed = fixture.CreateContext()) {
            seed.Widgets.Add(new WidgetRow { Id = taken, Name = "taken" });
            await seed.SaveChangesAsync(Ct);
        }

        await using (var session = fixture.CreateSession()) {
            var context = session.Context;
            async Task SaveAsync() {
                // ReSharper disable once MethodHasAsyncOverload
                if (synchronously) context.SaveChanges();
                else await context.SaveChangesAsync(Ct);
            }

            // Outside a unit of work the save has EF Core's own transaction, so the row that fits goes with the other.
            context.Widgets.AddRange(new WidgetRow { Id = fresh, Name = "fresh" }, new WidgetRow { Id = taken, Name = "again" });
            await ((Func<Task>)SaveAsync).Should().ThrowAsync<DbUpdateException>();
            context.ChangeTracker.Clear();

            // The failed save has ended, and so has the exception for its transaction.
            var begin = () => context.Database.BeginTransactionAsync(Ct);
            await begin.Should().ThrowAsync<InvalidOperationException>().WithMessage("*IUnitOfWork.BeginAsync*");

            context.Widgets.AddRange(new WidgetRow { Id = saved, Name = "one" }, new WidgetRow { Id = savedToo, Name = "two" });
            await SaveAsync();
            context.Database.CurrentTransaction.Should().BeNull();
            await begin.Should().ThrowAsync<InvalidOperationException>().WithMessage("*IUnitOfWork.BeginAsync*");
        }

        await using var verify = fixture.CreateContext();
        (await verify.Widgets.CountAsync(w => w.Id == fresh, Ct)).Should().Be(0);
        (await verify.Widgets.CountAsync(w => w.Id == saved || w.Id == savedToo, Ct)).Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0152_FR002_ExecuteUpdateAndExecuteDelete_WorkInsideAndOutsideAUnitOfWork(bool insideAUnitOfWork) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        string changed = NewId(), deleted = NewId();
        await using (var seed = fixture.CreateContext()) {
            seed.Widgets.AddRange(new WidgetRow { Id = changed, Name = "old" }, new WidgetRow { Id = deleted, Name = "old" });
            await seed.SaveChangesAsync(Ct);
        }

        await using (var session = fixture.CreateSession()) {
            var widgets = session.Context.Widgets;
            await using var scope = insideAUnitOfWork
                ? await session.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)
                : null;
            (await widgets.Where(w => w.Id == changed).ExecuteUpdateAsync(set => set.SetProperty(w => w.Name, "new"), Ct))
                .Should().Be(1);
            (await widgets.Where(w => w.Id == deleted).ExecuteDeleteAsync(Ct)).Should().Be(1);
            if (scope is not null) await scope.CommitAsync(Ct);
        }

        await using var verify = fixture.CreateContext();
        (await verify.Widgets.Where(w => w.Id == changed || w.Id == deleted).Select(w => w.Name).ToListAsync(Ct))
            .Should().Equal("new");
    }

    [Fact]
    public async Task Spec0152_FR004_AContextThatIsNotOnTheSession_BeginsItsOwnTransaction() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var id = NewId();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(fixture.ConnectionString);
        services.AddDbContext<UnitOfWorkDbContext>(options => options.UseNpgsql(fixture.ConnectionString));
        await using var host = services.BuildServiceProvider();

        await using (var scope = host.CreateAsyncScope()) {
            var context = scope.ServiceProvider.GetRequiredService<UnitOfWorkDbContext>();
            await using var transaction = await context.Database.BeginTransactionAsync(Ct);
            context.Widgets.Add(new WidgetRow { Id = id, Name = "its own" });
            await context.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
        }

        await using var verify = fixture.CreateContext();
        (await verify.Widgets.CountAsync(w => w.Id == id, Ct)).Should().Be(1);
    }
}

/// <summary>
/// What creates a schema through a context on the session (spec 0152, FR-001 and FR-002), on SQLite, where a new database
/// costs nothing: outside a unit of work <c>EnsureCreated</c> and <c>MigrateAsync</c> are refused, inside one
/// <c>EnsureCreated</c> works. EF Core's migrations as steps of the plan are in
/// <c>MigrationPlanEntityFrameworkTests</c>.
/// </summary>
public sealed class SqlSessionDbContextSchemaTests : IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_ef_schema_" + Guid.CreateVersion7().ToString("N") + ".db");

    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("EnsureCreatedAsync")]
    [InlineData("EnsureCreated")]
    [InlineData("MigrateAsync")]
    [InlineData("Migrate")]
    public async Task Spec0152_FR001_EnsureCreatedAndMigrate_AreRefused_AndNameTheMigrationPlan(string method) {
        await using var host = BuildHost();
        await using var scope = host.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<MigratedContext>().Database;
        Func<Task> call = method switch {
            "EnsureCreatedAsync" => () => database.EnsureCreatedAsync(Ct),
            "EnsureCreated" => () => Task.FromResult(database.EnsureCreated()),
            "MigrateAsync" => () => database.MigrateAsync(Ct),
            _ => () => {
                database.Migrate();
                return Task.CompletedTask;
            }
        };

        await call.Should().ThrowAsync<InvalidOperationException>().WithMessage("*migration plan*");

        // EF Core takes a lock in the database before it migrates. A refusal must not leave it there: the application's
        // next migration, on a context that is not on the session, would wait for it without end.
        await using var own = new MigratedContext(new DbContextOptionsBuilder<MigratedContext>()
            .UseSqlite(ConnectionString)
            .ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.PendingModelChangesWarning)).Options);
        await own.Database.MigrateAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        (await own.Rows.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0152_FR002_EnsureCreated_WorksInAUnitOfWork() {
        await using var host = BuildHost();
        await using (var scope = host.CreateAsyncScope()) {
            var database = scope.ServiceProvider.GetRequiredService<MigratedContext>().Database;
            await using var unitOfWork = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await database.EnsureCreatedAsync(Ct)).Should().BeTrue();
            await unitOfWork.CommitAsync(Ct);
        }

        await using var after = host.CreateAsyncScope();
        (await after.ServiceProvider.GetRequiredService<MigratedContext>().Rows.CountAsync(Ct)).Should().Be(0);
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-journal", _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private ServiceProvider BuildHost() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(ConnectionString);
        services.AddElarionDbContext<MigratedContext>((options, connection) => options.UseSqlite(connection));
        return services.BuildServiceProvider();
    }

    public sealed class MigratedContext(DbContextOptions<MigratedContext> options) : DbContext(options) {
        public DbSet<MigratedRow> Rows => Set<MigratedRow>();
    }

    public sealed class MigratedRow {
        public int Id { get; init; }
    }

    [DbContext(typeof(MigratedContext))]
    [Migration("20260901000100_CreateRows")]
    private sealed class CreateRows : Migration {
        protected override void Up(MigrationBuilder migrationBuilder) {
            migrationBuilder.Sql("CREATE TABLE \"Rows\" (\"Id\" INTEGER PRIMARY KEY)");
        }
    }
}
