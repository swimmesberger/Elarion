using AwesomeAssertions;
using Elarion.Blobs;
using Elarion.Tests.Infrastructure;
using Xunit;
using static Elarion.Tests.Blobs.BlobTestContent;

namespace Elarion.Tests.Blobs;

/// <summary>
/// Integration tests for the PostgreSQL blob store's listing on the SQL session (ADR-0145), in both hosts: flat prefix
/// listing with keyset pagination in ordinal order, delimiter roll-up into virtual directories, lifecycle-state
/// filtering, and container enumeration. Each test uses a container of its own. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlBlobListingIntegrationTests(PostgreSqlBlobStoreFixture fixture)
    : IClassFixture<PostgreSqlBlobStoreFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ListAsync_Flat_PagesInOrdinalOrderWithPrefix(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var container = await SeedTreeAsync(store);

        var first = await store.ListAsync(
            new BlobListRequest { Container = container, Prefix = "docs/", PageSize = 2 }, Ct);

        first.Blobs.Select(b => b.Name).Should().Equal("docs/1.txt", "docs/2.txt");
        first.Prefixes.Should().BeEmpty();
        first.Blobs.Should().OnlyContain(b => b.State == BlobLifecycleState.Committed && b.Container == container);
        first.ContinuationToken.Should().NotBeNull();

        var second = await store.ListAsync(
            new BlobListRequest {
                Container = container, Prefix = "docs/", PageSize = 2, ContinuationToken = first.ContinuationToken
            },
            Ct);

        second.Blobs.Select(b => b.Name).Should().Equal("docs/sub/3.txt");
        second.ContinuationToken.Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ListAsync_WithDelimiter_RollsUpVirtualDirectories(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var container = await SeedTreeAsync(store);

        var root = await store.ListAsync(new BlobListRequest { Container = container, Delimiter = "/" }, Ct);
        root.Blobs.Select(b => b.Name).Should().Equal("a.txt", "z.txt");
        root.Prefixes.Should().Equal("docs/");
        root.ContinuationToken.Should().BeNull();

        var docs = await store.ListAsync(
            new BlobListRequest { Container = container, Prefix = "docs/", Delimiter = "/" }, Ct);
        docs.Blobs.Select(b => b.Name).Should().Equal("docs/1.txt", "docs/2.txt");
        docs.Prefixes.Should().Equal("docs/sub/");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ListAsync_HierarchyPagination_WalksMixedEntries(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var container = await SeedTreeAsync(store);

        // Root-level entries in ordinal order: "a.txt" (blob), "docs/" (prefix), "z.txt" (blob).
        var first = await store.ListAsync(
            new BlobListRequest { Container = container, Delimiter = "/", PageSize = 2 }, Ct);
        first.Blobs.Select(b => b.Name).Should().Equal("a.txt");
        first.Prefixes.Should().Equal("docs/");
        first.ContinuationToken.Should().NotBeNull();

        var second = await store.ListAsync(
            new BlobListRequest {
                Container = container, Delimiter = "/", PageSize = 2, ContinuationToken = first.ContinuationToken
            },
            Ct);
        second.Blobs.Select(b => b.Name).Should().Equal("z.txt");
        second.Prefixes.Should().BeEmpty();
        second.ContinuationToken.Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ListAsync_StateFilter_SelectsLifecycleState(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var container = $"c-{Guid.NewGuid():N}";
        await store.SaveAsync(NewRequest(container, "kept.bin"), new MemoryStream([1]), Ct);
        await store.SaveAsync(
            NewRequest(container, "staged.bin") with {
                InitialState = BlobLifecycleState.Pending,
                ExpiresAt = DateTimeOffset.UtcNow + TimeSpan.FromHours(1)
            },
            new MemoryStream([2]),
            Ct);

        var committed = await store.ListAsync(
            new BlobListRequest { Container = container, State = BlobLifecycleState.Committed }, Ct);
        committed.Blobs.Select(b => b.Name).Should().Equal("kept.bin");

        var pending = await store.ListAsync(
            new BlobListRequest { Container = container, State = BlobLifecycleState.Pending }, Ct);
        pending.Blobs.Select(b => b.Name).Should().Equal("staged.bin");
        pending.Blobs[0].State.Should().Be(BlobLifecycleState.Pending);

        var all = await store.ListAsync(new BlobListRequest { Container = container }, Ct);
        all.Blobs.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ListAsync_MissingContainer_ReturnsEmpty(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();

        var listing = await scope.Get<IBlobStore>().ListAsync(
            new BlobListRequest { Container = $"c-{Guid.NewGuid():N}" }, Ct);

        listing.Blobs.Should().BeEmpty();
        listing.Prefixes.Should().BeEmpty();
        listing.ContinuationToken.Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ListContainersAsync_IncludesSeededContainer(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IBlobStore>();
        var container = $"c-{Guid.NewGuid():N}";
        await store.SaveAsync(NewRequest(container, "a.bin"), new MemoryStream([1]), Ct);

        (await store.ListContainersAsync(Ct)).Should().Contain(container);
    }

    private static async Task<string> SeedTreeAsync(IBlobStore store) {
        var container = $"c-{Guid.NewGuid():N}";
        foreach (var name in new[] { "a.txt", "docs/1.txt", "docs/2.txt", "docs/sub/3.txt", "z.txt" })
            await store.SaveAsync(NewRequest(container, name), new MemoryStream([1]), Ct);

        return container;
    }
}
