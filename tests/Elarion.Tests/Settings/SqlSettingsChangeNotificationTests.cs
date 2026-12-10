using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Settings;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Settings;

/// <summary>
/// The settings store in the unit of work (ADR-0145): its write commits and rolls back with the business write of the
/// same SQL session, and the in-process change notification is gated by that session's transaction — announced only
/// after commit, dropped on rollback, and, across a savepoint, announced only for the changes that survived the
/// partial rollback. Each scenario runs in an EF Core host and an EF-free host.
/// </summary>
public abstract class SqlSettingsUnitOfWorkTestBase(ISettingsStoreFixture fixture) {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string UniqueKey(string segment) {
        return $"app:{segment}:{Guid.NewGuid():N}";
    }

    private static async Task<string?> ReadAsync(StoreHostView host, string key) {
        await using var scope = host.CreateScope();
        return await scope.Get<ISettingsStore>().GetValueAsync(SettingsScope.Global, key, Ct);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Write_InTheUnitOfWork_CommitsWithTheBusinessWrite(StoreHost kind) {
        var host = await fixture.HostAsync(kind);
        var tag = Guid.NewGuid().ToString("N");
        var key = UniqueKey("commit");

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync(tag, Ct);
            await scope.Get<ISettingsStore>().SetAsync(SettingsScope.Global, key, "v", null, cancellationToken: Ct);
            await transaction.CommitAsync(Ct);
        }

        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
        (await ReadAsync(host, key)).Should().Be("v");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Write_InARolledBackUnitOfWork_IsDiscardedWithTheBusinessWrite(StoreHost kind) {
        var host = await fixture.HostAsync(kind);
        var tag = Guid.NewGuid().ToString("N");
        var key = UniqueKey("rollback");

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync(tag, Ct);
            await scope.Get<ISettingsStore>().SetAsync(SettingsScope.Global, key, "v", null, cancellationToken: Ct);
            await transaction.RollbackAsync(Ct);
        }

        (await host.CountBusinessRowsAsync(tag)).Should().Be(0);
        (await ReadAsync(host, key)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task UpdateAndRemove_InARolledBackUnitOfWork_LeaveTheCommittedRow(StoreHost kind) {
        var host = await fixture.HostAsync(kind);
        var updated = UniqueKey("update");
        var removed = UniqueKey("remove");
        await using (var seed = host.CreateScope()) {
            await seed.Get<ISettingsStore>().SetAsync(SettingsScope.Global, updated, "v1", null, cancellationToken: Ct);
            await seed.Get<ISettingsStore>().SetAsync(SettingsScope.Global, removed, "v1", null, cancellationToken: Ct);
        }

        await using (var scope = host.CreateScope()) {
            var store = scope.Get<ISettingsStore>();
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await store.SetAsync(SettingsScope.Global, updated, "v2", null, cancellationToken: Ct);
            await store.RemoveAsync(SettingsScope.Global, removed, cancellationToken: Ct);

            // The scope's own reads see its uncommitted writes.
            (await store.GetValueAsync(SettingsScope.Global, updated, Ct)).Should().Be("v2");
            (await store.GetAsync(SettingsScope.Global, removed, Ct)).Should().BeNull();
            await transaction.RollbackAsync(Ct);
        }

        (await ReadAsync(host, updated)).Should().Be("v1");
        (await ReadAsync(host, removed)).Should().Be("v1");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task TransactionalWrite_AnnouncedOnlyAfterCommit(StoreHost kind) {
        var host = await fixture.HostAsync(kind);
        var key = UniqueKey("title");
        var token = host.Services.GetRequiredService<ISettingsChangeSource>().Watch(SettingsScope.Global, key);

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<ISettingsStore>().SetAsync(SettingsScope.Global, key, "v", null, cancellationToken: Ct);

            // Still open: the notification is buffered, not yet announced.
            token.HasChanged.Should().BeFalse();
            await transaction.CommitAsync(Ct);
        }

        token.HasChanged.Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task TransactionalWrite_DiscardedOnRollback(StoreHost kind) {
        var host = await fixture.HostAsync(kind);
        var key = UniqueKey("title");
        var token = host.Services.GetRequiredService<ISettingsChangeSource>().Watch(SettingsScope.Global, key);

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<ISettingsStore>().SetAsync(SettingsScope.Global, key, "v", null, cancellationToken: Ct);
            await transaction.RollbackAsync(Ct);
        }

        token.HasChanged.Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task TransactionalWrite_DiscardedWhenTheScopeEndsWithoutCommit(StoreHost kind) {
        var host = await fixture.HostAsync(kind);
        var key = UniqueKey("title");
        var token = host.Services.GetRequiredService<ISettingsChangeSource>().Watch(SettingsScope.Global, key);

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<ISettingsStore>().SetAsync(SettingsScope.Global, key, "v", null, cancellationToken: Ct);
        }

        token.HasChanged.Should().BeFalse();
        (await ReadAsync(host, key)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task RemoveInTheUnitOfWork_AnnouncedOnlyAfterCommit(StoreHost kind) {
        var host = await fixture.HostAsync(kind);
        var key = UniqueKey("remove");
        await using (var seed = host.CreateScope())
            await seed.Get<ISettingsStore>().SetAsync(SettingsScope.Global, key, "v", null, cancellationToken: Ct);
        var token = host.Services.GetRequiredService<ISettingsChangeSource>().Watch(SettingsScope.Global, key);

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await scope.Get<ISettingsStore>().RemoveAsync(SettingsScope.Global, key, cancellationToken: Ct))
                .Should().BeTrue();
            token.HasChanged.Should().BeFalse();
            await transaction.CommitAsync(Ct);
        }

        token.HasChanged.Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task RolledBackToSavepoint_AnnouncesOnlyTheChangeBeforeTheSavepoint(StoreHost kind) {
        var host = await fixture.HostAsync(kind);
        var changeSource = host.Services.GetRequiredService<ISettingsChangeSource>();
        var beforeKey = UniqueKey("before");
        var afterKey = UniqueKey("after");
        var before = changeSource.Watch(SettingsScope.Global, beforeKey);
        var after = changeSource.Watch(SettingsScope.Global, afterKey);

        await using (var scope = host.CreateScope()) {
            var store = scope.Get<ISettingsStore>();
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);

            // Written before the savepoint: this change survives the partial rollback and is announced.
            await store.SetAsync(SettingsScope.Global, beforeKey, "v", null, cancellationToken: Ct);
            await transaction.CreateSavepointAsync("sp1", Ct);

            // Written after the savepoint: undone by the rollback to it, so it is not announced even though the
            // transaction still commits (the shape of the idempotency decorator's stored definitive failure).
            await store.SetAsync(SettingsScope.Global, afterKey, "v", null, cancellationToken: Ct);
            await transaction.RollbackToSavepointAsync("sp1", Ct);
            await transaction.CommitAsync(Ct);
        }

        before.HasChanged.Should().BeTrue();
        after.HasChanged.Should().BeFalse();
        (await ReadAsync(host, beforeKey)).Should().Be("v");
        (await ReadAsync(host, afterKey)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task WriteAfterARolledBackSavepoint_IsAnnouncedOnCommit(StoreHost kind) {
        var host = await fixture.HostAsync(kind);
        var changeSource = host.Services.GetRequiredService<ISettingsChangeSource>();
        var undoneKey = UniqueKey("undone");
        var laterKey = UniqueKey("later");
        var undone = changeSource.Watch(SettingsScope.Global, undoneKey);
        var later = changeSource.Watch(SettingsScope.Global, laterKey);

        await using (var scope = host.CreateScope()) {
            var store = scope.Get<ISettingsStore>();
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await transaction.CreateSavepointAsync("sp1", Ct);
            await store.SetAsync(SettingsScope.Global, undoneKey, "v", null, cancellationToken: Ct);
            await transaction.RollbackToSavepointAsync("sp1", Ct);

            // A write after the partial rollback is part of the transaction again.
            await store.SetAsync(SettingsScope.Global, laterKey, "v", null, cancellationToken: Ct);
            await transaction.CommitAsync(Ct);
        }

        undone.HasChanged.Should().BeFalse();
        later.HasChanged.Should().BeTrue();
    }
}

/// <summary>The settings store in the unit of work on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSettingsUnitOfWorkTests(PostgreSqlSettingsStoreFixture fixture)
    : SqlSettingsUnitOfWorkTestBase(fixture), IClassFixture<PostgreSqlSettingsStoreFixture>;

/// <summary>The settings store in the unit of work on SQLite.</summary>
public sealed class SqliteSettingsUnitOfWorkTests(SqliteSettingsStoreFixture fixture)
    : SqlSettingsUnitOfWorkTestBase(fixture), IClassFixture<SqliteSettingsStoreFixture>;
