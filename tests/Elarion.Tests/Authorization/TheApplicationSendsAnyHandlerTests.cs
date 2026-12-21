using System.Diagnostics;
using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Messaging;
using Elarion.Diagnostics;
using Elarion.Grpc;
using Elarion.Tests.Operations;
using Elarion.Tests.Services;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Spec 0086, scenarios "What an operation says about its callers guards its entry, and only that" and "A resource rule
/// holds on every call" (FR-018, FR-019, FR-021, FR-022, FR-026, FR-027): who may call is asked where a caller enters, and
/// once; an operation that admitted its caller, a stream operation's every step and an event's delivery send any handler,
/// whatever it says about its callers; a resource rule is evaluated on every call against the user of the scope. The
/// operations are the generated pipelines of <see cref="OperationEntryTestsModule"/>, reached through the framework's
/// transports and its in-memory bus.
/// </summary>
public sealed class TheApplicationSendsAnyHandlerTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // May publish, and holds neither the permission entry.stamp nor the role Admin that the operations it sends require.
    private static readonly ClaimsPrincipal Publisher = OperationEntryHost.User("ed", ["entry.publish", "entry.tail"]);

    private static readonly ClaimsPrincipal Nobody = OperationEntryHost.User("rita", ["entry.read"]);

    [Fact]
    public async Task Spec0086_FR021_FR022_AnOperationThatSendsTwoOperations_IsAskedWhoMayCallOnce_AndTheyAreNotAsked() {
        var rule = new GlobalRuleEvaluations();
        await using var host = OperationEntryHost.Start(configure: services => services
            .AddSingleton(rule)
            .AddElarionGlobalAuthorizationRule<CountingGlobalRule>());

        var published = await OperationInvoker.InvokeAsync<Publish.Command, string>(
            host.Services, new Publish.Command(), OperationEntryHost.Caller(Publisher), Ct);

        published.Value.Should().Be("written 1, stamped, archived",
            "an admitted operation sends a handler that is no operation, and operations whatever they require");
        host.Runs.Ran.Should().Equal(nameof(Publish), nameof(WritePage), nameof(Stamp), nameof(Archive));
        host.Asked.Handlers.Should().Equal(nameof(Publish));
        rule.Handlers.Should().Equal(nameof(Publish));
    }

    // The handler's span carries its name, as before it lost its permission; the activities are this test's own trace.
    [Fact]
    public async Task Spec0086_FR013_AHandlerThatIsNoOperation_KeepsItsNameInTelemetry() {
        using var activities = new ActivityCollector(HandlerTelemetry.ActivitySourceName);
        await using var host = OperationEntryHost.Start();
        using var root = new Activity("spec0086-fr013").Start();

        await OperationInvoker.InvokeAsync<Publish.Command, string>(
            host.Services, new Publish.Command(), OperationEntryHost.Caller(Publisher), Ct);

        activities.Activities.Where(activity => activity.TraceId == root.TraceId)
            .Select(static activity => activity.GetTagItem("elarion.handler") as string)
            .Should().Contain(nameof(WritePage)).And.Contain(nameof(Publish));
    }

    [Fact]
    public async Task Spec0086_FR021_ACallerWhoMayNotCallTheOperation_IsRefused_AndNothingItSendsRuns() {
        await using var host = OperationEntryHost.Start();

        var refused = await OperationInvoker.InvokeAsync<Publish.Command, string>(
            host.Services, new Publish.Command(), OperationEntryHost.Caller(Nobody), Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        host.Runs.Ran.Should().BeEmpty();
        host.Asked.Handlers.Should().Equal(nameof(Publish));
    }

    [Fact]
    public async Task Spec0086_FR021_ACallerOfAnOperationThatRequiresARole_WithoutTheRole_IsForbidden() {
        await using var host = OperationEntryHost.Start();

        var refused = await OperationInvoker.InvokeAsync<Archive.Command, string>(
            host.Services, new Archive.Command(), OperationEntryHost.Caller(Publisher), Ct);
        var admitted = await OperationInvoker.InvokeAsync<Archive.Command, string>(
            host.Services, new Archive.Command(), OperationEntryHost.Caller(OperationEntryHost.User("ann", [], "Admin")),
            Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        admitted.Value.Should().Be("archived");
    }

    public static TheoryData<string> StreamTransports => ["stream invoker", "gRPC stream invoker"];

    [Theory]
    [MemberData(nameof(StreamTransports))]
    public async Task Spec0086_FR018_AnAdmittedStreamOperation_SendsAHandlerThatIsNoOperation_AtEveryStep(string transport) {
        await using var host = OperationEntryHost.Start();

        var items = await StreamAsync(host, transport, Publisher);

        items.Should().Equal("written 1", "written 2", "written 3");
        host.Runs.Ran.Should().Equal(nameof(Tail), nameof(WritePage), nameof(WritePage), nameof(WritePage));
        host.Asked.Handlers.Should().Equal(nameof(Tail));
    }

    [Theory]
    [MemberData(nameof(StreamTransports))]
    public async Task Spec0086_FR021_AStreamOperation_RefusesACallerWithoutItsPermission_BeforeAnyStepRuns(string transport) {
        await using var host = OperationEntryHost.Start();

        var items = await StreamAsync(host, transport, Nobody);

        items.Should().Equal(nameof(ErrorKind.Forbidden));
        host.Runs.Ran.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0086_FR019_FR022_AnEventConsumer_DeliveredByTheInMemoryBus_SendsAnOperationThatRequiresARole_WithoutAskingForIt() {
        await using var host = OperationEntryHost.Start(configure: static services => services.AddElarionInMemoryEventBus());

        await DeliverAsync(host, new PageTouched("1"), nameof(ArchiveTouchedPage));

        host.Runs.Ran.Should().Equal(nameof(Archive), nameof(ArchiveTouchedPage) + ": archived");
        host.Asked.Handlers.Should().NotContain(nameof(Archive), "the role concerns callers, and the delivery is none");
    }

    [Fact]
    public async Task Spec0086_FR026_AResourceRule_OnAHandlerThatIsNoOperation_HoldsForTheScopesUser_OnEveryCall() {
        var notes = new NotesOfEd();
        await using var host = OperationEntryHost.Start(configure: services => services
            .AddSingleton(notes)
            .AddScoped<IResourceAuthorizer, NotesOfEdAuthorizer>());
        var reader = OperationEntryHost.User("ed", ["entry.readNotes"]);

        var read = await OperationInvoker.InvokeAsync<ReadNotes.Query, string>(
            host.Services, new ReadNotes.Query(["n1", "n2", "n1"]), OperationEntryHost.Caller(reader), Ct);

        read.Value.Should().Be("note n1, Forbidden, note n1", "only the first and the last note are ed's");
        host.Runs.Ran.Should().Equal(nameof(ReadNote), nameof(ReadNote));
        notes.Asked.Should().Equal(("ed", "n1"), ("ed", "n2"), ("ed", "n1"));
    }

    [Fact]
    public async Task Spec0086_FR026_AResourceRule_RefusesAnotherUser_TheRecordsTheOperationIsSentFor() {
        var notes = new NotesOfEd();
        await using var host = OperationEntryHost.Start(configure: services => services
            .AddSingleton(notes)
            .AddScoped<IResourceAuthorizer, NotesOfEdAuthorizer>());

        var read = await OperationInvoker.InvokeAsync<ReadNotes.Query, string>(host.Services,
            new ReadNotes.Query(["n1"]), OperationEntryHost.Caller(OperationEntryHost.User("rita", ["entry.readNotes"])),
            Ct);

        read.Value.Should().Be(nameof(ErrorKind.Forbidden));
        host.Runs.Ran.Should().BeEmpty();
        notes.Asked.Should().Equal(("rita", "n1"));
    }

    [Fact]
    public async Task Spec0086_FR027_AResourceRule_SentByTheApplicationWithNoUser_AnswersUnauthorized() {
        var notes = new NotesOfEd();
        await using var host = OperationEntryHost.Start(configure: services => services
            .AddSingleton(notes)
            .AddScoped<IResourceAuthorizer, NotesOfEdAuthorizer>()
            .AddElarionDomainEventBus());

        // The domain event bus delivers in the publisher's scope, which has no user here: code outside any request.
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IDomainEventBus>().PublishAsync(new NoteTouched("n1"), Ct);

        host.Runs.Ran.Should().Equal(nameof(ReadTouchedNote) + ": " + nameof(ErrorKind.Unauthorized));
        notes.Asked.Should().BeEmpty("a scope without a user is refused before the record is looked at");
    }

    private static async Task<List<string>> StreamAsync(OperationEntryHost host, string transport, ClaimsPrincipal user) {
        StreamOperationInvocation<string> invocation;
        if (transport == "stream invoker") {
            var started = await StreamOperationInvoker.InvokeAsync<Tail.Request, string>(
                host.Services, new Tail.Request(), OperationEntryHost.Caller(user), Ct);
            if (!started.IsSuccess)
                return [started.Error.Kind.ToString()];
            invocation = started.Value;
        }
        else {
            try {
                invocation = await host.Services.GetRequiredService<GrpcStreamOperationInvoker>()
                    .InvokeServerStreamingAsync<Tail.Request, string>(new Tail.Request(),
                        OperationEntryHost.GrpcCall(user, Ct));
            }
            catch (RpcException refused) when (refused.StatusCode == StatusCode.PermissionDenied) {
                return [nameof(ErrorKind.Forbidden)];
            }
        }

        await using (invocation) {
            var items = new List<string>();
            await foreach (var item in invocation.WithCancellation(Ct))
                items.Add(item);
            return items;
        }
    }

    // Publishes the event from a scope without a user, as code outside any request does, and waits for the bus to
    // deliver it to the consumer.
    private static async Task DeliverAsync<TEvent>(OperationEntryHost host, TEvent @event, string consumer)
        where TEvent : IIntegrationEvent {
        var hosted = host.Services.GetServices<IHostedService>().ToList();
        foreach (var service in hosted)
            await service.StartAsync(Ct);
        try {
            await using (var scope = host.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>().PublishAsync(@event, Ct);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            while (!host.Runs.Ran.Any(ran => ran.StartsWith(consumer, StringComparison.Ordinal))) {
                if (deadline.IsCancellationRequested)
                    throw new TimeoutException($"{consumer} was not delivered; the host logged: "
                                               + string.Join(" | ", host.Logs.Entries.Select(static e => $"{e.Level} {e.Category}: {e.Message}")));
                await Task.Delay(10, CancellationToken.None);
            }
        }
        finally {
            foreach (var service in hosted)
                await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>The handlers a global rule was evaluated for.</summary>
    private sealed class GlobalRuleEvaluations {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _handlers = new();

        public IReadOnlyList<string> Handlers => [.. _handlers];

        public void Add(string handler) {
            _handlers.Enqueue(handler);
        }
    }

    /// <summary>A global rule that admits everyone and records the handler it was evaluated for.</summary>
    private sealed class CountingGlobalRule(GlobalRuleEvaluations evaluations) : IGlobalAuthorizationRule {
        public ValueTask<AppError?> EvaluateAsync(AuthorizationContext context, CancellationToken ct) {
            evaluations.Add(context.HandlerType?.Name ?? "?");
            return ValueTask.FromResult<AppError?>(null);
        }
    }

    /// <summary>
    /// The notes that are ed's (only <c>n1</c>), and every user and note the resource rule was asked about.
    /// </summary>
    private sealed class NotesOfEd {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(string User, string Note)> _asked = new();

        public IReadOnlyList<(string User, string Note)> Asked => [.. _asked];

        public bool May(string user, string note) {
            _asked.Enqueue((user, note));
            return user == "ed" && note == "n1";
        }
    }

    private sealed class NotesOfEdAuthorizer(NotesOfEd notes) : IResourceAuthorizer {
        public ValueTask<bool> AuthorizeResourceAsync(ResourceAuthorizationContext context, CancellationToken ct) {
            return ValueTask.FromResult(notes.May(context.User.UserId, context.ResourceId?.ToString() ?? ""));
        }
    }
}
