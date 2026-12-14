using AwesomeAssertions;
using Elarion.Abstractions.Agents;
using Elarion.Agents;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Agents;

/// <summary>
/// Two nodes over one session store (ADR-0207, ADR-0211): a session is found on either, but its parked turn and the
/// resume of its interrupts stay on the node that runs the turn, which is why a session must be routed to one node.
/// </summary>
public sealed class AgentTwoNodeTests {
    [Fact]
    public async Task On_two_nodes_over_shared_files_a_parked_turn_is_resumed_only_on_its_node() {
        var directory = Path.Combine(Path.GetTempPath(), "elarion-agents-" + Guid.CreateVersion7().ToString("N"));
        try {
            await using var a = AgentTestHost.Create(directory: directory);
            await using var b = AgentTestHost.Create(directory: directory);
            await AssertTurnStaysOnItsNodeAsync(a, b);
        }
        finally {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Parks a turn on <paramref name="a"/> on an approval, and shows what <paramref name="b"/>, a second node over the
    /// same store, does meanwhile: it finds the session, has nothing to resume, and does not see the parked turn (the
    /// guard is per node; relaying a resume and a turn lease in the store are follow-ups, see the spec's plan).
    /// </summary>
    internal static async Task AssertTurnStaysOnItsNodeAsync(AgentTestHost a, AgentTestHost b) {
        var ed = AgentTestHost.User("ed", "editor");
        var ct = TestContext.Current.CancellationToken;
        var session = await a.OpenAsync(ed);

        var asked = await a.RunAsync(ed, session, """call notes_create {"title":"Groceries"}""");
        var interrupt = asked.Interrupts.Should().ContainSingle().Subject;

        await using (var scope = b.As(ed))
            (await scope.ServiceProvider.GetRequiredService<AgentSessions>().GetAsync(session, ct)).IsSuccess
                .Should().BeTrue("the store is shared");
        (await b.ResumeAsync(ed, session, AgentTestHost.Approve(interrupt))).Error!.Code
            .Should().Be(AgentRunErrors.NothingToResume, "the parked turn lives on the node that ran it");
        (await b.RunAsync(ed, session, "call notes_list {}")).Error.Should().BeNull(
            "the running-turn guard is per node: the documented limit");

        var resumed = await a.ResumeAsync(ed, session, AgentTestHost.Approve(interrupt));
        resumed.Results.Should().ContainSingle("the resume that reached the turn's node was taken");
        a.Notes.Notes.Should().ContainSingle();
        b.Notes.Notes.Should().BeEmpty();
        (await b.Get<IAgentSessionStore>().FindAsync(session, ct)).Should().NotBeNull();
    }
}
