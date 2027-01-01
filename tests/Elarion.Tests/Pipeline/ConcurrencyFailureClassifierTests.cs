using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Pipeline;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// The classifiers of spec 0011: which exception is which concurrency failure (FR-003 to FR-006), and that each
/// provider's registration brings its classifier (FR-002).
/// </summary>
public sealed class ConcurrencyFailureClassifierTests {
    [Theory]
    [InlineData(PostgresErrorCodes.SerializationFailure, ConcurrencyFailureKind.SerializationFailure)]
    [InlineData(PostgresErrorCodes.DeadlockDetected, ConcurrencyFailureKind.Deadlock)]
    [InlineData(PostgresErrorCodes.LockNotAvailable, ConcurrencyFailureKind.LockNotAvailable)]
    public void TheSqlStateOfADatabaseException_IsItsKind(string sqlState, ConcurrencyFailureKind kind) {
        UnitOfWorkFailureAnswers.Classify(Postgres(sqlState), []).Should().Be(kind);
    }

    [Fact]
    public void ASqlStateWrappedThreeLevelsDeep_IsClassified() {
        // As a library that wraps what EF Core throws hands it on: InvalidOperationException → DbUpdateException → PostgresException.
        var wrapped = new InvalidOperationException("transient",
            new DbUpdateException("save", Postgres(PostgresErrorCodes.DeadlockDetected)));

        UnitOfWorkFailureAnswers.Classify(wrapped, []).Should().Be(ConcurrencyFailureKind.Deadlock);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.UniqueViolation)]
    [InlineData(PostgresErrorCodes.QueryCanceled)]
    public void AnotherSqlState_IsNoConcurrencyFailure(string sqlState) {
        UnitOfWorkFailureAnswers.Classify(Postgres(sqlState), []).Should().BeNull();
    }

    [Fact]
    public void AnExceptionWithoutADatabaseError_IsNoConcurrencyFailure() {
        UnitOfWorkFailureAnswers.Classify(new InvalidOperationException("boom"), []).Should().BeNull();
    }

    [Fact]
    public void EfCoresConcurrencyException_IsAStaleRow() {
        new StaleRowConcurrencyFailureClassifier().Classify(new DbUpdateConcurrencyException("stale"))
            .Should().Be(ConcurrencyFailureKind.StaleRow);
    }

    [Fact]
    public void EfCoresConcurrencyExceptionAroundASerializationFailure_IsASerializationFailure() {
        // EF Core on Npgsql reports a serialization failure in SaveChanges with the type of a stale row (FR-006).
        var exception = new DbUpdateConcurrencyException("save", Postgres(PostgresErrorCodes.SerializationFailure));

        UnitOfWorkFailureAnswers.Classify(exception, [new StaleRowConcurrencyFailureClassifier()])
            .Should().Be(ConcurrencyFailureKind.SerializationFailure);
    }

    [Fact]
    public void TheStaleRowClassifier_LeavesADatabaseErrorToTheClassifierThatReadsItsCode() {
        // Registered before an application's classifier for another database, the type-based one still gives way.
        var exception = new DbUpdateConcurrencyException("save", new SqliteException("busy", 5));
        var classifiers = new IConcurrencyFailureClassifier[] {
            new StaleRowConcurrencyFailureClassifier(), new Elarion.Sql.Sqlite.SqliteConcurrencyFailureClassifier()
        };

        UnitOfWorkFailureAnswers.Classify(exception, classifiers).Should().Be(ConcurrencyFailureKind.LockNotAvailable);
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(5, 517)]
    [InlineData(6, 6)]
    public void ABusyOrLockedSqliteDatabase_IsALockNotAvailable(int errorCode, int extendedErrorCode) {
        var exception = new DbUpdateException("save", new SqliteException("database is locked", errorCode, extendedErrorCode));

        new Elarion.Sql.Sqlite.SqliteConcurrencyFailureClassifier().Classify(exception)
            .Should().Be(ConcurrencyFailureKind.LockNotAvailable);
    }

    [Fact]
    public void AnotherSqliteError_IsNoConcurrencyFailure() {
        // SQLITE_CONSTRAINT (19) is a constraint, which stays with the application's translator.
        new Elarion.Sql.Sqlite.SqliteConcurrencyFailureClassifier().Classify(new SqliteException("constraint", 19))
            .Should().BeNull();
    }

    [Fact]
    public void AnApplicationsClassifier_IsAskedAfterTheSqlState() {
        UnitOfWorkFailureAnswers.Classify(new InvalidOperationException("victim"), [new DeadlockByMessage()])
            .Should().Be(ConcurrencyFailureKind.Deadlock);
    }

    [Fact]
    public void AContextOnTheSession_RegistersTheStaleRowClassifier() {
        Classifiers(services => services.AddElarionDbContext<EmptyDbContext>((o, connection) => o.UseSqlite(connection)))
            .Should().ContainSingle().Which.Should().BeOfType<StaleRowConcurrencyFailureClassifier>();
    }

    [Fact]
    public void EfCoreOnSqlite_RegistersTheStaleRowAndTheBusyDatabaseClassifiers() {
        var classifiers = Classifiers(services => {
            services.AddElarionSqlite("Data Source=:memory:");
            services.AddElarionDbContext<EmptyDbContext>((o, connection) => o.UseSqlite(connection));
        });

        classifiers.Should().HaveCount(2);
        classifiers.Select(c => c.Classify(new SqliteException("busy", 5)))
            .Should().Contain(ConcurrencyFailureKind.LockNotAvailable);
        classifiers.Select(c => c.Classify(new DbUpdateConcurrencyException("stale")))
            .Should().Contain(ConcurrencyFailureKind.StaleRow);
    }

    [Fact]
    public void TheSqlTiersSqliteProvider_RegistersTheBusyDatabaseClassifier() {
        Classifiers(services => services.AddElarionSqlite("Data Source=:memory:"))
            .Should().ContainSingle().Which.Classify(new SqliteException("locked", 6))
            .Should().Be(ConcurrencyFailureKind.LockNotAvailable);
    }

    [Fact]
    public void TwoContextsOnTheSession_RegisterOneClassifier() {
        Classifiers(services => {
            services.AddElarionDbContext<EmptyDbContext>((o, connection) => o.UseSqlite(connection));
            services.AddElarionDbContext<OtherEmptyDbContext>((o, connection) => o.UseSqlite(connection));
        }).Should().ContainSingle();
    }

    private static IConcurrencyFailureClassifier[] Classifiers(Action<IServiceCollection> register) {
        var services = new ServiceCollection();
        register(services);
        using var provider = services.BuildServiceProvider();
        return [.. provider.GetServices<IConcurrencyFailureClassifier>()];
    }

    internal static PostgresException Postgres(string sqlState) {
        return new PostgresException("database error with a table name in it", "ERROR", "ERROR", sqlState);
    }

    private sealed class DeadlockByMessage : IConcurrencyFailureClassifier {
        public ConcurrencyFailureKind? Classify(Exception exception) =>
            exception.Message == "victim" ? ConcurrencyFailureKind.Deadlock : null;
    }

    private sealed class EmptyDbContext(DbContextOptions<EmptyDbContext> options) : DbContext(options);

    private sealed class OtherEmptyDbContext(DbContextOptions<OtherEmptyDbContext> options) : DbContext(options);
}
