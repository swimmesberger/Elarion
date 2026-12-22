using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Testing;

/// <summary>
/// The concurrent test call of spec 0024: the copies run at once, each in its own scope, and every result comes back in
/// the order of the copies. Its use against a database is in the session lock and key statement tests.
/// </summary>
public sealed class ConcurrentCallsTests {
    private const int Copies = 8;

    // Generous: the copies only have to reach one point together, which takes microseconds when they run at once.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RunAsync_EveryCopyIsRunningBeforeAnyEnds_AndResultsComeInTheOrderOfTheCopies() {
        var entered = 0;
        var everyoneIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var results = await ConcurrentCalls.RunAsync(Copies, async (index, ct) => {
            if (Interlocked.Increment(ref entered) == Copies) everyoneIn.SetResult();
            // A copy run after another one ended would wait here for ever: none ends before all have entered.
            await everyoneIn.Task.WaitAsync(Patience, ct);
            return index;
        }, Ct);

        results.Should().Equal(Enumerable.Range(0, Copies));
    }

    [Fact]
    public async Task RunAsync_WithAProvider_GivesEveryCopyItsOwnScope() {
        var services = new ServiceCollection();
        services.AddScoped<ScopeMarker>();
        await using var provider = services.BuildServiceProvider();

        var markers = await ConcurrentCalls.RunAsync(provider, Copies,
            (scope, _, _) => Task.FromResult(scope.GetRequiredService<ScopeMarker>()), Ct);

        markers.Distinct().Should().HaveCount(Copies);
    }

    [Fact]
    public async Task RunAsync_ACopyThrows_FailsWithItsExceptionAfterEveryCopyEnded() {
        var ended = 0;

        var run = async () => await ConcurrentCalls.RunAsync(Copies, async (index, ct) => {
            await Task.Yield();
            if (index == 3) throw new InvalidOperationException("copy 3 failed");

            Interlocked.Increment(ref ended);
            return index;
        }, Ct);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("copy 3 failed");
        ended.Should().Be(Copies - 1);
    }

    [Fact]
    public async Task Spec0088_FR010_SendAsync_SendsEveryCopyThroughTheWayInInItsOwnScope() {
        await using var provider = Host();

        var results = await ConcurrentCalls.SendAsync<Ping, ScopeMarker>(provider, new Ping(), Copies, cancellationToken: Ct);

        results.Should().AllSatisfy(result => result.IsSuccess.Should().BeTrue());
        results.Select(result => result.Value).Distinct().Should().HaveCount(Copies);
        provider.GetRequiredService<WayInCalls>().Count.Should().Be(Copies, "each copy is a caller");
    }

    [Fact]
    public async Task Spec0088_FR012_SendAsync_ForAHandlerThatIsNoOperation_Throws_NamingTheApplicationsPath() {
        var services = new ServiceCollection();
        services.AddScoped<IHandler<Ping, Result<ScopeMarker>>, PingHandler>();
        services.AddScoped<ScopeMarker>();
        await using var provider = services.BuildServiceProvider();

        var send = async () => await ConcurrentCalls.SendAsync<Ping, ScopeMarker>(provider, new Ping(), Copies,
            cancellationToken: Ct);

        var thrown = (await send.Should().ThrowAsync<InvalidOperationException>()).Which;
        thrown.Message.Should().Contain(typeof(Ping).FullName!).And.Contain("[Operation]")
            .And.Contain("ConcurrentCalls.RunAsync").And.Contain("IHandlerSender");
    }

    [Fact]
    public async Task SendAsync_ACopyThatFailsBeforeTheBarrier_DoesNotKeepTheOthersWaiting() {
        await using var provider = Host();

        var send = async () => await ConcurrentCalls.SendAsync<Ping, ScopeMarker>(provider,
            index => index == 0 ? throw new InvalidOperationException("no request") : new Ping(), Copies,
            cancellationToken: Ct).WaitAsync(Patience, Ct);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("no request");
    }

    [Fact]
    public async Task SendAsync_OnAUnitOfWorkWithoutATransaction_IsRefused() {
        var services = new ServiceCollection();
        services.AddScoped<IHandler<Ping, Result<ScopeMarker>>, PingHandler>();
        services.AddScoped<ScopeMarker>();
        services.AddScoped<IUnitOfWork, NoTransaction>();
        await using var provider = services.BuildServiceProvider();

        var send = async () => await ConcurrentCalls.SendAsync<Ping, ScopeMarker>(provider, new Ping(), Copies,
            cancellationToken: Ct);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("*need a database*");
    }

    [Fact]
    public async Task Calls_WithFewerThanOneCopy_AreRejected() {
        await using var provider = Host();

        var run = async () => await ConcurrentCalls.RunAsync(0, (_, _) => Task.FromResult(0), Ct);
        var send = async () => await ConcurrentCalls.SendAsync<Ping, ScopeMarker>(provider, new Ping(), 0,
            cancellationToken: Ct);

        await run.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await send.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    // An operation, registered as its handler and as its way in, which counts the callers it served.
    private static ServiceProvider Host() {
        var services = new ServiceCollection();
        services.AddScoped<IHandler<Ping, Result<ScopeMarker>>, PingHandler>();
        services.AddScoped<IOperation<Ping, Result<ScopeMarker>>, PingWayIn>();
        services.AddScoped<ScopeMarker>();
        services.AddSingleton<WayInCalls>();
        return services.BuildServiceProvider();
    }

    private sealed class ScopeMarker;

    private sealed class WayInCalls {
        private int _count;

        public int Count => _count;

        public void Add() {
            Interlocked.Increment(ref _count);
        }
    }

    private sealed class PingWayIn(IHandler<Ping, Result<ScopeMarker>> handler, WayInCalls calls)
        : IOperation<Ping, Result<ScopeMarker>> {
        public ValueTask<Result<ScopeMarker>> HandleAsync(Ping request, CancellationToken ct) {
            calls.Add();
            return handler.HandleAsync(request, ct);
        }
    }

    private sealed record Ping : ICommand;

    private sealed class PingHandler(ScopeMarker marker) : IHandler<Ping, Result<ScopeMarker>> {
        public ValueTask<Result<ScopeMarker>> HandleAsync(Ping request, CancellationToken ct) {
            return ValueTask.FromResult<Result<ScopeMarker>>(marker);
        }
    }

    private sealed class NoTransaction : IUnitOfWork {
        public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
            throw new InvalidOperationException("Not begun in this test.");
        }
    }
}
