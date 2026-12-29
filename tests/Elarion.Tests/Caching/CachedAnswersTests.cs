using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Caching;
using Elarion.ClientEvents;
using Elarion.Sql;
using Elarion.Tests.Authorization;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Caching;

/// <summary>
/// What a cached query answers after a command, through the pipelines the build writes for <see cref="CacheTestsModule"/> (spec 0150).
/// The same scenarios for every host; where a deployment has one node, both are the same.
/// </summary>
public abstract partial class CachedAnswersTests : IAsyncLifetime {
    protected const string Id = "1";

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The node that runs the commands.</summary>
    private protected CacheHost Here { get; private set; } = null!;

    /// <summary>Another node of the deployment, or the same one when there is one.</summary>
    private protected CacheHost There { get; private set; } = null!;

    private protected abstract Task<(CacheHost Here, CacheHost There)> StartAsync();

    protected virtual ValueTask StopAsync() {
        return ValueTask.CompletedTask;
    }

    public async ValueTask InitializeAsync() {
        (Here, There) = await StartAsync();
        await Here.WriteAsync($"INSERT INTO cache_notes (id, name) VALUES ({Id}, {"old"})");
        foreach (var node in (CacheHost[])[Here, There]) {
            // A node keeps nothing before it hears the others.
            await Wait.UntilAsync(async () => {
                await node.QueryAsync(Id);
                return node.Store.IsHearing && node.Store.Count == 1;
            });
        }
    }

    public async ValueTask DisposeAsync() {
        if (Here is not null) await Here.DisposeAsync();
        if (There is not null && There != Here) await There.DisposeAsync();
        await StopAsync();
        GC.SuppressFinalize(this);
    }

    // The bug: until now the other node answered the old state until its copy had expired.
    [Fact]
    public async Task Spec0150_FR001_ACommand_EvictsHereBeforeItAnswers_AndThereWithinASecond() {
        for (var i = 0; i < 20; i++) {
            var name = $"name {i}";
            await Here.SucceedAsync(new RenameCacheNote.Command(Id, name));
            var answered = Stopwatch.GetTimestamp();

            (await Here.QueryAsync(Id)).Should().Be(name);
            await Wait.UntilAsync(async () => await There.QueryAsync(Id) == name);
            Stopwatch.GetElapsedTime(answered).Should().BeLessThan(TimeSpan.FromSeconds(1));
        }
    }

    [Theory]
    [InlineData(CommandEnd.Fails)]
    [InlineData(CommandEnd.Throws)]
    public async Task Spec0150_FR002_ACommandThatIsRolledBack_EvictsNothing(CommandEnd end) {
        await SendToTheEndAsync(new RenameCacheNote.Command(Id, "never", end), end);

        await NothingWasEvictedAsync();
    }

    // The transaction of the outer command decides, not the command that evicts.
    [Fact]
    public async Task Spec0150_FR002_ANestedCommand_EvictsWhenTheOuterOneCommits_AndNotBefore() {
        var whileOpen = new List<string?>();
        Here.Probe.InCommand = async _ => {
            whileOpen.Add(await Here.QueryAsync(Id));
            whileOpen.Add(await There.QueryAsync(Id));
        };

        await Here.SucceedAsync(new RenameCacheNoteWithin.Command(Id, "new"));

        // Once in the inner command and once in the outer one, each on both nodes.
        whileOpen.Should().Equal("old", "old", "old", "old");
        (await Here.QueryAsync(Id)).Should().Be("new");
        await Wait.UntilAsync(async () => await There.QueryAsync(Id) == "new");
    }

    [Theory]
    [InlineData(CommandEnd.Fails)]
    [InlineData(CommandEnd.Throws)]
    public async Task Spec0150_FR002_ANestedCommandWhoseOuterOneIsRolledBack_EvictsNothing(CommandEnd end) {
        await SendToTheEndAsync(new RenameCacheNoteWithin.Command(Id, "never", Outer: end), end);

        await NothingWasEvictedAsync();
    }

    [Fact]
    public async Task Spec0150_FR002_ANestedCommandThatIsRolledBackAlone_EvictsNothing() {
        await Here.SucceedAsync(new RenameCacheNoteWithin.Command(Id, "never", CommandEnd.Fails));

        await NothingWasEvictedAsync();
    }

    [Theory]
    [InlineData(CommandEnd.Succeeds)]
    [InlineData(CommandEnd.Fails)]
    [InlineData(CommandEnd.Throws)]
    public async Task Spec0150_FR002_ACommandThatCommitsItself_EvictsWithEachCommit_WhateverItAnswers(CommandEnd end) {
        string[] names = ["one", "two", "three"];
        var seen = new List<string?>();
        Here.Probe.InCommand = async _ => {
            var name = names[seen.Count];
            seen.Add(await Here.QueryAsync(Id));
            await Wait.UntilAsync(async () => await There.QueryAsync(Id) == name);
        };

        await SendToTheEndAsync(new RenameCacheNoteEach.Command(Id, names, end), end);

        seen.Should().Equal(names);
        (await Here.QueryAsync(Id)).Should().Be("three");
    }

    [Fact]
    public async Task Spec0150_FR003_APreview_EvictsNothing_AndTheCommitDoes() {
        (await Here.SendAsync<RenamePreviewedCacheNote.Command, RenamePreviewedCacheNote.Outcome>(
            new RenamePreviewedCacheNote.Command(Id, "new", true))).IsSuccess.Should().BeTrue();
        await NothingWasEvictedAsync();

        (await Here.SendAsync<RenamePreviewedCacheNote.Command, RenamePreviewedCacheNote.Outcome>(
            new RenamePreviewedCacheNote.Command(Id, "new"))).IsSuccess.Should().BeTrue();
        (await Here.QueryAsync(Id)).Should().Be("new");
        await Wait.UntilAsync(async () => await There.QueryAsync(Id) == "new");
    }

    // The command sees its own change, and nobody else gets what it saw.
    [Theory]
    [InlineData(CommandEnd.Succeeds)]
    [InlineData(CommandEnd.Fails)]
    public async Task Spec0150_FR006_AQueryInTheTransactionOfACommand_SeesItsChange_AndIsNotKept(CommandEnd end) {
        await Here.SendAsync(new RenameAndGetCacheNote.Command(Id, "own", end));

        Here.Probe.LastSeenInCommand.Should().Be("own");
        (await Here.QueryAsync(Id)).Should().Be(end is CommandEnd.Succeeds ? "own" : "old");
    }

    /// <summary>What was cached before is still answered from the cache on both nodes once everything that is out has arrived.</summary>
    private protected async Task NothingWasEvictedAsync() {
        (await Here.CatchUpAsync()).Should().BeTrue();
        (await There.CatchUpAsync()).Should().BeTrue();
        var (here, there) = (Here.Probe.Reads, There.Probe.Reads);
        (await Here.QueryAsync(Id)).Should().Be("old");
        (await There.QueryAsync(Id)).Should().Be("old");
        (Here.Probe.Reads, There.Probe.Reads).Should().Be((here, there));
    }

    private async Task SendToTheEndAsync<TCommand>(TCommand command, CommandEnd end) where TCommand : notnull {
        var sending = Here.SendAsync(command);
        if (end is CommandEnd.Throws) {
            (await FluentActions.Awaiting(() => sending).Should().ThrowAsync<InvalidOperationException>()).WithMessage("asked to throw");
            return;
        }

        (await sending).IsSuccess.Should().Be(end is CommandEnd.Succeeds);
    }

    /// <summary>How often a page is told by an event.</summary>
    protected virtual int EventRounds => 50;

    // A page that is told by an event queries again, on whatever node: it must not get the answer from before the change.
    [Fact]
    public async Task Spec0150_SC001_APageThatAnEventTells_IsNeverAnsweredWithTheOldState() {
        var hints = There.Services.GetRequiredService<INodeHints>();
        using var page = There.Services.GetRequiredService<IClientEventSubscriptionSource>().Subscribe(
            [new ClientEventSubscription { Topic = CacheHost.Topic, Scope = ClientEventScope.Global }]);
        await hints.ListeningAsync(ClientEventHint.Channel, Ct);
        (await hints.CatchUpAsync(Ct)).Should().BeTrue();
        var publisher = Here.Services.GetRequiredService<IClientEventPublisher>();

        for (var round = 1; round <= EventRounds; round++) {
            var name = $"round {round}";
            await There.QueryAsync(Id);
            await Here.SucceedAsync(new RenameCacheNote.Command(Id, name));
            await publisher.PublishAsync(new CacheNoteChanged { Id = Id }, ClientEventScope.Global, Ct);
            while ((await page.Events.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct)).Topic != CacheHost.Topic) { }

            (await There.QueryAsync(Id)).Should().Be(name);
        }
    }

    // Whoever sent the command asks another node at once: before the hint is there, when the node is slow or the network is.
    [Fact]
    public async Task Spec0150_FR009_ARequestForACurrentAnswer_HasTheChangeOfACommandThatWasAnsweredBefore() {
        for (var round = 1; round <= 100; round++) {
            var name = $"round {round}";
            await There.QueryAsync(Id);
            await Here.SucceedAsync(new RenameCacheNote.Command(Id, name));

            (await There.QueryCurrentAsync(Id)).Should().Be(name);
        }
    }

    [Fact]
    public async Task Spec0150_FR010_ManyWhoAskForACurrentAnswer_AreAnsweredFromTheCache() {
        var reads = There.Probe.Reads;

        (await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => There.QueryCurrentAsync(Id), Ct))))
            .Should().OnlyContain(static name => name == "old");

        There.Probe.Reads.Should().Be(reads);
    }

    // A thousand pages query again after one event: the first of them runs the handler, for all.
    [Fact]
    public async Task Spec0150_FR010_ManyWhoAskForACurrentAnswer_AfterAChange_RunTheHandlerOnce() {
        await There.QueryAsync(Id);
        await Here.SucceedAsync(new RenameCacheNote.Command(Id, "new"));
        var reads = There.Probe.Reads;

        (await Task.WhenAll(Enumerable.Range(0, 1000).Select(_ => Task.Run(() => There.QueryCurrentAsync(Id), Ct))))
            .Should().OnlyContain(static name => name == "new");

        There.Probe.Reads.Should().Be(reads + 1);
    }

    [Fact]
    public async Task Spec0150_FR032_WorkThatIsNoRequest_GetsACurrentAnswer_WithoutAskingForIt() {
        for (var round = 1; round <= 100; round++) {
            var name = $"round {round}";
            await There.QueryAsync(Id);
            await Here.SucceedAsync(new RenameCacheNote.Command(Id, name));

            (await There.QueryAsWorkAsync(Id)).Should().Be(name);
        }
    }

    internal sealed record CacheNoteChanged : IClientEvent {
        public required string Id { get; init; }
    }

    [JsonSerializable(typeof(CacheNoteChanged))]
    private sealed partial class CacheEventsContext : JsonSerializerContext;

    /// <summary>One node with the module of the tests, whose operations are sent as a transport does, each in a scope of its own.</summary>
    private protected sealed class CacheHost : IAsyncDisposable {
        public const string Topic = "cacheNotes.changed";

        private readonly CommandFailures _failures = new();
        private readonly ServiceProvider _services;

        public CacheHost(Action<IServiceCollection> configure, bool hasModule = true) {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(Probe);
            services.AddSingleton<IUnitOfWorkFailureTranslator>(_failures);
            configure(services);
            services.AddElarionHandlerCaching();
            services.ConfigureElarionJson(static json => json.TypeInfoResolvers.Add(CacheEventsContext.Default));
            services.AddElarionClientEvents(static events => events.AddTopic<CacheNoteChanged>(Topic));
            services.AddElarionHandlerSender();
            services.AddSingleton<ICurrentUser>(new FakeCurrentUser());
            if (hasModule) {
                Fixtures.ElarionAssemblyServices.Register(services);
                CacheTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
            }

            _services = services.BuildServiceProvider();
        }

        public IServiceProvider Services => _services;

        public CacheProbe Probe { get; } = new();

        public HandlerCacheStore Store => _services.GetRequiredService<HandlerCacheStore>();

        public async Task<string?> QueryAsync(string id) {
            return (await SendAsync<GetCacheNote.Query, string>(new GetCacheNote.Query(id))).Value;
        }

        /// <summary>As a request that asks for a current answer does.</summary>
        public async Task<string?> QueryCurrentAsync(string id) {
            var asked = new DispatchScopeContext();
            asked.Set(CacheFreshness.Current);
            return (await SendAsync<GetCacheNote.Query, string>(new GetCacheNote.Query(id), asked: asked)).Value;
        }

        /// <summary>As a job, a consumer or an actor does: in a scope that no transport opened.</summary>
        public async Task<string?> QueryAsWorkAsync(string id) {
            await using var scope = _services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<IHandler<GetCacheNote.Query, Result<string>>>()
                .HandleAsync(new GetCacheNote.Query(id), Ct)).Value;
        }

        public Task<Result<string>> SendAsync<TRequest>(TRequest request) where TRequest : notnull {
            return SendAsync<TRequest, string>(request);
        }

        /// <summary>Sends a command that has to succeed, and fails the test with what refused it.</summary>
        public async Task SucceedAsync<TRequest>(TRequest request) where TRequest : notnull {
            var result = await SendAsync(request);
            if (!result.IsSuccess)
                Assert.Fail($"{request} failed with {result.Error.Code}: {result.Error.Message}{Environment.NewLine}{_failures}");
        }

        public async Task<Result<TResponse>> SendAsync<TRequest, TResponse>(TRequest request, string? idempotencyKey = null,
            DispatchScopeContext? asked = null)
            where TRequest : notnull {
            await using var scope = _services.CreateDispatchScope(asked);
            if (idempotencyKey is not null) scope.ServiceProvider.GetRequiredService<IIdempotencyKeySeed>().Seed(idempotencyKey);
            return await scope.ServiceProvider.GetRequiredService<IHandler<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
        }

        public async Task WriteAsync(SqlInterpolatedStringHandler statement) {
            await using var scope = _services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync(statement, Ct);
        }

        public ValueTask<bool> CatchUpAsync() {
            return _services.GetRequiredService<INodeHints>().CatchUpAsync(Ct);
        }

        public ValueTask DisposeAsync() {
            return _services.DisposeAsync();
        }
    }

    /// <summary>Keeps the exceptions behind the failed results. The result of a lock timeout names neither the statement nor the lock.</summary>
    private sealed class CommandFailures : IUnitOfWorkFailureTranslator {
        private readonly ConcurrentQueue<Exception> _exceptions = new();

        public AppError? Translate(UnitOfWorkFailureContext context) {
            _exceptions.Enqueue(context.Exception);
            return null;
        }

        public override string ToString() {
            return string.Join(Environment.NewLine, _exceptions);
        }
    }
}
