using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Stores;
using Elarion.Tests.Coordination;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Caching;

/// <summary>
/// The handler cache in a host with several stores (ADR-0327): a hit never runs the handler, so it never opens the store, and the
/// physical key and tags carry the store themselves. An invalidation evicts in its store (and in the application's own one), one in
/// the application's own store or in none evicts everywhere, and a scope in no store bypasses the cache.
/// </summary>
public sealed class HandlerCacheStoreTests {
    private static readonly StoreScope StoreA = StoreScope.Of("store-a");
    private static readonly StoreScope StoreB = StoreScope.Of("store-b");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task GlobalScopedEntry_IsNeverServedInAnotherStore() {
        await using var provider = CreateProvider(new MutableCurrentUser());
        var factoryCalls = 0;

        var forA = await ReadAsync(provider, StoreA, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "for-a";
        });
        var forB = await ReadAsync(provider, StoreB, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "for-b";
        });
        var againForA = await ReadAsync(provider, StoreA, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "unused";
        });

        forA.Should().Be("for-a");
        forB.Should().Be("for-b", "store B must never observe the cached entry of store A");
        againForA.Should().Be("for-a", "the entry is still shared by every caller in store A");
        factoryCalls.Should().Be(2);
    }

    [Fact]
    public async Task CurrentUserScopedEntry_IsNotSharedAcrossTheStoresOfTheSameUser() {
        await using var provider = CreateProvider(new MutableCurrentUser { UserId = "member-of-both" });
        var factoryCalls = 0;

        var inA = await ReadAsync(provider, StoreA, HandlerCacheScope.CurrentUser, () => {
            factoryCalls++;
            return "in-a";
        });
        var inB = await ReadAsync(provider, StoreB, HandlerCacheScope.CurrentUser, () => {
            factoryCalls++;
            return "in-b";
        });

        inA.Should().Be("in-a");
        inB.Should().Be("in-b", "a user's entry in store A must not answer the same user's read in store B");
        factoryCalls.Should().Be(2);
    }

    [Fact]
    public async Task GlobalInvalidation_EvictsEveryUsersEntryInTheStore_AndLeavesTheOtherStoresCached() {
        var user = new MutableCurrentUser();
        await using var provider = CreateProvider(user);
        var factoryCalls = 0;

        user.UserId = "user-a";
        await ReadAsync(provider, StoreA, HandlerCacheScope.CurrentUser, () => {
            factoryCalls++;
            return "a-of-store-a";
        });
        user.UserId = "user-c";
        await ReadAsync(provider, StoreB, HandlerCacheScope.CurrentUser, () => {
            factoryCalls++;
            return "c-of-store-b";
        });
        factoryCalls.Should().Be(2);

        // Another user of store A runs the mutating command; [CacheInvalidate] defaults to Global.
        user.UserId = "user-b";
        await InvalidateAsync(provider, StoreA, HandlerCacheScope.Global);

        user.UserId = "user-a";
        var refreshed = await ReadAsync(provider, StoreA, HandlerCacheScope.CurrentUser, () => {
            factoryCalls++;
            return "a-of-store-a-2";
        });
        user.UserId = "user-c";
        var untouched = await ReadAsync(provider, StoreB, HandlerCacheScope.CurrentUser, () => {
            factoryCalls++;
            return "unused";
        });

        refreshed.Should().Be("a-of-store-a-2", "a Global invalidation evicts every user's entry in the store");
        untouched.Should().Be("c-of-store-b", "the writes of one store must not flush the cache of another");
        factoryCalls.Should().Be(3);
    }

    [Fact]
    public async Task TheApplicationsOwnStore_HasItsOwnNamespace() {
        await using var provider = CreateProvider(new MutableCurrentUser());
        var factoryCalls = 0;

        var spanning = await ReadAsync(provider, StoreScope.Own, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "every-store";
        });
        var forA = await ReadAsync(provider, StoreA, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "for-a";
        });
        var spanningAgain = await ReadAsync(provider, StoreScope.Own, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "unused";
        });

        spanning.Should().Be("every-store");
        forA.Should().Be("for-a", "a result of the application's own store must never answer a read in another");
        spanningAgain.Should().Be("every-store");
        factoryCalls.Should().Be(2);
    }

    [Fact]
    public async Task AnInvalidationInAStore_EvictsTheEntriesOfTheApplicationsOwnStore() {
        await using var provider = CreateProvider(new MutableCurrentUser());
        var factoryCalls = 0;

        await ReadAsync(provider, StoreScope.Own, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "every-store";
        });

        // A read in the application's own store may have gathered what store A holds.
        await InvalidateAsync(provider, StoreA, HandlerCacheScope.Global);

        var spanning = await ReadAsync(provider, StoreScope.Own, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "every-store-2";
        });
        spanning.Should().Be("every-store-2");
        factoryCalls.Should().Be(2);
    }

    [Fact]
    public async Task AnInvalidationInTheApplicationsOwnStore_EvictsEveryStore() {
        var user = new MutableCurrentUser();
        await using var provider = CreateProvider(user);
        var factoryCalls = 0;

        await ReadAsync(provider, StoreA, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "for-a";
        });
        await ReadAsync(provider, StoreB, HandlerCacheScope.CurrentUser, () => {
            factoryCalls++;
            return "for-b";
        });

        await InvalidateAsync(provider, StoreScope.Own, HandlerCacheScope.Global);

        var forA = await ReadAsync(provider, StoreA, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "for-a-2";
        });
        var forB = await ReadAsync(provider, StoreB, HandlerCacheScope.CurrentUser, () => {
            factoryCalls++;
            return "for-b-2";
        });

        forA.Should().Be("for-a-2");
        forB.Should().Be("for-b-2");
        factoryCalls.Should().Be(4);
    }

    [Fact]
    public async Task AScopeInNoStore_BypassesTheCache() {
        await using var provider = CreateProvider(new MutableCurrentUser());
        var factoryCalls = 0;

        await ReadAsync(provider, StoreA, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "for-a";
        });
        var first = await ReadAsync(provider, StoreScope.None, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "no-store-1";
        });
        var second = await ReadAsync(provider, StoreScope.None, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "no-store-2";
        });

        first.Should().Be("no-store-1", "a caller in no store must never see a store's entry");
        second.Should().Be("no-store-2", "nothing is stored for a caller in no store");
        factoryCalls.Should().Be(3);
    }

    [Fact]
    public async Task AnInvalidationInNoStore_EvictsEveryStore() {
        await using var provider = CreateProvider(new MutableCurrentUser());
        var factoryCalls = 0;

        await ReadAsync(provider, StoreA, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "for-a";
        });

        // Nothing says what the command changed, so nobody keeps what it may have made old.
        await InvalidateAsync(provider, StoreScope.None, HandlerCacheScope.Global);

        var forA = await ReadAsync(provider, StoreA, HandlerCacheScope.Global, () => {
            factoryCalls++;
            return "for-a-2";
        });
        forA.Should().Be("for-a-2");
        factoryCalls.Should().Be(2);
    }

    // What leaves the node can be read by every role that may connect to the database, so it names no store and no user.
    [Fact]
    public async Task AnEviction_NamesTheStoreAndTheUserAsAHashOnly() {
        var channel = new OutsideChannel();
        await using var log = new HintLogOf(channel.AddNode());
        await using var provider = CreateProvider(new MutableCurrentUser { UserId = "user-a" }, channel.AddNode());
        var user = Hash("user-a");
        var store = Hash("store-a");

        await InvalidateAsync(provider, StoreA, HandlerCacheScope.Global);
        await InvalidateAsync(provider, StoreA, HandlerCacheScope.CurrentUser);
        await InvalidateAsync(provider, StoreScope.Own, HandlerCacheScope.Global);

        await log.HasAsync(
            $"""["store:{store}:global:tag:clients","store:own:global:tag:clients"]""",
            $"""["store:{store}:user:{user}:tag:clients","store:own:user:{user}:tag:clients"]""",
            """["global:tag:clients"]""");
    }

    /// <summary>One request: a fresh DI scope in <paramref name="store"/>.</summary>
    private static async Task<string> ReadAsync(
        ServiceProvider provider,
        StoreScope store,
        HandlerCacheScope scope,
        Func<string> factory) {
        await using var request = provider.CreateAsyncScope();
        request.ServiceProvider.EnterStore(store);
        var cache = request.ServiceProvider.GetRequiredService<IHandlerCache>();

        return await cache.GetOrCreateAsync(
            new TestCachePolicy<Request, string>("scope-test", scope, "clients"),
            new Request { Id = 1 },
            _ => ValueTask.FromResult(factory()),
            Ct);
    }

    private static async Task InvalidateAsync(
        ServiceProvider provider,
        StoreScope store,
        HandlerCacheScope scope) {
        await using var request = provider.CreateAsyncScope();
        request.ServiceProvider.EnterStore(store);
        var cache = request.ServiceProvider.GetRequiredService<IHandlerCache>();

        await cache.InvalidateWithCommitAsync(new TestEviction(scope, "clients"), Ct);
    }

    private static ServiceProvider CreateProvider(
        MutableCurrentUser user,
        INodeHints? hints = null) {
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUser>(user);
        if (hints is not null) services.AddSingleton(hints);
        services.AddTestStores();
        services.AddElarionHandlerCaching();
        return services.BuildServiceProvider();
    }

    private static string Hash(string value) {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private sealed record Request {
        public int Id { get; init; }
    }

    private sealed class MutableCurrentUser : ICurrentUser {
        public string UserId { get; set; } = "user-a";
        public string? Email => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => true;

        public bool IsInRole(string role) {
            return false;
        }
    }

    /// <summary>What another node hears on the channel of the evictions.</summary>
    private sealed class HintLogOf : INodeHintListener, IAsyncDisposable {
        private readonly IAsyncDisposable _listening;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _heard = new();

        public HintLogOf(INodeHints hints) {
            _listening = hints.Listen("elarion_cache", this);
        }

        public void Received(string text) {
            _heard.Enqueue(text);
        }

        public void Listening() {
        }

        public async Task HasAsync(params string[] texts) {
            await Wait.UntilAsync(() => _heard.Count >= texts.Length, describe: () => string.Join("\n", _heard));
            _heard.Should().Equal(texts);
        }

        public ValueTask DisposeAsync() {
            return _listening.DisposeAsync();
        }
    }
}
