using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// The EF Core lock helpers on SQLite (spec 0024): the lock is the write lock the context's transaction holds, so a
/// call checks that there is such a transaction and runs nothing more; outside one it is refused.
/// </summary>
public sealed class DbContextLockSqliteTests : IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_ef_locks_" + Guid.CreateVersion7().ToString("N") + ".db");

    public DbContextLockSqliteTests() {
        using var context = CreateContext();
        context.Database.EnsureCreated();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // One second is the shortest wait Microsoft.Data.Sqlite allows before it reports a busy database.
    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false, DefaultTimeout = 1 }.ConnectionString;

    [Fact]
    public async Task Locks_OnSqliteOutsideATransaction_AreRefused() {
        await using var context = CreateContext();

        var row = async () => await context.LockRowAsync<WidgetRow>("any", RowLockMode.NoKeyUpdate, Ct);
        var rows = async () => await context.LockRowsAsync<WidgetRow, string>([], RowLockMode.NoKeyUpdate, Ct);
        var advisory = async () => await context.AdvisoryLockAsync("billing-account", "1", Ct);
        var tryAdvisory = async () => await context.TryAdvisoryLockAsync("billing-account", "1", Ct);
        var advisories = async () => await context.AdvisoryLockAllAsync("billing-account", ["1"], Ct);

        await row.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
        await rows.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
        await advisory.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
        await tryAdvisory.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
        await advisories.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
    }

    [Theory]
    [InlineData(RowLockMode.Update)]
    [InlineData(RowLockMode.NoKeyUpdate)]
    [InlineData(RowLockMode.Share)]
    [InlineData(RowLockMode.KeyShare)]
    public async Task LockRow_OnSqliteInATransaction_FindsTheRowAndReportsAMissingOne(RowLockMode mode) {
        var id = await SeedAsync();
        await using var context = CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);

        (await context.LockRowAsync<WidgetRow>(id, mode, Ct)).Should().BeTrue();
        (await context.LockRowAsync<WidgetRow>("missing", mode, Ct)).Should().BeFalse();
        (await context.LockRowsAsync<WidgetRow, string>([id, "missing"], mode, Ct)).Should().Equal(id);
    }

    [Fact]
    public async Task AdvisoryLocks_OnSqliteInATransaction_AreHeldByTheTransaction() {
        await using var context = CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);

        await context.AdvisoryLockAsync("billing-account", "1", Ct);
        await context.AdvisoryLockAllAsync("invoice-family", ["b", "a"], Ct);
        (await context.TryAdvisoryLockAsync("statement-run", "2026-10", Ct)).Should().BeTrue();
        var reserved = async () => await context.AdvisoryLockAsync("elarion.devices.pairing", "device-7", Ct);
        await reserved.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Lock_OnSqlite_KeepsEveryOtherWriterOutUntilTheTransactionEnds() {
        var id = await SeedAsync();
        await using var holder = CreateContext();
        await using var held = await holder.Database.BeginTransactionAsync(Ct);
        (await holder.LockRowAsync<WidgetRow>(id, RowLockMode.NoKeyUpdate, Ct)).Should().BeTrue();

        await using (var contender = CreateContext()) {
            var write = async () => await contender.Database.BeginTransactionAsync(Ct);
            (await write.Should().ThrowAsync<SqliteException>()).Which.SqliteErrorCode.Should().Be(5, "SQLITE_BUSY");
        }

        await held.CommitAsync(Ct);

        await using var after = CreateContext();
        await using var next = await after.Database.BeginTransactionAsync(Ct);
        (await after.LockRowAsync<WidgetRow>(id, RowLockMode.NoKeyUpdate, Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task UnenforcedLocks_LockNothingOutsideATransaction_ButStillValidateAndReportMissingRows() {
        await using var connection = await OpenInMemoryAsync();
        await using var context = UnenforcedContext(connection);
        await context.Database.EnsureCreatedAsync(Ct);
        var id = Guid.CreateVersion7().ToString("N");
        context.Widgets.Add(new WidgetRow { Id = id, Name = "present" });
        await context.SaveChangesAsync(Ct);

        // No transaction: the check is skipped for this opted-out context.
        (await context.LockRowAsync<WidgetRow>(id, RowLockMode.Update, Ct)).Should().BeTrue();
        (await context.LockRowAsync<WidgetRow>("missing", RowLockMode.Update, Ct)).Should().BeFalse();
        await context.AdvisoryLockAsync("billing-account", "1", Ct);
        (await context.TryAdvisoryLockAsync("statement-run", "2026-10", Ct)).Should().BeTrue();

        var reserved = async () => await context.AdvisoryLockAsync("elarion.devices.pairing", "device-7", Ct);
        var wrongType = async () => await context.LockRowAsync<WidgetRow>(42, RowLockMode.Update, Ct);
        await reserved.Should().ThrowAsync<ArgumentException>();
        await wrongType.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task UnenforcedLocks_HonorQueryFilters_UnlessIgnored() {
        await using var connection = await OpenInMemoryAsync();
        await using var context = UnenforcedContext(connection);
        await context.Database.EnsureCreatedAsync(Ct);
        var hidden = Guid.CreateVersion7().ToString("N");
        context.ScopedWidgets.Add(new ScopedWidgetRow { Id = hidden, Tenant = "other" });
        await context.SaveChangesAsync(Ct);

        (await context.LockRowAsync<ScopedWidgetRow>(hidden, RowLockMode.Update, Ct)).Should().BeFalse();
        (await context.LockRowAsync<ScopedWidgetRow>(hidden,
                new RowLockOptions { Mode = RowLockMode.Update, IgnoreQueryFilters = true }, Ct))
            .Should().BeTrue();
    }

    [Fact]
    public void RowLocks_TheModeIsAlwaysWritten() {
        typeof(DbContextLockExtensions).GetMethods()
            .SelectMany(method => method.GetParameters())
            .Where(parameter => parameter.ParameterType == typeof(RowLockMode))
            .Should().NotBeEmpty().And.OnlyContain(parameter => !parameter.HasDefaultValue);
        typeof(RowLockOptions).GetProperty(nameof(RowLockOptions.Mode))!
            .IsDefined(typeof(System.Runtime.CompilerServices.RequiredMemberAttribute), inherit: false)
            .Should().BeTrue();
    }

    [Fact]
    public async Task UnenforcedLocks_OnAPostgreSqlContext_AreRefused() {
        // A shared options helper must not leave a production (PostgreSQL) context unenforced. Refused before any
        // statement, so no database is needed.
        await using var context = new UnitOfWorkDbContext(new DbContextOptionsBuilder<UnitOfWorkDbContext>()
            .UseNpgsql("Host=unused.invalid")
            .UseUnenforcedElarionLocks()
            .Options);

        var act = async () => await context.AdvisoryLockAsync("billing-account", "1", Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*always takes them*");
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-journal", _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private UnitOfWorkDbContext CreateContext() {
        return new UnitOfWorkDbContext(new DbContextOptionsBuilder<UnitOfWorkDbContext>()
            .UseSqlite(ConnectionString)
            .Options);
    }

    private async Task<string> SeedAsync() {
        var id = Guid.CreateVersion7().ToString("N");
        await using var context = CreateContext();
        context.Widgets.Add(new WidgetRow { Id = id, Name = "locked" });
        await context.SaveChangesAsync(Ct);
        return id;
    }

    // An in-memory SQLite database lives as long as its one open connection.
    private static async Task<SqliteConnection> OpenInMemoryAsync() {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        return connection;
    }

    private static UnitOfWorkDbContext UnenforcedContext(SqliteConnection connection) {
        return new UnitOfWorkDbContext(new DbContextOptionsBuilder<UnitOfWorkDbContext>()
            .UseSqlite(connection)
            .UseUnenforcedElarionLocks()
            .Options);
    }
}
