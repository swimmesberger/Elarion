using System.Security.Claims;
using AGUI.Abstractions;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Agents;
using Elarion.Agents;
using Elarion.Agents.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Agents;

/// <summary>
/// Spec 0058, "Choose how much an agent may do" (ADR-0212): a session's access mode, its ceiling and its default, and
/// its enforcement when a call runs, with a scripted runtime.
/// </summary>
public sealed class AgentAccessModeTests {
    private static readonly ClaimsPrincipal Ed = AgentTestHost.User("ed", "editor");
    private static readonly ClaimsPrincipal Rita = AgentTestHost.User("rita", "editor");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Agents beside the test host's read/write "assistant": one configured with nothing, one that allows read/write and
    // starts read-only, and one with a remote MCP server that lists one tool as safe to read with.
    private static AgentTestHost Host() {
        return AgentTestHost.Create(agents => agents
            .McpServer("remote", server => server.Url = new Uri("http://127.0.0.1:9/mcp"))
            .Agent("reader", agent => agent.Instructions("Read.").Module("Notes"))
            .Agent("careful", agent => agent.Instructions("Ask.").Module("Notes").AccessMode(AgentAccessMode.ReadWrite))
            .Agent("researcher", agent => agent.Instructions("Research.").McpTools("remote", "*")
                .ReadOnlyMcpTools("remote", "listed").AccessMode(AgentAccessMode.ReadWrite)));
    }

    private static async Task<Result<AgentSessionView>> SetAsync(AgentTestHost host, ClaimsPrincipal user, string session,
        AgentAccessMode mode) {
        await using var scope = host.As(user);
        return await new SetAgentSessionAccessModeHandler(scope.ServiceProvider.GetRequiredService<AgentSessions>())
            .HandleAsync(new SetAgentSessionAccessMode { SessionId = session, AccessMode = mode }, Ct);
    }

    private static async Task<AgentSession> FindAsync(AgentTestHost host, string session) {
        return (await host.Get<IAgentSessionStore>().FindAsync(session, Ct))!;
    }

    [Fact]
    public async Task A_new_session_starts_in_its_agents_mode_and_an_agent_that_says_nothing_is_read_only() {
        await using var host = Host();

        (await FindAsync(host, await host.OpenAsync(Ed, "reader"))).AccessMode.Should().Be(AgentAccessMode.ReadOnly);
        (await FindAsync(host, await host.OpenAsync(Ed, "careful"))).AccessMode.Should().Be(AgentAccessMode.ReadOnly,
            "allowing read/write does not start there");
        (await FindAsync(host, await host.OpenAsync(Ed))).AccessMode.Should().Be(AgentAccessMode.ReadWrite);
        await using var scope = host.As(Ed);
        var listed = await new ListAgentSessionsHandler(scope.ServiceProvider.GetRequiredService<AgentSessions>())
            .HandleAsync(new ListAgentSessions(), Ct);
        listed.Value!.Sessions.Select(static s => (s.Agent, s.AccessMode, s.MaxAccessMode)).Should().BeEquivalentTo([
            ("reader", AgentAccessMode.ReadOnly, AgentAccessMode.ReadOnly),
            ("careful", AgentAccessMode.ReadOnly, AgentAccessMode.ReadWrite),
            ("assistant", AgentAccessMode.ReadWrite, AgentAccessMode.ReadWrite)
        ]);
    }

    [Fact]
    public void An_agent_cannot_start_above_the_most_it_allows() {
        var defining = () => AgentTestHost.Create(agents =>
            agents.Agent("odd", agent => agent.Module("Notes").AccessMode(AgentAccessMode.ReadOnly, AgentAccessMode.ReadWrite)));

        defining.Should().Throw<ArgumentException>().WithMessage("*'odd'*above the most it allows*");
    }

    [Fact]
    public async Task In_read_only_a_command_is_refused_without_asking_and_a_query_runs() {
        await using var host = Host();
        var session = await host.OpenAsync(Ed, "careful");

        var query = await host.RunAsync(Ed, session, "call notes_list {}");
        var command = await host.RunAsync(Ed, session, """call notes_create {"title":"Groceries"}""");

        query.Results.Single().Content.ToString().Should().Contain("\"notes\"");
        command.Interrupts.Should().BeEmpty("nobody is asked about a call that cannot run");
        command.Text.Should().Contain(AgentSessions.NoWriteAccess).And.Contain("switch the session to read/write");
        host.Notes.Notes.Should().BeEmpty();
        host.Runtime.Turns.Last().Tools.Select(static t => t.Name).Should().Equal(["notes_list"],
            "a read-only turn is offered only queries");
    }

    [Fact]
    public async Task In_read_write_the_command_runs_after_its_approval() {
        await using var host = Host();
        var session = await host.OpenAsync(Ed, "careful");

        var set = await SetAsync(host, Ed, session, AgentAccessMode.ReadWrite);
        var runs = await host.RunToEndAsync(Ed, session, """call notes_create {"title":"Groceries"}""",
            static interrupt => AgentTestHost.Approve(interrupt));

        set.Value!.AccessMode.Should().Be(AgentAccessMode.ReadWrite);
        runs[0].Interrupts.Should().ContainSingle().Which.Reason.Should().Be("tool_call", "read/write still asks");
        host.Notes.Notes.Should().ContainSingle().Which.Title.Should().Be("Groceries");
        host.Runtime.Turns.Last().Tools.Select(static t => t.Name).Should().Contain("notes_create");
    }

    [Fact]
    public async Task A_command_a_read_only_turn_was_not_offered_runs_once_the_owner_switches_to_read_write() {
        await using var host = Host();
        var session = await host.OpenAsync(Ed, "careful");
        // The turn starts read-only, offered only queries; the owner switches while the model works.
        var asked = await host.RunAsync(Ed, session, "ask Go ahead?\ncall notes_create {\"title\":\"Groceries\"}");
        host.Runtime.Turns.Single().Tools.Select(static t => t.Name).Should().Equal(["notes_list"]);

        await SetAsync(host, Ed, session, AgentAccessMode.ReadWrite);
        var approval = (await host.ResumeAsync(Ed, session, AgentTestHost.Answer(asked.Interrupts.Single(), """{"answer":"yes"}""")))
            .Interrupts.Single();
        await host.ResumeAsync(Ed, session, AgentTestHost.Approve(approval));

        host.Notes.Notes.Should().ContainSingle("the mode is read when the call runs");
    }

    [Fact]
    public async Task A_session_cannot_be_raised_above_the_most_its_agent_allows() {
        await using var host = Host();
        var session = await host.OpenAsync(Ed, "reader");

        var raised = await SetAsync(host, Ed, session, AgentAccessMode.ReadWrite);

        raised.Error!.Code.Should().Be(AgentSessions.AccessModeNotAllowed);
        raised.Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await FindAsync(host, session)).AccessMode.Should().Be(AgentAccessMode.ReadOnly);
    }

    [Fact]
    public async Task A_session_set_to_read_write_is_read_only_once_its_agent_no_longer_allows_writing() {
        var directory = Directory.CreateTempSubdirectory("elarion-agents-").FullName;
        try {
            string session;
            await using (var before = AgentTestHost.Create(agents =>
                             agents.Agent("careful", agent => agent.Module("Notes").AccessMode(AgentAccessMode.ReadWrite)),
                             directory: directory)) {
                session = await before.OpenAsync(Ed, "careful");
                (await SetAsync(before, Ed, session, AgentAccessMode.ReadWrite)).IsSuccess.Should().BeTrue();
            }

            // A new deployment over the same store, whose definition of the agent no longer allows writing.
            await using var after = AgentTestHost.Create(agents => agents.Agent("careful", agent => agent.Module("Notes")),
                directory: directory);
            var command = await after.RunAsync(Ed, session, """call notes_create {"title":"Groceries"}""");
            await using var scope = after.As(Ed);
            var listed = await new ListAgentSessionsHandler(scope.ServiceProvider.GetRequiredService<AgentSessions>())
                .HandleAsync(new ListAgentSessions(), Ct);

            command.Interrupts.Should().BeEmpty();
            command.Text.Should().Contain(AgentSessions.NoWriteAccess);
            after.Notes.Notes.Should().BeEmpty();
            after.Runtime.Turns.Single().Tools.Select(static t => t.Name).Should().Equal(["notes_list"]);
            var view = listed.Value!.Sessions.Single(s => s.Id == session);
            (view.AccessMode, view.MaxAccessMode).Should().Be((AgentAccessMode.ReadOnly, AgentAccessMode.ReadOnly));
        }
        finally {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Another_user_cannot_change_a_sessions_mode() {
        await using var host = Host();
        var session = await host.OpenAsync(Ed, "careful");

        var changed = await SetAsync(host, Rita, session, AgentAccessMode.ReadWrite);

        changed.Error!.Code.Should().Be(AgentSessions.SessionNotFound);
        (await FindAsync(host, session)).AccessMode.Should().Be(AgentAccessMode.ReadOnly);
    }

    [Fact]
    public async Task Switching_to_read_only_while_an_approval_is_open_refuses_the_approved_call() {
        await using var host = Host();
        var session = await host.OpenAsync(Ed);
        var asked = await host.RunAsync(Ed, session, """call notes_create {"title":"Groceries"}""");

        await SetAsync(host, Ed, session, AgentAccessMode.ReadOnly);
        var resumed = await host.ResumeAsync(Ed, session, AgentTestHost.Approve(asked.Interrupts.Single()));

        resumed.Results.Single().Content.ToString().Should().Contain(AgentSessions.NoWriteAccess);
        host.Notes.Notes.Should().BeEmpty("the mode is read when the call runs, after the approval");
    }

    [Fact]
    public async Task Switching_to_read_only_while_a_decision_is_open_refuses_the_decided_call() {
        await using var host = Host();
        var session = await host.OpenAsync(Ed);
        var approval = (await host.RunAsync(Ed, session, """call notes_archive {"id":1}""")).Interrupts.Single();
        var decision = (await host.ResumeAsync(Ed, session, AgentTestHost.Approve(approval))).Interrupts.Single();

        await SetAsync(host, Ed, session, AgentAccessMode.ReadOnly);
        var resumed = await host.ResumeAsync(Ed, session, AgentTestHost.Answer(decision, """{"option":"archive"}"""));

        resumed.Text.Should().Contain(AgentSessions.NoWriteAccess);
        host.Notes.Archives.Should().OnlyContain(static a => a.Decisions == null || a.Decisions.Count == 0,
            "only the first attempt ran, the one that asked for the decision");
    }

    [Theory]
    [InlineData("mcp remote web_search", false, "refused web_search: NoWriteAccess")]
    [InlineData("mcp remote fetch_page readonly", true, "ran fetch_page")]
    [InlineData("mcp remote listed", true, "ran listed")]
    public async Task In_read_only_a_remote_tool_runs_only_with_its_read_only_hint_or_the_agents_listing(string step,
        bool asks, string outcome) {
        await using var host = Host();
        var session = await host.OpenAsync(Ed, "researcher");

        var runs = await host.RunToEndAsync(Ed, session, step, static interrupt => AgentTestHost.Approve(interrupt));

        runs[0].Interrupts.Should().HaveCount(asks ? 1 : 0);
        runs[^1].Text.Should().Be(outcome);
    }

    [Fact]
    public async Task In_read_write_a_remote_tool_without_the_hint_runs_after_its_approval() {
        await using var host = Host();
        var session = await host.OpenAsync(Ed, "researcher");
        await SetAsync(host, Ed, session, AgentAccessMode.ReadWrite);

        var runs = await host.RunToEndAsync(Ed, session, "mcp remote web_search",
            static interrupt => AgentTestHost.Approve(interrupt));

        runs[^1].Text.Should().Be("ran web_search");
    }
}
