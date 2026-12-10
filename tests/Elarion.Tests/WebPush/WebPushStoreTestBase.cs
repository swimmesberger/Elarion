using System.Globalization;
using System.Net;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Settings;
using Elarion.Settings.DataProtection;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.WebPush;
using Elarion.WebPush.Sql;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.WebPush;

/// <summary>
/// A database the Web Push stores on the SQL session run against in the shared store tests (ADR-0145: they keep their
/// tables on PostgreSQL and SQLite). One fixture per database hands out nodes per <see cref="StoreHost"/>: hosts of
/// their own on one shared database of that kind, whose tables the store's migration stream created.
/// </summary>
public interface IWebPushStoreFixture {
    /// <summary>
    /// A node: a host of <paramref name="kind"/> with services of its own on the shared database of that kind, with
    /// <paramref name="configure"/> added to the store's registration. The caller disposes it.
    /// </summary>
    Task<WebPushNode> NodeAsync(StoreHost kind, Action<IServiceCollection> configure);
}

/// <summary>One node of a Web Push deployment in the store tests.</summary>
public sealed class WebPushNode(StoreHostView host, IAsyncDisposable owner) : IAsyncDisposable {
    /// <summary>The node's root services.</summary>
    public IServiceProvider Services => host.Services;

    /// <summary>A request scope: its SQL session, which is its unit of work, and the stores on it.</summary>
    public StoreScope CreateScope() {
        return host.CreateScope();
    }

    /// <summary>The number of business rows a scope of this node wrote with <paramref name="tag"/>.</summary>
    public Task<long> CountBusinessRowsAsync(string tag) {
        return host.CountBusinessRowsAsync(tag);
    }

    public ValueTask DisposeAsync() {
        return owner.DisposeAsync();
    }
}

/// <summary>
/// The contract of the Web Push stores on the SQL session, <see cref="IPushSubscriptionStore"/> and
/// <see cref="IVapidKeyStore"/>, run once per supported database and in an EF Core host and an EF-free host: the upsert
/// and insert statements must behave the same on each, and the subscription store must work inside the caller's unit
/// of work on each. Tests in one class run one after another; those that need the key table to themselves clear it.
/// </summary>
public abstract class WebPushStoreTestBase(IWebPushStoreFixture fixture) {
    protected static CancellationToken TestToken => TestContext.Current.CancellationToken;

    // One key ring for every node, so nodes can read each other's rows.
    private static readonly ISettingValueProtector SharedProtector = NewProtector();

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SubscriptionStore_UpsertListRemove_Roundtrips(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        await using var scope = node.CreateScope();
        var store = scope.Get<IPushSubscriptionStore>();
        var user = NewId();
        using var subscriber = new TestPushSubscriber(NewEndpoint());
        var now = new DateTimeOffset(2026, 9, 25, 12, 0, 0, TimeSpan.Zero);

        await store.UpsertAsync(subscriber.ToSubscription(user) with {
            UserAgent = null, CreatedAt = now, LastSeenAt = now
        }, TestToken);

        var stored = (await store.ListByUsersAsync([user, NewId()], TestToken)).Single();
        stored.Endpoint.Should().Be(subscriber.Endpoint);
        stored.P256dh.Should().Be(subscriber.P256dh);
        stored.Auth.Should().Be(subscriber.Auth);
        stored.UserAgent.Should().BeNull();
        stored.CreatedAt.Should().Be(now);

        (await store.RemoveAsync(subscriber.Endpoint, cancellationToken: TestToken)).Should().BeTrue();
        (await store.ListByUsersAsync([user], TestToken)).Should().BeEmpty();
        (await store.RemoveAsync(subscriber.Endpoint, cancellationToken: TestToken)).Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SubscriptionStore_ListSubscribedUserIds_ReturnsDistinctOwnersSorted(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        await using var scope = node.CreateScope();
        var store = scope.Get<IPushSubscriptionStore>();
        var (alice, bob, carol) = ($"a-{NewId()}", $"b-{NewId()}", $"c-{NewId()}");
        using var phone = new TestPushSubscriber(NewEndpoint());
        using var laptop = new TestPushSubscriber(NewEndpoint());
        using var tablet = new TestPushSubscriber(NewEndpoint());
        await store.UpsertAsync(phone.ToSubscription(bob), TestToken);
        await store.UpsertAsync(laptop.ToSubscription(bob), TestToken);
        await store.UpsertAsync(tablet.ToSubscription(alice), TestToken);

        (await store.ListSubscribedUserIdsAsync(cancellationToken: TestToken))
            .Should().ContainInConsecutiveOrder(alice, bob).And.OnlyHaveUniqueItems();
        (await store.ListSubscribedUserIdsAsync([carol, bob, "nobody"], TestToken)).Should().Equal(bob);
        (await store.ListSubscribedUserIdsAsync([], TestToken)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SubscriptionStore_EmptyUserAgent_IsStoredAsNull(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        await using var scope = node.CreateScope();
        var store = scope.Get<IPushSubscriptionStore>();
        var user = NewId();
        using var subscriber = new TestPushSubscriber(NewEndpoint());

        await store.UpsertAsync(subscriber.ToSubscription(user) with { UserAgent = "" }, TestToken);

        (await store.ListByUsersAsync([user], TestToken)).Single().UserAgent.Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SubscriptionStore_ResubscribeUnderAnotherUser_ReassignsTheOneRow(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        await using var scope = node.CreateScope();
        var store = scope.Get<IPushSubscriptionStore>();
        var (alice, bob) = (NewId(), NewId());
        using var subscriber = new TestPushSubscriber(NewEndpoint());
        var first = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var refresh = first.AddDays(1);
        var reassign = first.AddDays(2);

        (await store.UpsertAsync(subscriber.ToSubscription(alice) with { CreatedAt = first, LastSeenAt = first }, TestToken))
            .Should().BeTrue();
        (await store.UpsertAsync(subscriber.ToSubscription(alice) with {
            UserAgent = "Firefox", CreatedAt = refresh, LastSeenAt = refresh
        }, TestToken)).Should().BeTrue();
        var refreshed = (await store.ListByUsersAsync([alice], TestToken)).Single();
        // The same browser, so the same auth secret: the owner change is allowed.
        (await store.UpsertAsync(subscriber.ToSubscription(bob) with { CreatedAt = reassign, LastSeenAt = reassign }, TestToken))
            .Should().BeTrue();

        refreshed.CreatedAt.Should().Be(first);
        refreshed.LastSeenAt.Should().Be(refresh);
        refreshed.UserAgent.Should().Be("Firefox");
        (await store.ListByUsersAsync([alice], TestToken)).Should().BeEmpty();
        var reassigned = (await store.ListByUsersAsync([bob], TestToken)).Single();
        reassigned.CreatedAt.Should().Be(reassign);
        (await CountAsync(scope.Session,
                new SqlStatement($"SELECT count(*) FROM elarion_push_subscriptions WHERE endpoint = {subscriber.Endpoint}")))
            .Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SubscriptionStore_AnotherUserWithoutTheAuthSecret_WritesNothing(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        await using var scope = node.CreateScope();
        var store = scope.Get<IPushSubscriptionStore>();
        var (alice, mallory) = (NewId(), NewId());
        var endpoint = NewEndpoint();
        using var victim = new TestPushSubscriber(endpoint);
        using var attacker = new TestPushSubscriber(endpoint);
        var first = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        await store.UpsertAsync(victim.ToSubscription(alice) with { UserAgent = "Safari", CreatedAt = first, LastSeenAt = first }, TestToken);

        var written = await store.UpsertAsync(attacker.ToSubscription(mallory) with {
            UserAgent = "curl", CreatedAt = first.AddDays(1), LastSeenAt = first.AddDays(1)
        }, TestToken);

        written.Should().BeFalse();
        (await store.ListByUsersAsync([mallory], TestToken)).Should().BeEmpty();
        var kept = (await store.ListByUsersAsync([alice], TestToken)).Single();
        kept.Should().Be(victim.ToSubscription(alice) with { UserAgent = "Safari", CreatedAt = first, LastSeenAt = first });
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SubscriptionStore_ConcurrentSubscribesFromDifferentUsers_LeaveExactlyOneOwner(StoreHost kind) {
        var endpoint = NewEndpoint();
        var subscribers = Enumerable.Range(0, 6).Select(_ => new TestPushSubscriber(endpoint)).ToArray();
        var users = subscribers.Select(_ => NewId()).ToArray();
        // Independent nodes, each writing on a connection of its own.
        var nodes = await Task.WhenAll(subscribers.Select(_ => NodeAsync(kind)));
        try {
            var written = await Task.WhenAll(nodes.Select((node, i) => Task.Run(async () => {
                await using var scope = node.CreateScope();
                return await scope.Get<IPushSubscriptionStore>()
                    .UpsertAsync(subscribers[i].ToSubscription(users[i]), TestToken);
            }, TestToken)));

            written.Count(w => w).Should().Be(1);
            var winner = Array.IndexOf(written, true);
            await using var scope = nodes[0].CreateScope();
            var stored = (await scope.Get<IPushSubscriptionStore>().ListByUsersAsync(users, TestToken)).Single();
            stored.UserId.Should().Be(users[winner]);
            stored.Auth.Should().Be(subscribers[winner].Auth);
        }
        finally {
            foreach (var node in nodes) await node.DisposeAsync();
            foreach (var subscriber in subscribers) subscriber.Dispose();
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SubscriptionStore_RemoveWithOwner_LeavesOtherUsersSubscription(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        await using var scope = node.CreateScope();
        var store = scope.Get<IPushSubscriptionStore>();
        var owner = NewId();
        using var subscriber = new TestPushSubscriber(NewEndpoint());
        await store.UpsertAsync(subscriber.ToSubscription(owner), TestToken);

        (await store.RemoveAsync(subscriber.Endpoint, NewId(), TestToken)).Should().BeFalse();
        (await store.RemoveAsync(subscriber.Endpoint, owner, TestToken)).Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SubscriptionStore_InTheUnitOfWork_CommitsAndRollsBackWithTheBusinessWrite(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        var user = NewId();
        using var discarded = new TestPushSubscriber(NewEndpoint());
        using var kept = new TestPushSubscriber(NewEndpoint());
        var (discardedTag, keptTag) = (NewId(), NewId());

        // What a command handler does under the transaction decorator: the unit of work opens a transaction on the
        // scope's session, the handler writes a business row and subscribes through the store. On SQLite that
        // transaction holds the only write lock, so a store writing on a connection of its own would wait for it.
        foreach (var (subscriber, tag, commit) in new[] { (discarded, discardedTag, false), (kept, keptTag, true) }) {
            await using var scope = node.CreateScope();
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, TestToken);
            var store = scope.Get<IPushSubscriptionStore>();

            await scope.WriteBusinessRowAsync(tag, TestToken);
            await store.UpsertAsync(subscriber.ToSubscription(user), TestToken);
            (await store.ListByUsersAsync([user], TestToken)).Should().Contain(s => s.Endpoint == subscriber.Endpoint);

            if (commit) await transaction.CommitAsync(TestToken);
            else await transaction.RollbackAsync(TestToken);
        }

        await using var verify = node.CreateScope();
        (await verify.Get<IPushSubscriptionStore>().ListByUsersAsync([user], TestToken))
            .Select(s => s.Endpoint).Should().Equal(kept.Endpoint);
        (await node.CountBusinessRowsAsync(discardedTag)).Should().Be(0);
        (await node.CountBusinessRowsAsync(keptTag)).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Sender_ManyDeadSubscriptions_AreAllRemovedInOneSend(StoreHost kind) {
        var pushService = new FakePushService();
        await using var node = await NodeAsync(kind, pushService);
        var user = NewId();
        var subscribers = Enumerable.Range(0, 6).Select(_ => new TestPushSubscriber(NewEndpoint())).ToList();
        try {
            await using var scope = node.CreateScope();
            var store = scope.Get<IPushSubscriptionStore>();
            foreach (var subscriber in subscribers) {
                pushService.Respond(subscriber.Endpoint, HttpStatusCode.Gone);
                await store.UpsertAsync(subscriber.ToSubscription(user), TestToken);
            }

            // The deliveries run in parallel; the removals share the scope's one session, which takes one operation
            // at a time.
            var result = await scope.Get<IWebPushSender>().SendToUsersAsync(
                [user], new WebPushMessage { Title = "Gone", Body = "Every endpoint answers 410." }, TestToken);

            result.Should().Be(new WebPushResult { Attempted = 6, Removed = 6 });
            (await store.ListByUsersAsync([user], TestToken)).Should().BeEmpty();
        }
        finally {
            foreach (var subscriber in subscribers) subscriber.Dispose();
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task VapidKeyStore_ConcurrentFirstUse_AllNodesAdoptOneWinner(StoreHost kind) {
        await ClearKeysAsync(kind);

        // Independent nodes: each resolves through its own key provider.
        var nodes = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => NodeAsync(kind)));
        try {
            var keys = await Task.WhenAll(nodes.Select(node =>
                node.Services.GetRequiredService<IVapidKeyProvider>().GetAsync(TestToken).AsTask()));

            keys.Distinct().Should().ContainSingle();
            (await nodes[0].Services.GetRequiredService<IVapidKeyStore>().GetAsync(TestToken)).Should().Be(keys[0]);
        }
        finally {
            foreach (var node in nodes) await node.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task VapidKeyPair_IsResolvedWhenTheHostStarts(StoreHost kind) {
        await ClearKeysAsync(kind);

        await using var node = await NodeAsync(kind);
        foreach (var hosted in node.Services.GetServices<IHostedService>()) await hosted.StartAsync(TestToken);

        // Stored before any request could first need it — and so never inside a request's transaction.
        (await node.Services.GetRequiredService<IVapidKeyStore>().GetAsync(TestToken)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task VapidKeyStore_PrivateKey_IsProtectedAtRestAndRoundtrips(StoreHost kind) {
        await ClearKeysAsync(kind);
        await using var node = await NodeAsync(kind);

        var keys = await node.Services.GetRequiredService<IVapidKeyProvider>().GetAsync(TestToken);

        var row = await ReadKeyRowAsync(node);
        row.PublicKey.Should().Be(keys.PublicKey);
        row.PrivateKey.Should().NotBe(keys.PrivateKey).And.NotContain(keys.PrivateKey);
        row.Protection.Should().Be(DataProtectionSettingValueProtector.SchemeId);
        (await node.Services.GetRequiredService<IVapidKeyStore>().GetAsync(TestToken)).Should().Be(keys);
        await using var otherNode = await NodeAsync(kind);
        (await otherNode.Services.GetRequiredService<IVapidKeyStore>().GetAsync(TestToken))!.PrivateKey
            .Should().Be(keys.PrivateKey);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task VapidKeyStore_LegacyPlaintextRow_IsAcceptedAndReprotectedInPlace(StoreHost kind) {
        await ClearKeysAsync(kind);
        var legacy = VapidKeys.Generate();
        await using var node = await NodeAsync(kind);
        await using (var scope = node.CreateScope()) {
            await scope.Session.ExecuteAsync(
                $"""
                 INSERT INTO elarion_vapid_keys (name, public_key, private_key, protection, created_on_utc)
                 VALUES ({VapidKeyRow.DefaultName}, {legacy.PublicKey}, {legacy.PrivateKey}, NULL, {DateTimeOffset.UtcNow})
                 """, TestToken);
        }

        var resolved = await node.Services.GetRequiredService<IVapidKeyProvider>().GetAsync(TestToken);

        resolved.Should().Be(legacy);
        var row = await ReadKeyRowAsync(node);
        row.Protection.Should().Be(DataProtectionSettingValueProtector.SchemeId);
        row.PrivateKey.Should().NotContain(legacy.PrivateKey);
        (await node.Services.GetRequiredService<IVapidKeyStore>().GetAsync(TestToken)).Should().Be(legacy);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task VapidKeyStore_UnreadablePayload_FailsClosedInsteadOfGeneratingAReplacement(StoreHost kind) {
        await ClearKeysAsync(kind);
        await using (var first = await NodeAsync(kind))
            await first.Services.GetRequiredService<IVapidKeyProvider>().GetAsync(TestToken);

        // A different key ring cannot read the row; it must not mint a new pair over the stored one.
        await using var foreign = await NodeAsync(kind, protector: NewProtector());
        var act = async () => await foreign.Services.GetRequiredService<IVapidKeyProvider>().GetAsync(TestToken);

        await act.Should().ThrowAsync<SettingProtectionException>();
        await using (var scope = foreign.CreateScope())
            (await CountAsync(scope.Session, SqlStatement.Verbatim("SELECT count(*) FROM elarion_vapid_keys"))).Should().Be(1);
        await ClearKeysAsync(kind);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task VapidKeyStore_ACustomStoreRegisteredAfterwards_NeedsNoProtector(StoreHost kind) {
        await using var node = await fixture.NodeAsync(kind, services => {
            services.AddSingleton<IVapidKeyStore, InMemoryVapidKeyStore>();
        });

        var keys = await node.Services.GetRequiredService<IVapidKeyProvider>().GetAsync(TestToken);

        keys.PublicKey.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task VapidKeyStore_WorksWithTheShippedDataProtectionRegistration(StoreHost kind) {
        await ClearKeysAsync(kind);
        await using var node = await fixture.NodeAsync(kind, services => {
            services.AddElarionSettingsDataProtection(o => o.ReprotectOnStartup = false);
        });

        try {
            var keys = await node.Services.GetRequiredService<IVapidKeyProvider>().GetAsync(TestToken);

            (await node.Services.GetRequiredService<IVapidKeyStore>().GetAsync(TestToken)).Should().Be(keys);
        }
        finally {
            // This node has a key ring of its own: its protected row must not outlive it for the shared-ring tests.
            await ClearKeysAsync(kind);
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task VapidKeyStore_Import_RoundtripsTheExactPairUnderTheStoresOwnProtection(StoreHost kind) {
        await ClearKeysAsync(kind);
        await using var node = await NodeAsync(kind);
        var store = node.Services.GetRequiredService<IVapidKeyStore>();
        var known = VapidKeys.Generate();

        (await store.ImportAsync(known, cancellationToken: TestToken)).Should().Be(VapidKeyImportResult.Imported);

        var read = await store.GetAsync(TestToken);
        read!.PublicKey.Should().Be(known.PublicKey);
        read.PrivateKey.Should().Be(known.PrivateKey);
        var row = await ReadKeyRowAsync(node);
        row.PrivateKey.Should().NotContain(known.PrivateKey);
        row.Protection.Should().Be(DataProtectionSettingValueProtector.SchemeId);
        (await node.Services.GetRequiredService<IVapidKeyProvider>().GetAsync(TestToken)).Should().Be(known);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task VapidKeyStore_Import_SamePairIsANoOp_DifferentPairIsRefusedUnlessOverwritten(StoreHost kind) {
        await ClearKeysAsync(kind);
        await using var node = await NodeAsync(kind);
        var store = node.Services.GetRequiredService<IVapidKeyStore>();
        var known = VapidKeys.Generate();
        var other = VapidKeys.Generate();
        await store.ImportAsync(known, cancellationToken: TestToken);

        (await store.ImportAsync(known, cancellationToken: TestToken)).Should().Be(VapidKeyImportResult.Unchanged);
        (await store.ImportAsync(other, cancellationToken: TestToken)).Should().Be(VapidKeyImportResult.Refused);
        (await store.GetAsync(TestToken)).Should().Be(known);

        (await store.ImportAsync(other, overwrite: true, TestToken)).Should().Be(VapidKeyImportResult.Replaced);
        (await store.GetAsync(TestToken)).Should().Be(other);
        await using var scope = node.CreateScope();
        (await CountAsync(scope.Session, SqlStatement.Verbatim("SELECT count(*) FROM elarion_vapid_keys"))).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task VapidKeyStore_Import_ConcurrentNodesLeaveExactlyOneWinner(StoreHost kind) {
        await ClearKeysAsync(kind);
        var candidates = Enumerable.Range(0, 6).Select(_ => VapidKeys.Generate()).ToArray();
        var nodes = await Task.WhenAll(candidates.Select(_ => NodeAsync(kind)));
        try {
            var results = await Task.WhenAll(nodes.Select((node, i) =>
                node.Services.GetRequiredService<IVapidKeyStore>()
                    .ImportAsync(candidates[i], cancellationToken: TestToken).AsTask()));

            results.Count(r => r == VapidKeyImportResult.Imported).Should().Be(1);
            results.Count(r => r == VapidKeyImportResult.Refused).Should().Be(candidates.Length - 1);
            var winner = await nodes[0].Services.GetRequiredService<IVapidKeyStore>().GetAsync(TestToken);
            candidates.Should().Contain(winner!);
        }
        finally {
            foreach (var node in nodes) await node.DisposeAsync();
        }
    }

    private async Task ClearKeysAsync(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        await using var scope = node.CreateScope();
        await scope.Session.ExecuteAsync($"DELETE FROM elarion_vapid_keys", TestToken);
    }

    private static async Task<VapidKeyRow> ReadKeyRowAsync(WebPushNode node) {
        await using var scope = node.CreateScope();
        return (await scope.Session.FindAsync(VapidKeyRow.ByKey(VapidKeyRow.DefaultName), TestToken))!;
    }

    private static async Task<long> CountAsync(ISqlSession session, SqlStatement sql) {
        return Convert.ToInt64(await session.ExecuteScalarAsync<object>(sql, TestToken), CultureInfo.InvariantCulture);
    }

    private static ISettingValueProtector NewProtector() {
        return new DataProtectionSettingValueProtector(new EphemeralDataProtectionProvider());
    }

    /// <summary>
    /// A node with the shared key ring (or <paramref name="protector"/>), and — when given — the fake push service
    /// behind the sender's HTTP client.
    /// </summary>
    private protected Task<WebPushNode> NodeAsync(StoreHost kind, FakePushService? pushService = null,
        ISettingValueProtector? protector = null) {
        return fixture.NodeAsync(kind, services => {
            services.AddSingleton(protector ?? SharedProtector);
            if (pushService is not null)
                services.AddHttpClient(WebPushOptions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(pushService.CreateHandler);
        });
    }

    protected static string NewId() {
        return Guid.CreateVersion7().ToString("N");
    }

    protected static string NewEndpoint() {
        return $"https://fcm.googleapis.com/fcm/send/{NewId()}";
    }
}
