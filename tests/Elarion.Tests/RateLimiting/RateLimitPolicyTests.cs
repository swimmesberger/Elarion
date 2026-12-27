using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.RateLimiting;

/// <summary>What a policy counts, and with which limiter (spec 0137, FR-005 to FR-011).</summary>
public sealed class RateLimitPolicyTests {
    private static readonly TimeSpan LongWindow = TimeSpan.FromHours(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IOperationRateLimiter Limiter(Action<IServiceCollection> configure) {
        var services = new ServiceCollection();
        configure(services);
        return services.BuildServiceProvider().GetRequiredService<IOperationRateLimiter>();
    }

    private static RateLimitedCall Call(string policy = "a", string? user = null, string? address = null) {
        return new RateLimitedCall {
            Policy = policy, Operation = "doors.knock", User = user is null ? null : User(user),
            Address = address is null ? null : IPAddress.Parse(address)
        };
    }

    private static ICurrentUser User(string id) {
        var scope = new ServiceCollection().AddElarionClaimsCurrentUser(o => o.UserIdClaimType = "sub")
            .BuildServiceProvider().CreateScope();
        var context = new DispatchScopeContext();
        context.Set(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", id)], "test")));
        scope.ServiceProvider.SeedScope(context);
        return scope.ServiceProvider.GetRequiredService<ICurrentUser>();
    }

    [Fact]
    public async Task Spec0137_FR005_FR018_ACallerHasItsCalls_AndLearnsWhenToTryAgain() {
        var limiter = Limiter(static s => s.AddElarionRateLimit("a", 2, LongWindow));

        (await limiter.CountAsync(Call(), Ct)).Should().BeNull();
        (await limiter.CountAsync(Call(), Ct)).Should().BeNull();
        var refusal = (await limiter.CountAsync(Call(), Ct))!;

        refusal.Kind.Should().Be(ErrorKind.RateLimited);
        refusal.Code.Should().Be(ErrorCodes.RateLimited);
        var wait = refusal.Data.Should().BeOfType<RateLimitedData>().Which.RetryAfterSeconds!.Value;
        wait.Should().BeInRange(3_500, 3_600);
        refusal.Message.Should().Be($"Too many calls. Try again in {wait} seconds.");
    }

    // The one test that waits: the platform's limiter reads the system's clock.
    [Fact]
    public async Task Spec0137_FR005_TheNextWindow_LetsTheCallerInAgain() {
        var limiter = Limiter(static s => s.AddElarionRateLimit("a", 1, TimeSpan.FromMilliseconds(300)));
        (await limiter.CountAsync(Call(), Ct)).Should().BeNull();

        AppError? refusal;
        var tries = 0;
        do {
            await Task.Delay(100, Ct);
            refusal = await limiter.CountAsync(Call(), Ct);
        } while (refusal is not null && ++tries < 100);

        refusal.Should().BeNull();
    }

    [Fact]
    public async Task Spec0137_FR005_CallsAtTheSameTime_AreCountedExactly() {
        var limiter = Limiter(static s => s.AddElarionRateLimit("a", 10, LongWindow));

        var answers = await Task.WhenAll(Enumerable.Range(0, 200)
            .Select(_ => Task.Run(() => limiter.CountAsync(Call(), Ct).AsTask(), Ct)));

        answers.Count(static refusal => refusal is null).Should().Be(10);
    }

    [Theory]
    [InlineData("ada", "192.0.2.1", "ada", "192.0.2.2", true)] // a user is one caller wherever they are
    [InlineData("ada", "192.0.2.1", "bob", "192.0.2.1", false)] // two users behind one address are two
    [InlineData(null, "192.0.2.1", null, "192.0.2.1", true)]
    [InlineData(null, "192.0.2.1", null, "::ffff:192.0.2.1", true)]
    [InlineData(null, "192.0.2.1", null, "192.0.2.2", false)]
    [InlineData(null, "2001:db8:1:2::1", null, "2001:db8:1:2:ffff::9", true)]
    [InlineData(null, "2001:db8:1:2::1", null, "2001:db8:1:3::1", false)]
    [InlineData(null, null, null, null, true)] // no address: one caller
    [InlineData(null, "192.0.2.1", "192.0.2.1", null, false)] // a user cannot take the count of an address
    public async Task Spec0137_FR006_TheCaller_IsTheUser_AndOtherwiseTheNetwork(
        string? user, string? address, string? otherUser, string? otherAddress, bool same) {
        var limiter = Limiter(static s => s.AddElarionRateLimit("a", 1, LongWindow));
        (await limiter.CountAsync(Call(user: user, address: address), Ct)).Should().BeNull();

        var second = await limiter.CountAsync(Call(user: otherUser, address: otherAddress), Ct);

        (second is not null).Should().Be(same);
    }

    [Fact]
    public async Task Spec0137_FR007_AFunctionOfTheHost_SaysWhatCountsTogether() {
        var seen = new List<RateLimitedCall>();
        var limiter = Limiter(s => s.AddElarionRateLimit("a", 1, LongWindow, call => {
            seen.Add(call);
            return "everybody";
        }));

        (await limiter.CountAsync(Call(user: "ada", address: "192.0.2.1"), Ct)).Should().BeNull();
        (await limiter.CountAsync(Call(user: "bob", address: "192.0.2.2"), Ct)).Should().NotBeNull();

        seen[0].Operation.Should().Be("doors.knock");
        seen[0].User!.UserId.Should().Be("ada");
        seen[0].Address.Should().Be(IPAddress.Parse("192.0.2.1"));
    }

    [Fact]
    public async Task Spec0137_FR008_TwoPolicies_DoNotShareACount_ThoughTheirKeysAreEqual() {
        var limiter = Limiter(static s => s
            .AddElarionRateLimit("a", 1, LongWindow, static _ => "x")
            .AddElarionRateLimit("b", 1, LongWindow, static _ => "x"));

        (await limiter.CountAsync(Call("a"), Ct)).Should().BeNull();
        (await limiter.CountAsync(Call("b"), Ct)).Should().BeNull();
        (await limiter.CountAsync(Call("a"), Ct)).Should().NotBeNull();
    }

    [Fact]
    public void Spec0137_FR009_ASecondRegistration_AndANumberThatIsNoLimit_Fail() {
        var services = new ServiceCollection().AddElarionRateLimit("a", 1, LongWindow);

        FluentActions.Invoking(() => services.AddElarionRateLimit("a", 2, LongWindow))
            .Should().Throw<InvalidOperationException>().WithMessage("*'a' is already registered*");
        FluentActions.Invoking(() => services.AddElarionRateLimit("b", 0, LongWindow))
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => services.AddElarionRateLimit("b", 1, TimeSpan.Zero))
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => services.AddElarionRateLimit(" ", 1, LongWindow)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Spec0137_FR010_APolicyNobodyRegistered_FailsTheCall() {
        var limiter = Limiter(static s => s.AddElarionRateLimit("a", 1, LongWindow));

        var act = async () => await limiter.CountAsync(Call("other"), Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*'doors.knock'*'other'*AddElarionRateLimit(\"other\"*");
    }

    [Fact]
    public async Task Spec0137_FR011_ALimiterOfTheHost_Counts_AndItsKeyHoldsThePolicysName() {
        var store = new Dictionary<string, int>();
        // Two nodes with one store between them.
        var nodes = Enumerable.Range(0, 2)
            .Select(_ => Limiter(s => s.AddElarionRateLimit("a", (_, key) => new RemoteLimiter(store, key, 3), static _ => "x")))
            .ToArray();

        for (var i = 0; i < 3; i++) (await nodes[i % 2].CountAsync(Call(), Ct)).Should().BeNull();
        var refusal = (await nodes[1].CountAsync(Call(), Ct))!;

        refusal.Data.Should().BeOfType<RateLimitedData>().Which.RetryAfterSeconds.Should().Be(42);
        store.Keys.Should().Equal("a:x");
    }

    [Fact]
    public async Task Spec0137_FR011_ALimiterThatFails_FailsTheCall_AndDoesNotLetItIn() {
        var limiter = Limiter(static s => s.AddElarionRateLimit("a", static (_, key) => new RemoteLimiter(null, key, 3)));

        var act = async () => await limiter.CountAsync(Call(), Ct);

        await act.Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task Spec0137_FR011_ALimiterOfCallsAtTheSameTime_IsRefused() {
        var limiter = Limiter(static s => s.AddElarionRateLimit("a", static (_, _) =>
            new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = 1 })));

        var act = async () => await limiter.CountAsync(Call(), Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*'a'*at the same time*");
    }

    [Fact]
    public async Task Spec0137_FR023_AnImplementationOfTheHost_ReplacesTheCounting() {
        var limiter = Limiter(static s => s
            .AddSingleton<IOperationRateLimiter, ClosedLimiter>().AddElarionRateLimit("a", 1, LongWindow));

        (await limiter.CountAsync(Call(), Ct))!.Message.Should().Be("closed");
    }

    private sealed class ClosedLimiter : IOperationRateLimiter {
        public ValueTask<AppError?> CountAsync(RateLimitedCall call, CancellationToken ct) {
            return new ValueTask<AppError?>(AppError.RateLimited("closed"));
        }
    }

    // Behaves as the limiter of RedisRateLimiting does: the synchronous way always refuses, the time to wait is whole
    // seconds under a name of its own, and an unreachable store throws.
    private sealed class RemoteLimiter(Dictionary<string, int>? store, string key, int limit) : RateLimiter {
        public override TimeSpan? IdleDuration => null;

        public override RateLimiterStatistics? GetStatistics() {
            return null;
        }

        protected override RateLimitLease AttemptAcquireCore(int permitCount) {
            return new Lease(false);
        }

        protected override async ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken) {
            await Task.Yield();
            if (store is null) throw new TimeoutException("The store does not answer.");

            return new Lease((store[key] = store.GetValueOrDefault(key) + 1) <= limit);
        }

        private sealed class Lease(bool acquired) : RateLimitLease {
            public override bool IsAcquired => acquired;

            public override IEnumerable<string> MetadataNames => ["RATELIMIT_LIMIT", "RATELIMIT_RETRYAFTER"];

            public override bool TryGetMetadata(string metadataName, out object? metadata) {
                metadata = metadataName switch { "RATELIMIT_LIMIT" => "3", "RATELIMIT_RETRYAFTER" => 42, _ => null };
                return metadata is not null;
            }
        }
    }
}
