using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Settings;
using Elarion.Settings.DataProtection;
using Elarion.Tests.Infrastructure;
using Elarion.WebPush;
using Elarion.WebPush.Sql;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.WebPush;

public sealed class PostgreSqlWebPushQueueFixture : PostgreSqlStoreFixture, IWebPushStoreFixture {
    /// <inheritdoc />
    public async Task<WebPushNode> NodeAsync(StoreHost kind, Action<IServiceCollection> configure) {
        var peer = CreatePeer(await GetHostAsync(kind), configure);
        return new WebPushNode(StoreHostView.Of(peer), peer);
    }

    protected override void AddStore(IServiceCollection services) {
        WebPushQueueTests.Add(services);
    }
}

public sealed class SqliteWebPushQueueFixture : SqliteStoreFixture, IWebPushStoreFixture {
    /// <inheritdoc />
    public async Task<WebPushNode> NodeAsync(StoreHost kind, Action<IServiceCollection> configure) {
        var peer = CreatePeer(await GetHostAsync(kind), configure);
        return new WebPushNode(StoreHostView.Of(peer), peer);
    }

    protected override void AddStore(IServiceCollection services) {
        WebPushQueueTests.Add(services);
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlWebPushQueueTests(PostgreSqlWebPushQueueFixture fixture)
    : WebPushQueueTests(fixture), IClassFixture<PostgreSqlWebPushQueueFixture>;

public sealed class SqliteWebPushQueueTests(SqliteWebPushQueueFixture fixture)
    : WebPushQueueTests(fixture), IClassFixture<SqliteWebPushQueueFixture>;

/// <summary>An enqueued notification (spec 0123), sent through the queue's own claim, retry and end.</summary>
public abstract class WebPushQueueTests(IWebPushStoreFixture fixture) {
    private static readonly WebPushMessage Message = new() {
        Title = "Deploy failed", Body = "api@4f2c1e failed.", Url = "/deploys/4f2c1e", Tag = "deploy-4f2c1e", Urgency = WebPushUrgency.High
    };

    private readonly FakePushService _pushService = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static void Add(IServiceCollection services) {
        services.AddElarionSqlWebPush(static options => options.Subject = "mailto:ops@example.com");
        services.AddElarionQueues(configure: static options => {
            options.RunWorker = false;
            options.RetryDelay = static _ => TimeSpan.FromSeconds(10);
        });
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0123_FR001_FR002_FR003_ADeviceThatFailed_IsTriedAgainAlone(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        var user = NewId();
        using var phone = await SubscribeAsync(node, user);
        using var laptop = await SubscribeAsync(node, user);
        _pushService.Respond(phone.Endpoint, HttpStatusCode.BadGateway);

        (await EnqueueAsync(node, [user, user, "nobody"], Message)).Should().Be(2);
        await RunAsync(node);
        Sent(phone).Should().Be(1);
        Sent(laptop).Should().Be(1);

        _pushService.Respond(phone.Endpoint, HttpStatusCode.Created);
        _time.Advance(TimeSpan.FromSeconds(10));
        await RunAsync(node);

        Sent(phone).Should().Be(2);
        Sent(laptop).Should().Be(1);
        using var payload = JsonDocument.Parse(phone.Decrypt(_pushService.Requests.Last().Body));
        payload.RootElement.GetProperty("title").GetString().Should().Be(Message.Title);
        payload.RootElement.GetProperty("url").GetString().Should().Be(Message.Url);
        payload.RootElement.GetProperty("tag").GetString().Should().Be(Message.Tag);
        _pushService.Requests.Last().Headers["Urgency"].Should().Be("high");
        (await MessagesAsync(node)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0123_FR003_ABusyPushService_IsAskedAgainAtTheTimeItNames_WithoutAnAttempt(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        var user = NewId();
        using var phone = await SubscribeAsync(node, user);
        _pushService.Respond(phone.Endpoint, HttpStatusCode.TooManyRequests, retryAfter: TimeSpan.FromMinutes(5));

        await EnqueueAsync(node, [user], Message);
        await RunAsync(node);
        var waiting = (await MessagesAsync(node)).Single();
        _time.Advance(TimeSpan.FromMinutes(4));
        await RunAsync(node);
        Sent(phone).Should().Be(1);

        _pushService.Respond(phone.Endpoint, HttpStatusCode.Created);
        _time.Advance(TimeSpan.FromMinutes(1));
        await RunAsync(node);

        Sent(phone).Should().Be(2);
        waiting.State.Should().Be(MessageState.Waiting);
        waiting.Attempts.Should().Be(0);
        waiting.Postponement!.Reason.Should().Contain("429");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0123_FR001_ARolledBackTransaction_SendsNothing(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        var user = NewId();
        using var phone = await SubscribeAsync(node, user);

        await using (var scope = node.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IWebPushQueue>().EnqueueToUsersAsync([user], Message, Ct)).Should().Be(1);
            await transaction.RollbackAsync(Ct);
        }

        await RunAsync(node);

        _pushService.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "{\"reason\":\"BadJwtToken\"}")]
    [InlineData(HttpStatusCode.BadRequest, "malformed")]
    public async Task Spec0123_FR004_ARefusal_IsADeadMessageWithTheReason_AndKeepsTheSubscription(HttpStatusCode status, string reason) {
        await using var node = await NodeAsync(StoreHost.Sql);
        var user = NewId();
        using var phone = await SubscribeAsync(node, user);
        _pushService.Respond(phone.Endpoint, status, reason);

        await EnqueueAsync(node, [user], Message);
        await RunAsync(node);

        var dead = (await MessagesAsync(node)).Single();
        dead.State.Should().Be(MessageState.Dead);
        dead.Error!.Code.Should().Be(WebPushErrorCodes.Refused);
        dead.Error.Message.Should().Contain(((int)status).ToString()).And.Contain(reason);
        (await SubscriptionsAsync(node, user)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0123_FR005_ADeviceThatIsGone_LosesItsSubscription_AndTheMessageIsDone(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        var user = NewId();
        using var phone = await SubscribeAsync(node, user);
        _pushService.Respond(phone.Endpoint, HttpStatusCode.Gone);

        await EnqueueAsync(node, [user], Message);
        await RunAsync(node);

        (await SubscriptionsAsync(node, user)).Should().BeEmpty();
        (await MessagesAsync(node)).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0123_FR006_AnAttempt_TellsTheTimeThatIsLeft_AndNoneIsMadeOnceItPassed() {
        await using var node = await NodeAsync(StoreHost.Sql);
        var user = NewId();
        using var phone = await SubscribeAsync(node, user);
        _pushService.Respond(phone.Endpoint, HttpStatusCode.InternalServerError);

        await EnqueueAsync(node, [user], Message with { TimeToLive = TimeSpan.FromMinutes(10) });
        await RunAsync(node);
        _time.Advance(TimeSpan.FromMinutes(4));
        await RunAsync(node);
        // Its time is over, by less than a minute: the push service still shows it to a device that is online.
        _time.Advance(TimeSpan.FromMinutes(6.5));
        await RunAsync(node);
        _time.Advance(TimeSpan.FromMinutes(1));
        await RunAsync(node);

        _pushService.Requests.Select(static request => request.Headers["TTL"]).Should().Equal("600", "360", "0");
        (await MessagesAsync(node)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0123_FR007_ADeviceOfAnotherUserMeanwhile_DoesNotGetIt(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        var (alice, bob) = (NewId(), NewId());
        using var phone = await SubscribeAsync(node, alice);
        await EnqueueAsync(node, [alice], Message);
        await using (var scope = node.CreateScope())
            (await scope.Get<IPushSubscriptionStore>().UpsertAsync(phone.ToSubscription(bob), Ct)).Should().BeTrue();

        await RunAsync(node);

        _pushService.Requests.Should().BeEmpty();
        (await MessagesAsync(node)).Should().BeEmpty();
        (await SubscriptionsAsync(node, bob)).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0123_FR008_FR009_ALongMessage_IsRefusedAtTheCall_AndAStoredOneHoldsNoEndpoint() {
        await using var node = await NodeAsync(StoreHost.Sql);
        var user = NewId();
        using var phone = await SubscribeAsync(node, user);

        await FluentActions.Awaiting(() => EnqueueAsync(node, [user], Message with { Body = new string('x', 4000) }))
            .Should().ThrowAsync<ArgumentException>();
        _pushService.Respond(phone.Endpoint, HttpStatusCode.Forbidden);
        await EnqueueAsync(node, [user], Message);
        await RunAsync(node);

        await using var scope = node.CreateScope();
        var dead = (await scope.Get<IQueueControl>().ListDeadAsync(WebPushDeliveries.Name, ct: Ct)).Last();
        dead.Body.Should().Contain(user).And.Contain(Message.Title)
            .And.NotContain(phone.Endpoint).And.NotContain(phone.Auth).And.NotContain(phone.P256dh);
        await scope.Get<IQueueStore>().RemoveAllAsync(WebPushDeliveries.Name, Ct);
    }

    private async Task<WebPushNode> NodeAsync(StoreHost kind) {
        var node = await fixture.NodeAsync(kind, services => {
            services.AddSingleton<ISettingValueProtector>(new DataProtectionSettingValueProtector(new EphemeralDataProtectionProvider()));
            // Keys of the test's own: the tables are shared, and so would be a stored pair of another key ring.
            services.AddSingleton<IVapidKeyStore, InMemoryVapidKeyStore>();
            services.AddSingleton<TimeProvider>(_time);
            services.AddHttpClient(WebPushOptions.HttpClientName).ConfigurePrimaryHttpMessageHandler(_pushService.CreateHandler);
        });
        await using var scope = node.CreateScope();
        await scope.Get<IQueueStore>().RemoveAllAsync(WebPushDeliveries.Name, Ct);
        return node;
    }

    private static string NewId() {
        return Guid.CreateVersion7().ToString("N");
    }

    private static async Task<TestPushSubscriber> SubscribeAsync(WebPushNode node, string user) {
        var subscriber = new TestPushSubscriber($"https://fcm.googleapis.com/fcm/send/{NewId()}");
        await using var scope = node.CreateScope();
        await scope.Get<IPushSubscriptionStore>().UpsertAsync(subscriber.ToSubscription(user), Ct);
        return subscriber;
    }

    private static async Task<int> EnqueueAsync(WebPushNode node, string[] users, WebPushMessage message) {
        await using var scope = node.CreateScope();
        return await scope.Get<IWebPushQueue>().EnqueueToUsersAsync(users, message, Ct);
    }

    private static async Task RunAsync(WebPushNode node) {
        await node.Services.GetRequiredService<IQueueTestSupport>().RunDueAsync(node.Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct);
    }

    private static async Task<IReadOnlyList<MessageInfo>> MessagesAsync(WebPushNode node) {
        await using var scope = node.CreateScope();
        return await scope.Get<IQueueStore>().ListAsync(new MessageFilter { Names = [WebPushDeliveries.Name] }, Ct);
    }

    private static async Task<IReadOnlyList<PushSubscription>> SubscriptionsAsync(WebPushNode node, string user) {
        await using var scope = node.CreateScope();
        return await scope.Get<IPushSubscriptionStore>().ListByUsersAsync([user], Ct);
    }

    private int Sent(TestPushSubscriber device) {
        return _pushService.Requests.Count(request => request.Uri.ToString() == device.Endpoint);
    }
}
