using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Coordination;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Coordination;

/// <summary>What a node that counts as the only one makes of the answers it gets (spec 0150, FR-035), without a database.</summary>
public sealed class OtherNodesCheckTests {
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly JobLogs _logs = new();
    private readonly HintLog _heard = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0150_FR035_TwoDeploymentsWithinAMinute_AreNoMistake() {
        await AskAsync(["old"], ["new"], []);

        Warnings.Should().BeEmpty();
        // Once for each that has gone, after the one it is told when it begins to listen.
        _heard.Listenings.Should().Be(3);
    }

    [Fact]
    public async Task Spec0150_FR035_ANodeThatStaysForAMinute_IsAMistake_WheneverItCame() {
        await AskAsync([], ["other"], ["other"], ["other"], []);

        Warnings.Should().ContainSingle().Which.Should().Contain("other").And.Contain("Elarion:SeveralNodes");
    }

    [Fact]
    public async Task Spec0150_FR035_ANodeThatGoesWhileAnotherStays_HasChangedThingsAllTheSame() {
        await AskAsync(["leaves", "stays"], ["stays"], ["stays"]);

        _heard.Listenings.Should().Be(2);
    }

    [Fact]
    public async Task Spec0150_FR035_AQuestionThatFails_SaysNothingOfTheOthers() {
        await AskAsync(["old"], null, []);

        Warnings.Should().BeEmpty();
        _heard.Listenings.Should().Be(2);
    }

    private IEnumerable<string> Warnings => _logs.Entries.Where(static entry => entry.Level >= LogLevel.Warning).Select(static entry => entry.Message);

    private async Task AskAsync(params string[]?[] answers) {
        var hints = new InProcessNodeHints(NullLogger<InProcessNodeHints>.Instance);
        await using var _ = hints.Listen("one", _heard);
        using var logging = LoggerFactory.Create(builder => builder.AddProvider(_logs).SetMinimumLevel(LogLevel.Debug));
        using var check = new OtherNodesCheck(hints, new Answers(answers), _time, logging.CreateLogger<OtherNodesCheck>());
        await check.StartAsync(Ct);
        for (var asked = 1; asked <= answers.Length; asked++) {
            await Wait.UntilAsync(() => check.Asked == asked);
            if (asked == answers.Length) break;

            // The clock moves only once the node waits for it, and one question at a time.
            await Wait.UntilAsync(() => {
                if (check.Asked == asked) _time.Advance(OtherNodesCheck.Interval);
                return check.Asked > asked;
            });
        }

        await check.StopAsync(Ct);
    }

    private sealed class Answers(string[]?[] answers) : INodeHintsProvider {
        private int _next;

        public INodeHints Create() {
            throw new NotSupportedException();
        }

        public ValueTask<IReadOnlyList<string>> FindOtherNodesAsync(CancellationToken cancellationToken) {
            var answer = answers[Math.Min(_next++, answers.Length - 1)];
            return answer is null ? throw new InvalidOperationException("away") : new ValueTask<IReadOnlyList<string>>(answer);
        }
    }
}
