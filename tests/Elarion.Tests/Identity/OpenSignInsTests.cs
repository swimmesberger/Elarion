using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Identity;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary>
/// The list of what is open and when its checks are asked (spec 0141), with a check of the test and a clock it moves.
/// </summary>
public sealed class OpenSignInsTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0141_FR008_WithoutANotice_ItEndsWithinAMinute_AndTheOthersStay() {
        await using var node = await Node.StartAsync();
        using var mine = await node.OpenAsync("me");
        using var other = await node.OpenAsync("other");

        node.Script.Close("me");
        node.Time.Advance(TimeSpan.FromSeconds(59));

        await SignInScript.Eventually(() => mine!.Ended.IsCancellationRequested);
        other!.Ended.IsCancellationRequested.Should().BeFalse();
        node.SignIns.Count.Should().Be(1);
    }

    [Fact]
    public async Task Spec0141_FR018_ANotice_EndsWhatThePrincipalHasOpen_AndEndsNothingByItself() {
        await using var node = await Node.StartAsync();
        using var first = await node.OpenAsync("me");
        using var second = await node.OpenAsync("me");
        using var other = await node.OpenAsync("other");

        node.SignIns.AskAgain("me");
        await SignInScript.Eventually(() => node.Script.Questions.Count == 4);
        first!.Ended.IsCancellationRequested.Should().BeFalse("the check says that it holds");

        node.Script.Close("me");
        node.Script.Close("other");
        node.SignIns.AskAgain("me");

        await SignInScript.Eventually(() => first.Ended.IsCancellationRequested && second!.Ended.IsCancellationRequested);
        other!.Ended.IsCancellationRequested.Should().BeFalse("nobody asked about it yet");
        node.Script.Questions.Last().Ids.Should().Equal("me", "me");
    }

    [Fact]
    public async Task Spec0141_FR009_OneThatEndedAlready_IsNotOpened() {
        await using var node = await Node.StartAsync();
        node.Script.Close("me");

        (await node.OpenAsync("me")).Should().BeNull();
        node.SignIns.Count.Should().Be(0);
    }

    [Fact]
    public async Task Spec0141_FR009_AChangeWhileItOpens_FindsIt() {
        await using var node = await Node.StartAsync();
        var asked = new TaskCompletionSource();
        var answer = new TaskCompletionSource();
        node.Script.BeforeAnswer = async _ => {
            if (asked.TrySetResult()) await answer.Task;
        };

        // The check has read that all is well when the change commits; the notice must find what is being opened.
        var opening = node.OpenAsync("me").AsTask();
        await asked.Task.WaitAsync(Ct);
        node.Script.Close("me");
        node.SignIns.AskAgain("me");
        await SignInScript.Eventually(() => node.SignIns.Count == 0);
        answer.SetResult();

        (await opening).Should().BeNull();
    }

    [Fact]
    public async Task Spec0141_FR010_ACheckThatFails_EndsNothing_IsLogged_AndTheOtherStillCounts() {
        var log = new LogLines();
        await using var node = await Node.StartAsync(services => {
            services.AddSingleton<ILoggerProvider>(log);
            services.AddElarionSignInCheck<FailingCheck>();
        });
        using var metrics = new MeterCollector(SignInTelemetry.MeterName);
        using var mine = await node.OpenAsync("me");
        using var other = await node.OpenAsync("other");
        mine.Should().NotBeNull("a check that fails refuses nothing");

        node.Script.Close("me");
        node.Time.Advance(OpenSignIns.Interval);

        await SignInScript.Eventually(() => mine!.Ended.IsCancellationRequested);
        other!.Ended.IsCancellationRequested.Should().BeFalse();
        log.Lines.Should().Contain(line => line.Contains(nameof(FailingCheck)) && line.Contains("did not answer"));
        // FR-022: which check, and who only in the log.
        log.Lines.Should().Contain(line =>
            line.Contains("Ending thing of me") && line.Contains(nameof(ScriptedSignInCheck)));
        metrics.Measurements.Should().Contain(measurement => measurement.InstrumentName == "elarion.sign_ins.check_failed"
            && measurement.HasTag(SignInTelemetry.CheckTag, nameof(FailingCheck)));
        metrics.Measurements.Where(static measurement => measurement.InstrumentName == "elarion.sign_ins.ended"
                && measurement.HasTag(SignInTelemetry.CheckTag, nameof(ScriptedSignInCheck)))
            .Should().NotBeEmpty().And.OnlyContain(static measurement => measurement.Tags.Count == 1);
    }

    [Fact]
    public async Task Spec0141_FR010_ACheckThatHangs_IsNotWaitedFor_AndIsAskedAgain() {
        var script = new SignInScript();
        await using var provider = Services(script).BuildServiceProvider();
        var time = (FakeTimeProvider)provider.GetRequiredService<TimeProvider>();
        using var signIns = new OpenSignIns(provider, provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetServices<SignInCheckDescriptor>(), time) { AnswerTimeout = TimeSpan.FromMilliseconds(100) };
        await signIns.StartAsync(Ct);
        // It does not even look at its token.
        script.BeforeAnswer = static _ => Task.Delay(Timeout.Infinite, CancellationToken.None);
        script.Close("me");

        using var mine = await signIns.OpenAsync(SignInScript.Person("me"), "thing", Ct);
        mine.Should().NotBeNull();
        script.BeforeAnswer = null;
        time.Advance(OpenSignIns.Interval);

        await SignInScript.Eventually(() => mine!.Ended.IsCancellationRequested);
        await signIns.StopAsync(Ct);
    }

    [Fact]
    public async Task Spec0141_FR019_OneOfTwoChecks_IsEnough() {
        await using var node = await Node.StartAsync(static services => services.AddElarionSignInCheck<GuestCheck>());
        using var person = await node.OpenAsync("me");

        (await node.SignIns.OpenAsync(SignInScript.Person("guest"), "thing", Ct)).Should().BeNull();
        person.Should().NotBeNull();
    }

    [Fact]
    public async Task Spec0141_FR005_WhoIsNotSignedIn_IsNeverAskedAbout() {
        await using var node = await Node.StartAsync();

        using var nobody = await node.SignIns.OpenAsync(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "me")])),
            "thing", Ct);
        node.Time.Advance(TimeSpan.FromMinutes(5));

        nobody.Should().NotBeNull();
        node.SignIns.Count.Should().Be(0);
        node.Script.Questions.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0141_FR023_WhileNothingIsOpen_NoCheckIsAsked() {
        await using var node = await Node.StartAsync();
        var mine = await node.OpenAsync("me");
        node.Script.Questions.Should().ContainSingle();
        mine!.Dispose();

        node.Time.Advance(TimeSpan.FromMinutes(10));
        node.SignIns.AskAgain("me");
        await Task.Delay(100, Ct);
        node.Script.Questions.Should().ContainSingle("it is over");

        // And from the next one on it is asked again.
        using var next = await node.OpenAsync("me");
        node.Time.Advance(OpenSignIns.Interval);
        await SignInScript.Eventually(() => node.Script.Questions.Count == 3);
    }

    [Fact]
    public async Task Spec0141_FR020_ACheckGetsManyPrincipalsInOneCall() {
        await using var node = await Node.StartAsync();
        var open = new List<IOpenSignIn?>();
        for (var number = 0; number < 250; number++) open.Add(await node.OpenAsync("u" + number % 125));
        node.Script.Questions.Clear();

        node.Time.Advance(OpenSignIns.Interval);
        await SignInScript.Eventually(() => node.Script.Questions.Sum(static question => question.Ids.Length) == 250);

        // A hundred ids to a question, and one that has several open in one question only.
        node.Script.Questions.Select(static question => question.Ids.Distinct().Count()).Order().Should().Equal(25, 100);
        foreach (var each in open) each!.Dispose();
    }

    [Fact]
    public async Task Spec0141_FR020_ACheckRunsInTheTenantOfItsPrincipals() {
        await using var node = await Node.StartAsync(static services => {
            services.AddElarionClaimsCurrentUser();
            services.AddElarionTenantScoping();
        });
        using var acme = await node.SignIns.OpenAsync(SignInScript.Person("a", new Claim("tenant", "acme")), "thing", Ct);
        using var globex = await node.SignIns.OpenAsync(SignInScript.Person("g", new Claim("tenant", "globex")), "thing", Ct);
        using var none = await node.SignIns.OpenAsync(SignInScript.Person("n"), "thing", Ct);
        node.Script.Questions.Clear();

        node.Time.Advance(OpenSignIns.Interval);
        await SignInScript.Eventually(() => node.Script.Questions.Count == 3);

        node.Script.Questions.Select(static question => (question.Tenant, question.Ids.Single()))
            .Should().BeEquivalentTo([("acme", "a"), ("globex", "g"), ((string?)null, "n")]);
    }

    [Fact]
    public async Task WhenItsTenantCannotBeFound_ItStaysInTheList_AndIsCheckedOnceItCan() {
        var resolver = new FailingTenants();
        await using var node = await Node.StartAsync(services => {
            services.AddElarionTenantScoping();
            services.Replace(ServiceDescriptor.Singleton<ITenantResolver>(resolver));
        });
        node.Script.Close("me");
        using var open = await node.OpenAsync("me");
        open.Should().NotBeNull("nobody could be asked, and that refuses nothing");

        resolver.Fails = false;
        node.Time.Advance(OpenSignIns.Interval);

        await SignInScript.Eventually(() => open!.Ended.IsCancellationRequested);
        node.Script.Questions.Last().Tenant.Should().Be("acme");
    }

    [Fact]
    public async Task ItsEntry_IsNotEndedAnyMore_OnceItIsDisposed() {
        await using var node = await Node.StartAsync();
        var mine = await node.OpenAsync("me");
        var ended = mine!.Ended;
        mine.Dispose();
        mine.Dispose();

        node.Script.Close("me");
        node.SignIns.AskAgain("me");
        await Task.Delay(100, Ct);

        ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task ItListensOnlyOnceItRuns_AndThenAlsoForWhatOpenedBefore() {
        // Listening costs a database connection, and nobody would read what a list hears that does not run.
        var hints = new CountingHints();
        await using var provider = Services(new SignInScript()).ReplaceNodeHints(hints).BuildServiceProvider();
        var signIns = provider.GetRequiredService<OpenSignIns>();
        using var before = await signIns.OpenAsync(SignInScript.Person("me"), "thing", Ct);
        hints.Listeners.Should().Be(0);

        await signIns.StartAsync(Ct);
        hints.Listeners.Should().Be(1);
        using var after = await signIns.OpenAsync(SignInScript.Person("other"), "thing", Ct);
        hints.Listeners.Should().Be(1);
        await signIns.StopAsync(Ct);

        hints.Listeners.Should().Be(0);
    }

    [Fact]
    public async Task WithoutACheck_NothingIsKept() {
        await using var provider = new ServiceCollection().AddElarionSignIns().BuildServiceProvider();
        var signIns = await provider.StartSignInsAsync();

        using var open = await signIns.OpenAsync(SignInScript.Person("me"), "thing", Ct);

        open.Should().NotBeNull();
        signIns.Count.Should().Be(0);
        await signIns.StopAsync(Ct);
    }

    [Fact]
    public void ACheckRegisteredTwice_IsAskedOnce() {
        var services = new ServiceCollection()
            .AddElarionSignInCheck<GuestCheck>().AddElarionSignInCheck<FailingCheck>().AddElarionSignInCheck<GuestCheck>();

        services.Count(static descriptor => descriptor.ServiceType == typeof(SignInCheckDescriptor)).Should().Be(2);
        services.Count(static descriptor => descriptor.ServiceType == typeof(IHostedService)).Should().Be(1);
    }

    private static IServiceCollection Services(SignInScript script) {
        return new ServiceCollection().AddLogging()
            .AddSingleton<TimeProvider>(new FakeTimeProvider(DateTimeOffset.UtcNow))
            .AddScriptedSignInCheck(script);
    }

    private sealed class Node(ServiceProvider provider, SignInScript script, OpenSignIns signIns) : IAsyncDisposable {
        public SignInScript Script => script;

        public OpenSignIns SignIns => signIns;

        public FakeTimeProvider Time => (FakeTimeProvider)provider.GetRequiredService<TimeProvider>();

        public static async Task<Node> StartAsync(Action<IServiceCollection>? configure = null) {
            var script = new SignInScript();
            var services = Services(script);
            configure?.Invoke(services);
            var provider = services.BuildServiceProvider();
            return new Node(provider, script, await provider.StartSignInsAsync());
        }

        public ValueTask<IOpenSignIn?> OpenAsync(string userId) {
            return signIns.OpenAsync(SignInScript.Person(userId), "thing", Ct);
        }

        public async ValueTask DisposeAsync() {
            await signIns.StopAsync(CancellationToken.None);
            await provider.DisposeAsync();
        }
    }

    private sealed class FailingTenants : ITenantResolver {
        public bool Fails { get; set; } = true;

        public string? Resolve() {
            return Fails ? throw new InvalidOperationException("The tenants are away.") : "acme";
        }
    }

    private sealed class FailingCheck : ISignInCheck {
        public ValueTask<IReadOnlyCollection<ClaimsPrincipal>> FindEndedAsync(IReadOnlyList<ClaimsPrincipal> principals,
            CancellationToken cancellationToken) {
            throw new InvalidOperationException("The database is away.");
        }
    }

    private sealed class GuestCheck : ISignInCheck {
        public ValueTask<IReadOnlyCollection<ClaimsPrincipal>> FindEndedAsync(IReadOnlyList<ClaimsPrincipal> principals,
            CancellationToken cancellationToken) {
            return ValueTask.FromResult<IReadOnlyCollection<ClaimsPrincipal>>(
                [.. principals.Where(static principal => principal.HasClaim("sub", "guest"))]);
        }
    }

    private sealed class LogLines : ILoggerProvider, ILogger {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

        public IReadOnlyCollection<string> Lines => _lines;

        public ILogger CreateLogger(string categoryName) {
            return this;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            _lines.Enqueue(formatter(state, exception));
        }

        public void Dispose() {
        }
    }

    private sealed class CountingHints : INodeHints, IAsyncDisposable {
        public int Listeners { get; private set; }

        public bool ReachesOtherNodes => true;

        public void Send(string channel, string text) {
        }

        public Task SendAsync(string channel, string text, Task<bool>? commit = null) {
            return Task.CompletedTask;
        }

        public IAsyncDisposable Listen(string channel, INodeHintListener listener) {
            Listeners++;
            return this;
        }

        public ValueTask<bool> CatchUpAsync(CancellationToken cancellationToken = default) {
            return ValueTask.FromResult(true);
        }

        public ValueTask DisposeAsync() {
            Listeners--;
            return ValueTask.CompletedTask;
        }
    }
}
