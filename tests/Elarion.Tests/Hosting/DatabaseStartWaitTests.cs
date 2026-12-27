using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.AspNetCore;
using Elarion.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// Spec 0116: the start waits for a database that comes up later, and only for that. The database is an answer a test
/// gives; <c>ElarionHostProcessTests</c> runs the same against a real one.
/// </summary>
public sealed class DatabaseStartWaitTests {
    private static readonly DatabaseProbeResult Refused = new() {
        HasAnswered = false, MayPass = true, Reason = "Failed to connect to 10.0.0.5:5432"
    };

    private static readonly DatabaseProbeResult StartingUp = new() {
        HasAnswered = false, MayPass = true, Reason = "the database system is starting up"
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ADatabaseThatIsThere_IsAskedOnce() {
        var probe = new Probe(DatabaseProbeResult.Answered);
        var log = new Log();

        await Wait(probe, log: log).StartAsync(Ct);

        probe.Asked.Should().Be(1);
        log.Lines.Should().BeEmpty();
    }

    [Fact]
    public async Task ADatabaseThatComesLater_IsWaitedFor_AndEachReasonIsLoggedOnce() {
        var probe = new Probe(Refused, Refused, Refused, StartingUp, StartingUp, DatabaseProbeResult.Answered);
        var log = new Log();
        var time = new FakeTimeProvider();

        await RunAsync(Wait(probe, time, log: log), time);

        probe.Asked.Should().Be(6);
        log.Lines.Should().Equal(
            "Warning: Waiting for the database: Failed to connect to 10.0.0.5:5432",
            "Warning: Waiting for the database: the database system is starting up",
            "Information: The database answers after 5.0 seconds");
    }

    [Fact]
    public async Task ADatabaseThatRefuses_EndsTheStartAtOnce_WithItsOwnException() {
        var refusal = new InvalidOperationException("password authentication failed");
        var probe = new Probe(new DatabaseProbeResult { HasAnswered = false, Reason = refusal.Message, Exception = refusal });

        var act = () => Wait(probe).StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(refusal);
        probe.Asked.Should().Be(1);
    }

    [Fact]
    public async Task ADatabaseThatNeverComes_EndsTheStartAtTheLimit_WithTheLastReason() {
        var probe = new Probe(Refused);
        var time = new FakeTimeProvider();
        var began = time.GetUtcNow();

        var act = () => RunAsync(Wait(probe, time, TimeSpan.FromSeconds(10)), time);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("The database did not answer within 10 seconds: Failed to connect to 10.0.0.5:5432");
        (time.GetUtcNow() - began).Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(10));
        probe.Patience.Should().OnlyContain(patience => patience > TimeSpan.Zero && patience <= TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AStopWhileItWaits_EndsTheWait() {
        using var stop = new CancellationTokenSource();
        var start = Wait(new Probe(Refused), new FakeTimeProvider()).StartAsync(stop.Token);
        start.IsCompleted.Should().BeFalse();

        await stop.CancelAsync();

        var act = () => start;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task OnPostgreSql_NoOtherHostedServiceStarts_BeforeTheDatabaseAnswers() {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        var other = new Recorder();
        // Registered before the composition, as migrations are.
        builder.Services.AddSingleton<IHostedService>(other);
        builder.Services.AddSingleton<IDatabaseProbe>(new Probe(Refused));
        Compose(builder, elarion => elarion.UsePostgreSql("Host=unused").WaitForDatabase(TimeSpan.FromMilliseconds(500)));
        using var host = builder.Build();

        var act = () => host.StartAsync(Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("The database did not answer within 0.5 seconds*");
        other.HasStarted.Should().BeFalse();
    }

    [Fact]
    public async Task WithoutAConnectionString_TheHostSaysThat_AndDoesNotWait() {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        var probe = new Probe(Refused);
        builder.Services.AddSingleton<IDatabaseProbe>(probe);
        Compose(builder, static elarion => elarion.UsePostgreSql((string?)null));
        using var host = builder.Build();

        var act = () => host.StartAsync(Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*connection string*");
        probe.Asked.Should().Be(0);
    }

    [Fact]
    public void OnlyAHostOnPostgreSql_Waits_UnlessItSaysNotTo() {
        Waits(static elarion => elarion.UsePostgreSql("Host=unused")).Should().BeTrue();
        Waits(static elarion => elarion.UsePostgreSql("Host=unused").WaitForDatabase(TimeSpan.Zero)).Should().BeFalse();
        Waits(static elarion => elarion.UseSqlite("Data Source=unused.db")).Should().BeFalse();
        Waits(static elarion => elarion.UseInMemory()).Should().BeFalse();

        var act = () => Waits(static elarion => elarion.WaitForDatabase(TimeSpan.FromSeconds(-1)));
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static DatabaseStartWait Wait(IDatabaseProbe probe, TimeProvider? time = null, TimeSpan? limit = null, Log? log = null) {
        return new DatabaseStartWait(probe, limit ?? TimeSpan.FromMinutes(1), time ?? TimeProvider.System, log ?? new Log());
    }

    private static async Task RunAsync(DatabaseStartWait wait, FakeTimeProvider time) {
        var start = wait.StartAsync(Ct);
        while (!start.IsCompleted) {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        await start;
    }

    private static bool Waits(Action<IElarionBuilder> configure) {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        Compose(builder, configure);
        var hosted = builder.Services.Where(static d => d.ServiceType == typeof(IHostedService)).ToList();
        using var services = builder.Services.BuildServiceProvider();
        return hosted.Count > 1 && hosted[1].ImplementationFactory?.Invoke(services) is DatabaseStartWait;
    }

    private static void Compose(HostApplicationBuilder builder, Action<IElarionBuilder> configure) {
        ElarionComposition.Compose(builder, configure, AspNetCorePackageDefaults.Register,
            static (services, validate) => services.BuildServiceProvider(validate));
    }

    // Gives the answers in order, and the last one again and again.
    private sealed class Probe(params DatabaseProbeResult[] answers) : IDatabaseProbe {
        public ConcurrentQueue<TimeSpan> Patience { get; } = new();

        public int Asked => Patience.Count;

        public Task<DatabaseProbeResult> ProbeAsync(TimeSpan timeout, CancellationToken cancellationToken) {
            Patience.Enqueue(timeout);
            return Task.FromResult(answers[Math.Min(Patience.Count, answers.Length) - 1]);
        }
    }

    private sealed class Recorder : IHostedService {
        public bool HasStarted { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken) {
            HasStarted = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) {
            return Task.CompletedTask;
        }
    }

    private sealed class Log : ILogger<DatabaseStartWait> {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) {
            return true;
        }

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            Lines.Add($"{logLevel}: {formatter(state, exception)}");
        }
    }
}
