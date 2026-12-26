using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Actors;
using Elarion.AspNetCore;
using Elarion.Buffering;
using Elarion.ClientEvents;
using Elarion.Migrations;
using Elarion.Session;
using Elarion.Tests.Connections;
using Elarion.Tests.Operations;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Spec 0088, scenario "The application sends a handler and it runs" (FR-007, FR-008, FR-015, FR-016), for the contexts
/// that need no database: an admitted operation's handler, an event consumer and an actor (given 1); a seed, a hosted
/// service, the flush of a write-behind buffer, a conflater and a staged batch, a client-event observer, a connection
/// observer, a session contributor, after-commit work and the writer of a streamed file (given 2). Each sends what
/// <see cref="ApplicationSends"/> sends through <see cref="IHandlerSender"/>, calling nothing first: the handler that is
/// no operation runs, who may call the operations is not asked, and their resource rule is, against the user of the
/// scope (given 3). A node timer's is in <c>NodeTimerTests</c>; a job's, a schedule's, a workflow's and a durable object's
/// need a database and are in <c>TheApplicationSendsAHandlerFromDurableWorkTests</c> and <c>DurableObjectTests</c>.
/// </summary>
public sealed partial class TheApplicationSendsAHandlerAndItRunsTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Holds the permission of the relay, and neither entry.stamp nor entry.readOwnNote.
    private static readonly ClaimsPrincipal Ed = OperationEntryHost.User("ed", ["entry.relay"]);

    private readonly HandlerRuns _runs = new();
    private readonly ApplicationSends.NotesOfEd _notes = new();
    private readonly Answers _answers = new();

    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromAnAdmittedOperationsHandler() {
        await using var host = ApplicationSends.Host(_runs, _notes);

        var relayed = await OperationInvoker.InvokeAsync<Relay.Command, string>(
            host, new Relay.Command(), OperationEntryHost.Caller(Ed), Ct);

        relayed.Value.Should().Be(ApplicationSends.ForEd);
        _runs.Ran.Should().Equal(ApplicationSends.RanForEd.Prepend(nameof(Relay)));
        _notes.Asked.Should().Equal(("ed", "n1"), ("ed", "n2"));
    }

    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromAnEventConsumer() {
        await using var host = ApplicationSends.Host(_runs, _notes, static services => services.AddElarionDomainEventBus());

        // The domain event bus delivers in the publisher's scope; this one has no user, as code outside any request.
        await using (var scope = host.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IDomainEventBus>().PublishAsync(new RelayTouched(), Ct);

        _runs.Ran.Should().Equal(
            ApplicationSends.RanWithoutAUser.Append(nameof(RelayOnTouched) + ": " + ApplicationSends.WithoutAUser));
    }

    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromAnActor() {
        await using var host = ApplicationSends.Host(_runs, _notes, services => services
            .AddSingleton(TimeProvider.System)
            .AddElarionActorSystem()
            .AddElarionActor(new ActorRegistration<SendingActor, string, ISending> {
                Name = "Sending",
                Options = new ActorOptions(),
                Activator = static (services, _) => new SendingActor(services.GetRequiredService<IServiceScopeFactory>()),
                Facade = static handle => new SendingFacade(handle)
            }));

        var sent = await host.GetRequiredService<IActorSystem>().Get<ISending>("a").SendAsync(Ct);

        sent.Should().Be(ApplicationSends.WithoutAUser);
        _runs.Ran.Should().Equal(ApplicationSends.RanWithoutAUser);
    }

    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromASeed() {
        await using var host = ApplicationSends.Host(_runs, _notes, services => services
            .AddSingleton(_answers)
            .AddSeedData<SendingSeed>());

        await host.SeedAsync(Ct);

        (await _answers.NextAsync()).Should().Be(ApplicationSends.WithoutAUser);
    }

    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromAHostedService() {
        await using var host = ApplicationSends.Host(_runs, _notes, services => services
            .AddSingleton(_answers)
            .AddHostedService<SendingService>());
        var service = host.GetServices<IHostedService>().OfType<SendingService>().Single();

        await service.StartAsync(Ct);

        (await _answers.NextAsync()).Should().Be(ApplicationSends.WithoutAUser);
        await service.StopAsync(Ct);
    }

    // A buffer created inside an operation and one created at start-up flush alike: the flush is the application's code.
    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromABuffersFlush() {
        await using var host = ApplicationSends.Host(_runs, _notes);
        var time = new FakeTimeProvider();
        await using var buffer = new WriteBehindBuffer<int>((_, ct) => SendAsync(host, ct),
            new WriteBehindBufferOptions { MaxItems = 1, FlushInterval = Timeout.InfiniteTimeSpan });
        await using var conflater = new KeyedConflater<string, int>((_, _, ct) => SendAsync(host, ct),
            new KeyedConflaterOptions { MinInterval = TimeSpan.FromSeconds(1), TimeProvider = time });
        await using var flusher = new StagedBatchFlusher<object>((_, ct) => SendAsync(host, ct));

        buffer.Add(1);
        var flushed = await _answers.NextAsync();
        conflater.Post("a", 1);
        var published = await _answers.NextAsync();
        flusher.TrySubmit(new object()).Should().BeTrue();
        var written = await _answers.NextAsync();

        flushed.Should().Be(ApplicationSends.WithoutAUser, "a write-behind buffer's flush");
        published.Should().Be(ApplicationSends.WithoutAUser, "a conflater's publish");
        written.Should().Be(ApplicationSends.WithoutAUser, "a staged batch's write");
    }

    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromAClientEventObserver() {
        await using var host = ApplicationSends.Host(_runs, _notes, services => services
            .AddSingleton(_answers)
            .AddSingleton<TimeProvider>(new FakeTimeProvider())
            .ConfigureElarionJson(static options => options.TypeInfoResolvers.Add(ObserverTestContext.Default))
            .AddElarionClientEvents(static events => events
                .AddTopic<QuoteChanged>("market.quoteChanged", static topic => topic
                    .AllowAnyResource()
                    .ObserveSubscriptions<SendingSubscriptionObserver>())));
        var source = host.GetRequiredService<IClientEventSubscriptionSource>();

        using var handle = source.Subscribe([
            new ClientEventSubscription { Topic = "market.quoteChanged", Scope = ClientEventScope.Resource("ELN") }
        ]);

        (await _answers.NextAsync()).Should().Be(ApplicationSends.WithoutAUser);
    }

    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromAConnectionObserver() {
        await using var host = ApplicationSends.Host(_runs, _notes, services => services
            .AddSingleton(_answers)
            .AddElarionConnections()
            .AddSingleton<IClientConnectionObserver, SendingConnectionObserver>());
        var registry = host.GetRequiredService<IClientConnectionRegistry>();

        await registry.RegisterAsync(ClientConnectionRegistryTests.AnonymousSink("conn-1"), Ct);

        (await _answers.NextAsync()).Should().Be(ApplicationSends.WithoutAUser);
        await registry.UnregisterAsync("conn-1", ClientConnectionEnd.ByClient, Ct);
    }

    // The contributor runs in the scope of the session's call, whose user is ed: the resource rule is asked for ed.
    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromASessionContributor() {
        await using var host = ApplicationSends.Host(_runs, _notes, services => services
            .AddSingleton(_answers)
            .AddElarionSession(ClientCapabilityManifest.Empty)
            .AddElarionClientSnapshotContributor<SendingContributor, SentSection>());
        await using var scope = host.CreateDispatchScope(OperationEntryHost.Caller(Ed));

        var session = await scope.ServiceProvider
            .GetRequiredService<IOperation<SessionRequest, Result<SessionResponse>>>()
            .HandleAsync(new SessionRequest(), Ct);

        session.IsSuccess.Should().BeTrue();
        (await _answers.NextAsync()).Should().Be(ApplicationSends.ForEd);
    }

    // The work an admitted operation enqueued runs after it succeeded, in its scope, whose user is ed.
    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromAfterCommitWork() {
        await using var host = ApplicationSends.Host(_runs, _notes, static services => services.AddElarionAfterCommit(),
            relay: (services, _) => {
                services.GetRequiredService<IAfterCommit>()
                    .Enqueue(async ct => _answers.Add(await ApplicationSends.SendAsync(services, ct)));
                return ValueTask.FromResult("enqueued");
            });

        var relayed = await OperationInvoker.InvokeAsync<Relay.Command, string>(
            host, new Relay.Command(), OperationEntryHost.Caller(Ed), Ct);

        relayed.Value.Should().Be("enqueued");
        (await _answers.NextAsync()).Should().Be(ApplicationSends.ForEd);
        _runs.Ran.Should().Equal(ApplicationSends.RanForEd.Prepend(nameof(Relay)));
    }

    // The writer runs when the response is written, after the handler that returned the file answered.
    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromTheWriterOfAStreamedFile() {
        await using var host = ApplicationSends.Host(_runs, _notes);
        await using var scope = host.CreateAsyncScope();
        var file = ElarionStreamedFile.FromWriter(async (body, ct) => {
            var sent = await ApplicationSends.SendAsync(scope.ServiceProvider, ct);
            await body.WriteAsync(System.Text.Encoding.UTF8.GetBytes(sent), ct);
        }, "text/plain");
        var context = new DefaultHttpContext {
            RequestServices = scope.ServiceProvider,
            Response = { Body = new MemoryStream() }
        };

        await ElarionHttpResults.ToStreamedFileResult(file).ExecuteAsync(context);

        System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray())
            .Should().Be(ApplicationSends.WithoutAUser);
    }

    private async ValueTask SendAsync(IServiceProvider host, CancellationToken ct) {
        await using var scope = host.CreateAsyncScope();
        _answers.Add(await ApplicationSends.SendAsync(scope.ServiceProvider, ct));
    }

    /// <summary>What the contexts' sends answered, in the order they answered.</summary>
    private sealed class Answers {
        private readonly Channel<string> _answers = Channel.CreateUnbounded<string>();

        public void Add(string answer) {
            _answers.Writer.TryWrite(answer);
        }

        public async Task<string> NextAsync() {
            return await _answers.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }
    }

    public interface ISending : IActorFacade<string> {
        ValueTask<string> SendAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>An actor whose turn sends from a scope of its own, as an actor's code does.</summary>
    public sealed class SendingActor(IServiceScopeFactory scopes) {
        public async Task<string> SendAsync(CancellationToken ct) {
            await using var scope = scopes.CreateAsyncScope();
            return await ApplicationSends.SendAsync(scope.ServiceProvider, ct);
        }
    }

    private sealed class SendingFacade(ActorHandle<SendingActor> handle) : ISending {
        public ValueTask<string> SendAsync(CancellationToken cancellationToken = default) {
            return handle.InvokeAsync(new SendItem(), cancellationToken);
        }

        private sealed class SendItem : ActorWorkItem<SendingActor, string> {
            public override string MethodName => "Send";

            protected override async ValueTask<string> InvokeAsync(SendingActor actor, CancellationToken cancellationToken) {
                return await actor.SendAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class SendingSeed(Answers answers) : ISeedData {
        public string Description => "sends";

        public async Task SeedAsync(IServiceProvider services, CancellationToken cancellationToken) {
            answers.Add(await ApplicationSends.SendAsync(services, cancellationToken));
        }
    }

    private sealed class SendingService(IServiceScopeFactory scopes, Answers answers) : IHostedService {
        public async Task StartAsync(CancellationToken cancellationToken) {
            await using var scope = scopes.CreateAsyncScope();
            answers.Add(await ApplicationSends.SendAsync(scope.ServiceProvider, cancellationToken));
        }

        public Task StopAsync(CancellationToken cancellationToken) {
            return Task.CompletedTask;
        }
    }

    private sealed record QuoteChanged : IClientEvent {
        public required string Symbol { get; init; }
    }

    [JsonSerializable(typeof(QuoteChanged))]
    private sealed partial class ObserverTestContext : JsonSerializerContext;

    private sealed class SendingSubscriptionObserver(IServiceScopeFactory scopes, Answers answers)
        : IClientEventSubscriptionObserver {
        public async ValueTask OnSubscribedAsync(
            ClientEventSubscription subscription, IClientEventSubscriberSink sink, CancellationToken ct) {
            await using var scope = scopes.CreateAsyncScope();
            answers.Add(await ApplicationSends.SendAsync(scope.ServiceProvider, ct));
        }

        public ValueTask OnInterestChangedAsync(ClientEventSubscription subscription, bool active, CancellationToken ct) {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SendingConnectionObserver(IServiceScopeFactory scopes, Answers answers)
        : IClientConnectionObserver {
        public async ValueTask OnConnectedAsync(IClientConnectionSink connection, CancellationToken ct = default) {
            await using var scope = scopes.CreateAsyncScope();
            answers.Add(await ApplicationSends.SendAsync(scope.ServiceProvider, ct));
        }

        public ValueTask OnDisconnectedAsync(ClientConnection connection, ClientConnectionEnd end,
            CancellationToken ct = default) {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnIdentityPromotedAsync(
            ClientConnection previous, ClientConnection current, CancellationToken ct = default) {
            return ValueTask.CompletedTask;
        }
    }

    private sealed record SentSection;

    private sealed class SendingContributor(IServiceProvider services, Answers answers)
        : IClientSnapshotContributor<SentSection> {
        public static string SectionName => "sends";

        public async ValueTask<SentSection?> GetSectionAsync(CancellationToken ct) {
            answers.Add(await ApplicationSends.SendAsync(services, ct));
            return null;
        }
    }
}
