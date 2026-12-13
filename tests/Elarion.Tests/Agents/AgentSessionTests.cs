using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Agents;
using Elarion.Tests.Agents.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Agents;

/// <summary>
/// Spec 0058, "Approve what the agent does" and "Own and continue sessions": turns through <see cref="AgentSessions"/>
/// with a scripted runtime.
/// </summary>
public sealed class AgentSessionTests {
    private static readonly ClaimsPrincipal Ed = AgentTestHost.User("ed", "editor");
    private static readonly ClaimsPrincipal Rita = AgentTestHost.User("rita", "editor");

    private static Task<string> OpenAsync(AgentTestHost host, ClaimsPrincipal user) => host.OpenAsync(user);

    private static Task<List<AgentTurnItem>> RunAsync(AgentTestHost host, ClaimsPrincipal user, string sessionId,
        string message, Func<AgentApprovalRequested, Task>? onApproval = null) =>
        host.RunAsync(user, sessionId, message, onApproval);

    private static Task AnswerAsync(AgentTestHost host, ClaimsPrincipal user, string sessionId, string toolCallId,
        bool approve, string? reason = null) =>
        host.AnswerAsync(user, sessionId, toolCallId, approve, reason);

    private static string EndText(List<AgentTurnItem> items) {
        return items.OfType<AgentTurnEnded>().Should().ContainSingle().Subject.Text;
    }

    [Fact]
    public async Task A_query_runs_without_asking() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var items = await RunAsync(host, Ed, session, "call notes_list {}");

        items.OfType<AgentApprovalRequested>().Should().BeEmpty();
        items.OfType<AgentToolCallFinished>().Should().ContainSingle().Which.Succeeded.Should().BeTrue();
        items.Last().Should().BeOfType<AgentTurnEnded>();
    }

    [Fact]
    public async Task A_command_runs_only_after_the_user_approves() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var items = await RunAsync(host, Ed, session, """call notes_create {"title":"Groceries"}""", approval => {
            host.Notes.Notes.Should().BeEmpty("nothing runs before the approval");
            return AnswerAsync(host, Ed, session, approval.ToolCallId, true);
        });

        items.Select(static i => i.GetType().Name).Should().Equal(nameof(AgentToolCallStarted),
            nameof(AgentApprovalRequested), nameof(AgentToolCallFinished), nameof(AgentTextDelta), nameof(AgentTurnEnded));
        host.Notes.Notes.Should().ContainSingle().Which.Author.Should().Be("ed");
    }

    [Fact]
    public async Task A_declined_command_tells_the_model_and_runs_nothing() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var items = await RunAsync(host, Ed, session, """call notes_create {"title":"Groceries"}""",
            approval => AnswerAsync(host, Ed, session, approval.ToolCallId, false, "not now"));

        EndText(items).Should().Contain("approval.declined").And.Contain("not now");
        items.OfType<AgentToolCallFinished>().Single().ErrorCode.Should().Be("approval.declined");
        host.Notes.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unanswered_approval_times_out_as_nobody_available() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var items = await RunAsync(host, Ed, session, """call notes_create {"title":"Groceries"}""", approval => {
            approval.ExpiresAt.Should().Be(host.Time.GetUtcNow() + TimeSpan.FromMinutes(10));
            host.Time.Advance(TimeSpan.FromMinutes(10));
            return Task.CompletedTask;
        });

        EndText(items).Should().Contain("approval.unavailable");
        host.Notes.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task An_aborted_turn_drops_its_pending_approval_and_runs_nothing() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        await using (var scope = host.As(Ed)) {
            var started = await scope.ServiceProvider.GetRequiredService<AgentSessions>()
                .RunTurnAsync(session, """call notes_create {"title":"Groceries"}""", TestContext.Current.CancellationToken);
            await foreach (var item in started.Value!)
                if (item is AgentApprovalRequested)
                    break;
        }

        host.Services.GetRequiredService<AgentApprovalBroker>().IsPending(session, "call-1").Should().BeFalse();
        await using (var scope = host.As(Ed)) {
            var late = await scope.ServiceProvider.GetRequiredService<AgentSessions>()
                .AnswerApprovalAsync(session, "call-1", true, null, TestContext.Current.CancellationToken);
            late.Error!.Code.Should().Be(AgentSessions.ApprovalNotFound);
        }

        host.Notes.Notes.Should().BeEmpty();
        (await RunAsync(host, Ed, session, "call notes_list {}")).Last().Should().BeOfType<AgentTurnEnded>(
            "the next turn may start once the aborted one let go");
    }

    [Fact]
    public async Task A_previewable_command_previews_first_and_commits_with_the_fingerprint() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        await RunAsync(host, Ed, session, """call notes_import {"count":3}""", approval => {
            approval.Preview!.Value.GetProperty("count").GetInt32().Should().Be(3);
            host.Notes.Imports.Should().ContainSingle().Which.Preview.Should().BeTrue();
            return AnswerAsync(host, Ed, session, approval.ToolCallId, true);
        });

        host.Notes.Imports.Select(static i => (i.Preview, i.PreviewFingerprint)).Should()
            .Equal((true, (string?)null), (false, ImportNotesHandler.Fingerprint));
    }

    [Fact]
    public async Task A_decision_goes_to_the_user_and_not_to_the_model() {
        await using var host = AgentTestHost.Create(agents => agents.Options.ApprovalTimeout = TimeSpan.FromMinutes(1));
        var session = await OpenAsync(host, Ed);

        var items = await RunAsync(host, Ed, session, """call notes_archive {"id":1}""",
            approval => AnswerAsync(host, Ed, session, approval.ToolCallId, true));

        items.OfType<AgentDecisionRequired>().Should().ContainSingle().Which.Code.Should().Be("notes.archive_shared");
        EndText(items).Should().Contain("decision.required").And.NotContain("keep for the others");
    }

    [Fact]
    public async Task A_runtime_failure_ends_the_turn_with_one_failed_item() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var items = await RunAsync(host, Ed, session, "throw");

        items.Should().ContainSingle().Which.Should().BeOfType<AgentTurnFailed>();
    }

    [Fact]
    public async Task A_turn_carries_the_prompt_model_and_session_headers() {
        await using var host = AgentTestHost.Create(agents => agents
            .ModelEndpoint(endpoint => {
                endpoint.Headers["x-app"] = "notes";
                endpoint.SessionHeaders = context => new Dictionary<string, string> {
                    ["x-user"] = context.User.FindFirst("sub")!.Value, ["x-session"] = context.SessionId
                };
            }));
        var session = await OpenAsync(host, Ed);

        await RunAsync(host, Ed, session, "call notes_list {}");

        var turn = host.Runtime.Turns.Should().ContainSingle().Subject;
        turn.SystemPrompt.Should().StartWith(AgentPrompt.DefaultBaseText).And.EndWith("Help with notes.");
        turn.Model.Should().Be(new AgentModel { Name = "auto", Limits = new AgentModelLimits { ContextTokens = 150_000, MaxOutputTokens = 4096 } });
        turn.Endpoint.Headers.Should().Contain("x-app", "notes").And.Contain("x-user", "ed").And.Contain("x-session", session);
        turn.Skills.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_user_cannot_see_continue_answer_or_delete_a_session() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);
        var ct = TestContext.Current.CancellationToken;

        await using var scope = host.As(Rita);
        var sessions = scope.ServiceProvider.GetRequiredService<AgentSessions>();
        (await sessions.GetAsync(session, ct)).Error!.Code.Should().Be(AgentSessions.SessionNotFound);
        (await sessions.RunTurnAsync(session, "call notes_list {}", ct)).Error!.Code.Should().Be(AgentSessions.SessionNotFound);
        (await sessions.AnswerApprovalAsync(session, "call-1", true, null, ct)).Error!.Code.Should().Be(AgentSessions.SessionNotFound);
        (await sessions.DeleteAsync(session, ct)).Error!.Code.Should().Be(AgentSessions.SessionNotFound);
        (await sessions.ListAsync(ct)).Value.Should().BeEmpty();
        host.Runtime.Turns.Should().BeEmpty();

        await using var own = host.As(Ed);
        (await own.ServiceProvider.GetRequiredService<AgentSessions>().ListAsync(ct)).Value
            .Should().ContainSingle().Which.Id.Should().Be(session);
    }

    [Fact]
    public async Task Deleting_a_session_forgets_it_in_the_runtime_and_removes_it_from_the_store() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);
        var ct = TestContext.Current.CancellationToken;

        await using var scope = host.As(Ed);
        var sessions = scope.ServiceProvider.GetRequiredService<AgentSessions>();
        (await sessions.DeleteAsync(session, ct)).IsSuccess.Should().BeTrue();

        host.Runtime.Forgotten.Should().Equal(session);
        (await sessions.GetAsync(session, ct)).Error!.Code.Should().Be(AgentSessions.SessionNotFound);
    }

    [Fact]
    public async Task A_second_turn_while_one_runs_is_refused_and_leaving_a_turn_aborts_it() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);
        var ct = TestContext.Current.CancellationToken;

        await using var scope = host.As(Ed);
        var sessions = scope.ServiceProvider.GetRequiredService<AgentSessions>();
        var first = await sessions.RunTurnAsync(session, "wait", ct);
        var unread = await sessions.RunTurnAsync(session, "call notes_list {}", ct);
        unread.IsSuccess.Should().BeTrue("a turn nobody has started reading holds the session for nobody");

        using var gone = new CancellationTokenSource();
        await using var reader = first.Value!.WithCancellation(gone.Token).GetAsyncEnumerator();
        var firstItem = reader.MoveNextAsync();
        await WaitUntilAsync(() => host.Runtime.Turns.Count == 1);
        (await sessions.RunTurnAsync(session, "call notes_list {}", ct)).Error!.Code.Should().Be(AgentSessions.TurnRunning);
        var racing = new List<AgentTurnItem>();
        await foreach (var item in unread.Value!.WithCancellation(ct))
            racing.Add(item);
        racing.Should().ContainSingle().Which.Should().BeOfType<AgentTurnFailed>()
            .Which.Code.Should().Be(AgentSessions.TurnRunning);

        // The consumer goes away (a closed SSE request cancels its token): the turn is aborted and the session is free.
        await gone.CancelAsync();
        await FluentActions.Awaiting(async () => await firstItem).Should().ThrowAsync<OperationCanceledException>();
        (await RunAsync(host, Ed, session, "call notes_list {}")).Last().Should().BeOfType<AgentTurnEnded>();
    }

    private static async Task WaitUntilAsync(Func<bool> condition) {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        condition().Should().BeTrue();
    }

    [Fact]
    public async Task An_unknown_agent_is_not_found() {
        await using var host = AgentTestHost.Create();
        await using var scope = host.As(Ed);
        var created = await scope.ServiceProvider.GetRequiredService<AgentSessions>()
            .CreateAsync("nobody", null, TestContext.Current.CancellationToken);
        created.Error!.Code.Should().Be(AgentSessions.AgentNotFound);
    }

    [Fact]
    public async Task Two_calls_open_at_once_each_wait_for_their_own_approval() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);
        var asked = new List<AgentApprovalRequested>();

        var items = await RunAsync(host, Ed, session,
            """both notes_create {"title":"First"} && notes_create {"title":"Second"}""", async approval => {
                asked.Add(approval);
                // Both ask before either is answered: the second would never ask if the first blocked it.
                if (asked.Count < 2)
                    return;
                await AnswerAsync(host, Ed, session, asked[1].ToolCallId, true);
                await AnswerAsync(host, Ed, session, asked[0].ToolCallId, false, "one is enough");
            }).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        asked.Select(static a => a.ToolCallId).Should().BeEquivalentTo(["call-1a", "call-1b"]);
        host.Notes.Notes.Select(static n => n.Title).Should().Equal("Second");
        items.OfType<AgentToolCallFinished>().Select(static f => (f.ToolCallId, f.Succeeded)).Should()
            .BeEquivalentTo([("call-1a", false), ("call-1b", true)]);
        items.Count(static i => i.EndsTurn).Should().Be(1);
        items.Last().Should().BeOfType<AgentTurnEnded>();
    }

    [Fact]
    public void The_model_list_reads_the_limits_an_endpoint_publishes() {
        using var document = JsonDocument.Parse("""
            {"data":[
              {"id":"a","display_name":"A","context_length":200000,"max_tokens":8192,"supports_tools":true},
              {"id":"b","max_input_tokens":100000,"max_output_tokens":4096},
              {"id":"c","supports_tools":false},
              {"id":"d","context_length":64000,"max_output_tokens":16000,"max_tokens":1}]}
            """);
        AgentModelCatalog.Parse(document.RootElement).Should().BeEquivalentTo([
            new AgentModelInfo {
                Name = "a", DisplayName = "A", Limits = new AgentModelLimits { ContextTokens = 200000, MaxOutputTokens = 8192 },
                SupportsTools = true
            },
            new AgentModelInfo { Name = "b", Limits = new AgentModelLimits { ContextTokens = 100000, MaxOutputTokens = 4096 } },
            new AgentModelInfo { Name = "c", SupportsTools = false },
            new AgentModelInfo { Name = "d", Limits = new AgentModelLimits { ContextTokens = 64000, MaxOutputTokens = 16000 } }
        ]);
    }

    [Fact]
    public async Task A_model_that_cannot_call_tools_is_not_offered_and_a_session_on_it_is_refused() {
        await using var fakes = await FakeAgentServices.StartAsync();
        await using var host = AgentTestHost.Create(agents => agents
                .Agent("writer", agent => agent.Instructions("Write.").Module("Notes").Model("text-only")),
            endpoint: fakes.BaseUrl);
        var ct = TestContext.Current.CancellationToken;

        var offered = await host.Get<AgentModelCatalog>().ListAsync(ct);
        offered.Select(static m => m.Name).Should().Contain(["auto", "fast"]).And.NotContain("text-only");
        offered.Single(static m => m.Name == "auto").Limits.Should()
            .Be(new AgentModelLimits { ContextTokens = 150000, MaxOutputTokens = 4096 }, "the configured limits win");
        offered.Single(static m => m.Name == "fast").SupportsTools.Should().BeNull("absent means offered");

        await using var scope = host.As(Ed);
        var sessions = scope.ServiceProvider.GetRequiredService<AgentSessions>();
        var refused = await sessions.CreateAsync("writer", null, ct);
        refused.Error!.Code.Should().Be(AgentSessions.ModelWithoutTools);
        refused.Error.Message.Should().Contain("text-only");
        (await sessions.CreateAsync("assistant", null, ct)).IsSuccess.Should().BeTrue();
    }
}
