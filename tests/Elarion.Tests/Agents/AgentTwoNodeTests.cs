using AwesomeAssertions;
using Elarion.Abstractions.Agents;
using Elarion.Agents;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Agents;

/// <summary>
/// Two nodes over one session store (ADR-0207): a session is found on either, but its turn and the answers to its
/// approvals stay on the node that runs the turn, which is why a session must be routed to one node.
/// </summary>
public sealed class AgentTwoNodeTests {
    [Fact]
    public async Task On_two_nodes_over_shared_files_an_approval_is_answered_only_on_the_node_running_the_turn() {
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
    /// Runs a turn on <paramref name="a"/> that waits for an approval, and shows what <paramref name="b"/>, a second
    /// node over the same store, does meanwhile: it finds the session, refuses the answer saying why, and does not see
    /// the running turn (the guard is per node; a turn lease in the store is a follow-up, see the spec's plan).
    /// </summary>
    internal static async Task AssertTurnStaysOnItsNodeAsync(AgentTestHost a, AgentTestHost b) {
        var ed = AgentTestHost.User("ed", "editor");
        var ct = TestContext.Current.CancellationToken;
        var session = await a.OpenAsync(ed);
        AppErrorSnapshot? wrongNode = null;
        bool? secondTurnStarted = null;

        var items = await a.RunAsync(ed, session, """call notes_create {"title":"Groceries"}""", async approval => {
            await using (var scope = b.As(ed)) {
                var sessions = scope.ServiceProvider.GetRequiredService<AgentSessions>();
                (await sessions.GetAsync(session, ct)).IsSuccess.Should().BeTrue("the store is shared");
                var answered = await sessions.AnswerApprovalAsync(session, approval.ToolCallId, true, null, ct);
                wrongNode = new AppErrorSnapshot(answered.Error!.Code, answered.Error.Message);
                secondTurnStarted = (await sessions.RunTurnAsync(session, "hello", ct)).IsSuccess;
            }

            await a.AnswerAsync(ed, session, approval.ToolCallId, true);
        }).WaitAsync(TimeSpan.FromSeconds(30), ct);

        wrongNode!.Code.Should().Be(AgentSessions.ApprovalNotFound);
        wrongNode.Message.Should().Contain("on this node").And.Contain("same node");
        secondTurnStarted.Should().BeTrue("the running-turn guard is per node: the documented limit");
        items.OfType<AgentToolCallFinished>().Should().ContainSingle().Which.Succeeded.Should().BeTrue(
            "the answer that reached the turn's node was taken");
        a.Notes.Notes.Should().ContainSingle();
        b.Notes.Notes.Should().BeEmpty();
        (await b.Get<IAgentSessionStore>().FindAsync(session, ct)).Should().NotBeNull();
    }

    private sealed record AppErrorSnapshot(string Code, string Message);
}
