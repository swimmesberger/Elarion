using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions.Identity;
using Elarion.Tests.Authorization;
using Elarion.WebPush;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.WebPush;

public sealed class WebPushSenderTests {
    private const string FcmEndpoint = "https://fcm.googleapis.com/fcm/send/device-1";
    private const string MozillaEndpoint = "https://updates.push.services.mozilla.com/wpush/v2/device-2";
    private const string AppleEndpoint = "https://web.push.apple.com/device-3";

    private static readonly WebPushMessage Message = new() {
        Title = "Deploy failed", Body = "api@4f2c1e failed its health check.", Url = "/deploys/4f2c1e"
    };

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Send_DeliversAnEncryptedVapidSignedMessageToEverySubscriptionOfTheUsers() {
        var pushService = new FakePushService();
        await using var provider = CreateProvider(pushService);
        using var phone = new TestPushSubscriber(FcmEndpoint);
        using var laptop = new TestPushSubscriber(MozillaEndpoint);
        using var stranger = new TestPushSubscriber("https://fcm.googleapis.com/fcm/send/other");
        var store = provider.GetRequiredService<IPushSubscriptionStore>();
        await store.UpsertAsync(phone.ToSubscription("alice"), TestToken);
        await store.UpsertAsync(laptop.ToSubscription("alice"), TestToken);
        await store.UpsertAsync(stranger.ToSubscription("bob"), TestToken);

        var result = await Send(provider, ["alice"], Message with { Tag = "deploy-4f2c1e", Urgency = WebPushUrgency.High });

        result.Should().Be(new WebPushResult { Attempted = 2, Delivered = 2 });
        pushService.Requests.Select(request => request.Uri.ToString()).Should().BeEquivalentTo([FcmEndpoint, MozillaEndpoint]);
        var request = pushService.Requests.Single(candidate => candidate.Uri.ToString() == FcmEndpoint);
        request.Method.Should().Be(HttpMethod.Post);
        request.Headers["Content-Encoding"].Should().Be("aes128gcm");
        request.Headers["TTL"].Should().Be("86400");
        request.Headers["Urgency"].Should().Be("high");
        // Apple's push service rejects any request with a Topic header; the tag belongs in the payload.
        request.Headers.Should().NotContainKey("Topic");
        var publicKey = (await provider.GetRequiredService<IVapidKeyProvider>().GetAsync(TestToken)).PublicKey;
        request.Headers["Authorization"].Should().StartWith("vapid t=").And.EndWith($", k={publicKey}");

        using var payload = JsonDocument.Parse(phone.Decrypt(request.Body));
        payload.RootElement.GetProperty("title").GetString().Should().Be("Deploy failed");
        payload.RootElement.GetProperty("body").GetString().Should().Be("api@4f2c1e failed its health check.");
        payload.RootElement.GetProperty("url").GetString().Should().Be("/deploys/4f2c1e");
        payload.RootElement.GetProperty("tag").GetString().Should().Be("deploy-4f2c1e");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task Send_GoneSubscription_IsRemoved(HttpStatusCode status) {
        var pushService = new FakePushService();
        pushService.Respond(FcmEndpoint, status);
        await using var provider = CreateProvider(pushService);
        using var gone = new TestPushSubscriber(FcmEndpoint);
        using var live = new TestPushSubscriber(MozillaEndpoint);
        var store = provider.GetRequiredService<IPushSubscriptionStore>();
        await store.UpsertAsync(gone.ToSubscription("alice"), TestToken);
        await store.UpsertAsync(live.ToSubscription("alice"), TestToken);

        var result = await Send(provider, ["alice"], Message);

        result.Should().Be(new WebPushResult { Attempted = 2, Delivered = 1, Removed = 1 });
        (await store.ListByUsersAsync(["alice"], TestToken)).Select(subscription => subscription.Endpoint)
            .Should().Equal(MozillaEndpoint);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Send_TransientOrUnexplainedFailure_KeepsTheSubscription(HttpStatusCode status) {
        var pushService = new FakePushService();
        pushService.Respond(FcmEndpoint, status);
        await using var provider = CreateProvider(pushService);
        using var subscriber = new TestPushSubscriber(FcmEndpoint);
        var store = provider.GetRequiredService<IPushSubscriptionStore>();
        await store.UpsertAsync(subscriber.ToSubscription("alice"), TestToken);

        var result = await Send(provider, ["alice"], Message);

        result.Should().Be(new WebPushResult { Attempted = 1, Failed = 1 });
        (await store.ListByUsersAsync(["alice"], TestToken)).Should().ContainSingle();
    }

    [Fact]
    public async Task Send_Refused_LogsThePushServicesReason() {
        var pushService = new FakePushService();
        pushService.Respond(AppleEndpoint, HttpStatusCode.BadRequest, "{\"reason\":\"BadDeviceToken\"}\n");
        var log = new WarningCollector();
        await using var provider = CreateProvider(pushService, log: log);
        using var subscriber = new TestPushSubscriber(AppleEndpoint);
        await provider.GetRequiredService<IPushSubscriptionStore>().UpsertAsync(subscriber.ToSubscription("alice"), TestToken);

        await Send(provider, ["alice"], Message);

        log.Warnings.Should().ContainSingle().Which.Should()
            .Contain("400").And.Contain("{\"reason\":\"BadDeviceToken\"}").And.NotContain("\n");
    }

    [Fact]
    public async Task Send_RefusedWithAnErrorPage_LogsOnlyTheStartOfIt() {
        var pushService = new FakePushService();
        pushService.Respond(FcmEndpoint, HttpStatusCode.BadRequest, "<html>" + new string('x', 10_000));
        var log = new WarningCollector();
        await using var provider = CreateProvider(pushService, log: log);
        using var subscriber = new TestPushSubscriber(FcmEndpoint);
        await provider.GetRequiredService<IPushSubscriptionStore>().UpsertAsync(subscriber.ToSubscription("alice"), TestToken);

        await Send(provider, ["alice"], Message);

        log.Warnings.Should().ContainSingle().Which.Length.Should().BeLessThan(WebPushClient.MaxReasonLength + 200);
    }

    [Fact]
    public async Task Send_NetworkFailure_KeepsTheSubscription() {
        var pushService = new FakePushService();
        pushService.Throw(FcmEndpoint);
        await using var provider = CreateProvider(pushService);
        using var subscriber = new TestPushSubscriber(FcmEndpoint);
        var store = provider.GetRequiredService<IPushSubscriptionStore>();
        await store.UpsertAsync(subscriber.ToSubscription("alice"), TestToken);

        var result = await Send(provider, ["alice"], Message);

        result.Should().Be(new WebPushResult { Attempted = 1, Failed = 1 });
        (await store.ListByUsersAsync(["alice"], TestToken)).Should().ContainSingle();
    }

    [Fact]
    public async Task Send_MalformedKeysOrDisallowedEndpoint_IsRemovedWithoutARequest() {
        var pushService = new FakePushService();
        await using var provider = CreateProvider(pushService);
        using var subscriber = new TestPushSubscriber(FcmEndpoint);
        var store = provider.GetRequiredService<IPushSubscriptionStore>();
        await store.UpsertAsync(subscriber.ToSubscription("alice") with { P256dh = "bm90LWEta2V5" }, TestToken);
        await store.UpsertAsync(subscriber.ToSubscription("alice") with {
            Endpoint = "https://169.254.169.254/latest/meta-data"
        }, TestToken);

        var result = await Send(provider, ["alice"], Message);

        result.Should().Be(new WebPushResult { Attempted = 2, Removed = 2 });
        pushService.Requests.Should().BeEmpty();
        (await store.ListByUsersAsync(["alice"], TestToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task Send_Tag_TravelsInThePayloadAndNeverAsATopicHeader() {
        var pushService = new FakePushService();
        await using var provider = CreateProvider(pushService);
        using var subscriber = new TestPushSubscriber(FcmEndpoint);
        await provider.GetRequiredService<IPushSubscriptionStore>().UpsertAsync(subscriber.ToSubscription("alice"), TestToken);
        var tag = "workspace:42/feeding reminder (not a valid RFC 8030 topic)";

        await Send(provider, ["alice"], Message with { Tag = tag, TimeToLive = TimeSpan.Zero });

        var request = pushService.Requests.Single();
        request.Headers.Should().NotContainKey("Topic");
        request.Headers["TTL"].Should().Be("0");
        using var payload = JsonDocument.Parse(subscriber.Decrypt(request.Body));
        payload.RootElement.GetProperty("tag").GetString().Should().Be(tag);
    }

    [Fact]
    public async Task Send_OversizedMessage_ThrowsBeforeSending() {
        var pushService = new FakePushService();
        await using var provider = CreateProvider(pushService);

        await FluentActions.Awaiting(() => Send(provider, ["alice"], Message with { Body = new string('x', 4000) }))
            .Should().ThrowAsync<ArgumentException>();
        pushService.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task SendToCurrentUser_SendsToTheCallersSubscriptionsOnly() {
        var pushService = new FakePushService();
        await using var provider = CreateProvider(pushService, new FakeCurrentUser { UserId = "alice", IsAuthenticated = true });
        using var mine = new TestPushSubscriber(FcmEndpoint);
        using var theirs = new TestPushSubscriber(MozillaEndpoint);
        var store = provider.GetRequiredService<IPushSubscriptionStore>();
        await store.UpsertAsync(mine.ToSubscription("alice"), TestToken);
        await store.UpsertAsync(theirs.ToSubscription("bob"), TestToken);

        await using var scope = provider.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWebPushSender>()
            .SendToCurrentUserAsync(Message, TestToken);

        result.Delivered.Should().Be(1);
        pushService.Requests.Single().Uri.ToString().Should().Be(FcmEndpoint);
    }

    [Fact]
    public async Task SendToCurrentUser_Unauthenticated_SendsNothing() {
        var pushService = new FakePushService();
        await using var provider = CreateProvider(pushService, new FakeCurrentUser { UserId = "alice" });
        using var subscriber = new TestPushSubscriber(FcmEndpoint);
        await provider.GetRequiredService<IPushSubscriptionStore>().UpsertAsync(subscriber.ToSubscription("alice"), TestToken);

        await using var scope = provider.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWebPushSender>()
            .SendToCurrentUserAsync(Message, TestToken);

        result.Should().Be(WebPushResult.Empty);
        pushService.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, WebPushDeliveryOutcome.Delivered, false)]
    [InlineData(HttpStatusCode.Gone, WebPushDeliveryOutcome.Removed, false)]
    [InlineData(HttpStatusCode.NotFound, WebPushDeliveryOutcome.Removed, false)]
    [InlineData(HttpStatusCode.Forbidden, WebPushDeliveryOutcome.Refused, false)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, WebPushDeliveryOutcome.Refused, false)]
    [InlineData(HttpStatusCode.RequestTimeout, WebPushDeliveryOutcome.Failed, true)]
    [InlineData(HttpStatusCode.TooManyRequests, WebPushDeliveryOutcome.Failed, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, WebPushDeliveryOutcome.Failed, true)]
    public async Task Spec0123_FR010_ASendToOneDevice_AnswersWhatThePushServiceDid(
        HttpStatusCode status, WebPushDeliveryOutcome outcome, bool namesATime) {
        var pushService = new FakePushService();
        pushService.Respond(FcmEndpoint, status, "why", TimeSpan.FromSeconds(90));
        await using var provider = CreateProvider(pushService);
        using var subscriber = new TestPushSubscriber(FcmEndpoint);
        var store = provider.GetRequiredService<IPushSubscriptionStore>();
        await store.UpsertAsync(subscriber.ToSubscription("alice"), TestToken);
        await using var scope = provider.CreateAsyncScope();

        var delivery = await scope.ServiceProvider.GetRequiredService<IWebPushSender>()
            .SendToSubscriptionAsync(subscriber.ToSubscription("alice"), Message, TestToken);

        delivery.Outcome.Should().Be(outcome);
        delivery.StatusCode.Should().Be((int)status);
        delivery.RetryAfter.Should().Be(namesATime ? TimeSpan.FromSeconds(90) : null);
        (await store.ListByUsersAsync(["alice"], TestToken)).Should().HaveCount(outcome == WebPushDeliveryOutcome.Removed ? 0 : 1);
    }

    [Fact]
    public async Task Spec0123_FR010_ADeviceThatIsNotReached_HasFailed_WithoutAStatus() {
        var pushService = new FakePushService();
        pushService.Throw(FcmEndpoint);
        await using var provider = CreateProvider(pushService);
        using var subscriber = new TestPushSubscriber(FcmEndpoint);
        await using var scope = provider.CreateAsyncScope();

        var delivery = await scope.ServiceProvider.GetRequiredService<IWebPushSender>()
            .SendToSubscriptionAsync(subscriber.ToSubscription("alice"), Message, TestToken);

        delivery.Should().BeEquivalentTo(new { Outcome = WebPushDeliveryOutcome.Failed, StatusCode = (int?)null, RetryAfter = (TimeSpan?)null });
    }

    [Fact]
    public async Task Spec0123_FR011_WithoutADurableStore_AnEnqueuedNotificationIsSentAtOnce() {
        var pushService = new FakePushService();
        await using var provider = CreateProvider(pushService);
        using var subscriber = new TestPushSubscriber(FcmEndpoint);
        await provider.GetRequiredService<IPushSubscriptionStore>().UpsertAsync(subscriber.ToSubscription("alice"), TestToken);
        await using var scope = provider.CreateAsyncScope();

        (await scope.ServiceProvider.GetRequiredService<IWebPushQueue>().EnqueueToUsersAsync(["alice", "bob"], Message, TestToken))
            .Should().Be(1);

        pushService.Requests.Should().ContainSingle();
    }

    internal static ServiceProvider CreateProvider(
        FakePushService pushService, ICurrentUser? currentUser = null, ILoggerProvider? log = null) {
        var services = new ServiceCollection();
        services.AddLogging(builder => {
            if (log is not null) builder.AddProvider(log);
        });
        services.AddElarionWebPush(options => options.Subject = "mailto:ops@example.com");
        services.AddHttpClient(WebPushOptions.HttpClientName).ConfigurePrimaryHttpMessageHandler(pushService.CreateHandler);
        if (currentUser is not null) services.AddScoped(_ => currentUser);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static async Task<WebPushResult> Send(ServiceProvider provider, string[] userIds, WebPushMessage message) {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IWebPushSender>().SendToUsersAsync(userIds, message, TestToken);
    }
}
