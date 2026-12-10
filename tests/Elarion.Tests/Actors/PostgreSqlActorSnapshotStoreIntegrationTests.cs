using System.Globalization;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Actors;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Actors;

/// <summary>
/// The PostgreSQL actor snapshot store, written once against the SQL session (ADR-0145), in both hosts it must work
/// in unchanged: one with EF Core contexts enlisted in the session and one without EF Core.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlActorSnapshotStoreIntegrationTests(PostgreSqlActorSnapshotStoreFixture fixture)
    : IClassFixture<PostgreSqlActorSnapshotStoreFixture> {
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Create_Read_Roundtrips(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IActorSnapshotStore>();
        var key = NewKey();

        var etag = await store.WriteAsync(key, """{"balance":5}""", null, TestToken);
        // The create mints a lineage-unique positive version, rendered as invariant text.
        long.Parse(etag, CultureInfo.InvariantCulture).Should().BePositive();

        var snapshot = await store.ReadAsync(key, TestToken);
        snapshot.Should().NotBeNull();
        snapshot!.ETag.Should().Be(etag);
        snapshot.Payload.Should().Contain("\"balance\"");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Read_Missing_ReturnsNull(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IActorSnapshotStore>();

        (await store.ReadAsync(NewKey(), TestToken)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Create_WhenSnapshotAlreadyExists_Throws(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IActorSnapshotStore>();
        var key = NewKey();
        await store.WriteAsync(key, """{"balance":1}""", null, TestToken);

        var act = async () => await store.WriteAsync(key, """{"balance":2}""", null, TestToken);
        await act.Should().ThrowAsync<ActorSnapshotConcurrencyException>();

        // The ON CONFLICT create shape never poisons the connection; the row is untouched.
        (await store.ReadAsync(key, TestToken))!.Payload.Should().Contain("1");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Replace_WithCurrentETag_IncrementsVersion(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IActorSnapshotStore>();
        var key = NewKey();
        var etag = await store.WriteAsync(key, """{"balance":1}""", null, TestToken);
        var lineageVersion = long.Parse(etag, CultureInfo.InvariantCulture);

        etag = await store.WriteAsync(key, """{"balance":2}""", etag, TestToken);
        etag.Should().Be((lineageVersion + 1).ToString(CultureInfo.InvariantCulture));

        var snapshot = await store.ReadAsync(key, TestToken);
        snapshot!.ETag.Should().Be(etag);
        snapshot.Payload.Should().Contain("2");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Replace_WithStaleETag_Throws(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IActorSnapshotStore>();
        var key = NewKey();
        var etag = await store.WriteAsync(key, """{"balance":1}""", null, TestToken);
        await store.WriteAsync(key, """{"balance":2}""", etag, TestToken);

        var act = async () => await store.WriteAsync(key, """{"balance":3}""", etag, TestToken);
        (await act.Should().ThrowAsync<ActorSnapshotConcurrencyException>())
            .Which.ExpectedETag.Should().Be(etag);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Clear_WithCurrentETag_DeletesTheRow(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IActorSnapshotStore>();
        var key = NewKey();
        var etag = await store.WriteAsync(key, """{"balance":1}""", null, TestToken);

        await store.ClearAsync(key, etag, TestToken);

        (await store.ReadAsync(key, TestToken)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Clear_WithStaleETag_Throws(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IActorSnapshotStore>();
        var key = NewKey();
        var etag = await store.WriteAsync(key, """{"balance":1}""", null, TestToken);
        await store.WriteAsync(key, """{"balance":2}""", etag, TestToken);

        var act = async () => await store.ClearAsync(key, etag, TestToken);
        await act.Should().ThrowAsync<ActorSnapshotConcurrencyException>();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Write_WithETagFromAClearedLineage_Throws(StoreHost kind) {
        // The ABA regression: a stale activation holds an ETag, someone else clears and re-creates
        // the snapshot. With a constant create version the re-created lineage could reach the very
        // version the stale writer holds, so its guarded write silently overwrote a snapshot it
        // never observed. Lineage-unique create versions make it fail loudly instead.
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IActorSnapshotStore>();
        var key = NewKey();
        var staleETag = await store.WriteAsync(key, """{"balance":1}""", null, TestToken);

        await store.ClearAsync(key, staleETag, TestToken);
        var newETag = await store.WriteAsync(key, """{"balance":100}""", null, TestToken);
        newETag.Should().NotBe(staleETag);

        var act = async () => await store.WriteAsync(key, """{"balance":2}""", staleETag, TestToken);
        await act.Should().ThrowAsync<ActorSnapshotConcurrencyException>();

        // The re-created lineage is untouched by the stale writer.
        (await store.ReadAsync(key, TestToken))!.Payload.Should().Contain("100");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Payload_IsStoredAsQueryableJsonb(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IActorSnapshotStore>();
        var key = NewKey();
        await store.WriteAsync(key, """{"stage":"shipped","attempts":3}""", null, TestToken);

        // The ops story: actor state is inspectable with plain SQL over the jsonb column.
        var stage = await host.ScalarAsync<string>(
            "SELECT state->>'stage' FROM elarion_actor_snapshots WHERE actor_name = $1 AND actor_key = $2",
            key.ActorName, key.Key);
        stage.Should().Be("shipped");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task StateReader_ReadsTypedSnapshots_WithoutActivatingAnActor(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IActorSnapshotStore>();
        var reader = host.Services.GetRequiredService<IActorStateReader>();
        var key = NewKey();

        (await reader.ReadAsync<ActorStateTests.VaultState>(key, TestToken)).Should().BeNull();

        await store.WriteAsync(key, """{"balance":7}""", null, TestToken);
        var state = await reader.ReadAsync<ActorStateTests.VaultState>(key, TestToken);
        state.Should().NotBeNull();
        state!.Balance.Should().Be(7);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ConcurrentCreate_OnTwoNodes_ExactlyOneWins(StoreHost kind) {
        var nodeA = await fixture.GetHostAsync(kind);
        await using var nodeB = fixture.CreatePeer(nodeA);
        var key = NewKey();

        var results = await Task.WhenAll(
            TryCreateAsync(nodeA.Services.GetRequiredService<IActorSnapshotStore>(), key, "a"),
            TryCreateAsync(nodeB.Services.GetRequiredService<IActorSnapshotStore>(), key, "b"));

        results.Count(created => created).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Write_InsideARequestUnitOfWork_IsItsOwnCommit(StoreHost kind) {
        // Actor turns run outside any handler scope: a snapshot write commits on a session of its own, so a request's
        // rollback around it neither discards it nor holds its row lock.
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IActorSnapshotStore>();
        var key = NewKey();
        var tag = Guid.NewGuid().ToString("N");

        await using var scope = host.CreateScope();
        await using (var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, TestToken)) {
            await scope.WriteBusinessRowAsync(tag, TestToken);
            await store.WriteAsync(key, """{"balance":9}""", null, TestToken);
            await transaction.RollbackAsync(TestToken);
        }

        (await host.CountBusinessRowsAsync(tag)).Should().Be(0);
        (await store.ReadAsync(key, TestToken))!.Payload.Should().Contain("9");
    }

    private static async Task<bool> TryCreateAsync(IActorSnapshotStore store, ActorSnapshotKey key, string node) {
        try {
            await store.WriteAsync(key, $$"""{"node":"{{node}}"}""", null, TestToken);
            return true;
        }
        catch (ActorSnapshotConcurrencyException) {
            return false;
        }
    }

    private static ActorSnapshotKey NewKey() {
        return new ActorSnapshotKey("Vault", Guid.CreateVersion7().ToString());
    }
}
