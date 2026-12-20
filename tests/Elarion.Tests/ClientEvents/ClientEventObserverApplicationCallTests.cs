using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Pipeline;
using Elarion.ClientEvents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.ClientEvents;

/// <summary>
/// Spec 0086, FR-042: a subscription observer is the application's reaction to a subscription that the topic's
/// requirements admitted. Its greeting and both interest transitions run inside an application call, whoever subscribed
/// (a caller over a transport, or code inside an operation), and the linger's timer does not run as the subscriber.
/// </summary>
public sealed partial class ClientEventObserverApplicationCallTests {
    private sealed record QuoteChanged : IClientEvent {
        public required string Symbol { get; init; }
    }

    [JsonSerializable(typeof(QuoteChanged))]
    private sealed partial class ObserverTestContext : JsonSerializerContext;

    private sealed class Recorder {
        public BlockingCollection<(string Callback, bool AsApplication)> Seen { get; } = new();
    }

    private sealed class RecordingObserver(Recorder recorder) : IClientEventSubscriptionObserver {
        public ValueTask OnSubscribedAsync(
            ClientEventSubscription subscription, IClientEventSubscriberSink sink, CancellationToken ct) {
            recorder.Seen.Add(("greeting", ApplicationCall.IsActive), ct);
            return default;
        }

        public ValueTask OnInterestChangedAsync(ClientEventSubscription subscription, bool active, CancellationToken ct) {
            recorder.Seen.Add((active ? "active" : "inactive", ApplicationCall.IsActive), ct);
            return default;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0086_FR042_TheObserver_RunsAsTheApplication_WhoeverSubscribed(bool subscribedInsideACall) {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton(new Recorder());
        services.AddSingleton<TimeProvider>(time);
        services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(ObserverTestContext.Default));
        services.AddElarionClientEvents(events => events
            .AddTopic<QuoteChanged>("market.quoteChanged", t => t
                .AllowAnyResource()
                .ObserveSubscriptions<RecordingObserver>()
                .WithInterestLinger(TimeSpan.FromSeconds(5))));
        await using var provider = services.BuildServiceProvider();
        var source = provider.GetRequiredService<IClientEventSubscriptionSource>();
        var recorder = provider.GetRequiredService<Recorder>();
        var subscription = new ClientEventSubscription
            { Topic = "market.quoteChanged", Scope = ClientEventScope.Resource("ELN") };

        ClientEventSubscriptionHandle handle;
        if (subscribedInsideACall)
            using (ApplicationCall.Begin())
                handle = source.Subscribe([subscription]);
        else
            handle = source.Subscribe([subscription]);

        var seen = new List<(string, bool)> { Take(recorder, ct), Take(recorder, ct) };
        handle.Dispose();
        time.Advance(TimeSpan.FromSeconds(5));
        seen.Add(Take(recorder, ct));

        seen.Should().Equal(("active", true), ("greeting", true), ("inactive", true));
        ApplicationCall.IsActive.Should().BeFalse();
    }

    private static (string, bool) Take(Recorder recorder, CancellationToken ct) {
        recorder.Seen.TryTake(out var item, TimeSpan.FromSeconds(10)).Should().BeTrue("the observer was called");
        ct.ThrowIfCancellationRequested();
        return item;
    }
}
