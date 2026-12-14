using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Text.Json.Nodes;
using AGUI.Abstractions;
using AwesomeAssertions;
using Elarion.Abstractions.Agents;
using Elarion.Agents;
using Elarion.Agents.Copilot;
using Elarion.Tests.Agents.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Agents;

/// <summary>
/// Spec 0058 against the real agent runtime and the fake model endpoint (ADR-0207). The runtime is not in the test
/// output by default (its download is large): build with <c>-p:ElarionAgentsRuntimeTests=true</c>, or set
/// <c>COPILOT_CLI_PATH</c> to a runtime, to run these tests; without one they are skipped.
/// </summary>
public sealed class CopilotAgentRuntimeTests {
    private static readonly ClaimsPrincipal Ed = AgentTestHost.User("ed", "editor");
    private static readonly ClaimsPrincipal Rita = AgentTestHost.User("rita", "reader");

    private static string RuntimeOrSkip() {
        if (Environment.GetEnvironmentVariable("COPILOT_CLI_PATH") is { Length: > 0 } configured && File.Exists(configured))
            return configured;
        var bundled = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native",
            OperatingSystem.IsWindows() ? "copilot-runtime.exe" : "copilot-runtime");
        if (File.Exists(bundled))
            return bundled;
        Assert.Skip("The agent runtime is not in the test output: build with -p:ElarionAgentsRuntimeTests=true or set COPILOT_CLI_PATH.");
        return null!;
    }

    private sealed class Rig : IAsyncDisposable {
        private readonly string _root;

        private Rig(FakeAgentServices fakes, AgentTestHost host, string root) {
            Fakes = fakes;
            Host = host;
            _root = root;
        }

        public FakeAgentServices Fakes { get; }

        public AgentTestHost Host { get; }

        public CopilotAgentRuntime Runtime => (CopilotAgentRuntime)Host.Get<IAgentRuntime>();

        public static async Task<Rig> StartAsync(Action<AgentsBuilder, FakeAgentServices>? configure = null,
            string? sessions = null, FakeAgentServices? fakes = null) {
            var runtime = RuntimeOrSkip();
            fakes ??= await FakeAgentServices.StartAsync();
            var root = Path.Combine(Path.GetTempPath(), "elarion-agent-runtime-" + Guid.CreateVersion7().ToString("N"));
            var options = new CopilotAgentOptions {
                RuntimePath = runtime,
                BaseDirectory = Path.Combine(root, "runtime"),
                HealthCheckInterval = TimeSpan.FromSeconds(1),
                // Nothing leaves the machine: every request but the loopback fakes goes to a port that refuses.
                Environment = {
                    ["HTTPS_PROXY"] = "http://127.0.0.1:9", ["HTTP_PROXY"] = "http://127.0.0.1:9",
                    ["NO_PROXY"] = "127.0.0.1,localhost"
                }
            };
            var services = fakes;
            var host = AgentTestHost.Create(agents => {
                    agents.Options.ModelEndpoint.ApiKey = "test-key-0123456789";
                    configure?.Invoke(agents, services);
                },
                services: collection => collection.AddElarionCopilotAgentRuntime(options, root),
                directory: sessions, endpoint: fakes.BaseUrl);
            return new Rig(fakes, host, root);
        }

        public async ValueTask DisposeAsync() {
            await Host.DisposeAsync();
            await Fakes.DisposeAsync();
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }
    }

    private static AGUIResume Approve(AGUIInterrupt interrupt) => AgentTestHost.Approve(interrupt);

    private static string SystemText(JsonObject body) {
        return body["system"] switch {
            JsonValue value => value.GetValue<string>(),
            JsonArray blocks => string.Concat(blocks.Select(static block => block?["text"]?.GetValue<string>())),
            _ => ""
        };
    }

    [Fact]
    public async Task A_query_runs_as_the_turns_user_and_the_prompt_is_the_applications_alone() {
        await using var rig = await Rig.StartAsync();
        var session = await rig.Host.OpenAsync(Ed);

        var run = await rig.Host.RunAsync(Ed, session, "call notes_list {}");

        run.Text.Should().Contain("The tool answered").And.Contain("\"notes\"");
        run.Events.OfType<TextMessageContentEvent>().Should().NotBeEmpty();
        run.Finished!.Usage.Should().NotBeNullOrEmpty();
        run.Results.Should().ContainSingle().Which.Content.ToString().Should().Contain("\"notes\"");
        rig.Host.Notes.Calls.Should().ContainSingle().Which.User.Should().Be("ed");
        var request = rig.Fakes.Model.Requests.First(static r => r.Path == "/v1/messages");
        SystemText(request.Body!).Should().Be(AgentPrompt.Compose(AgentPrompt.DefaultBaseText, "Help with notes."));
        request.Model.Should().Be("auto");
        request.ToolNames.Should().BeEquivalentTo("notes_archive", "notes_create", "notes_import", "notes_list", "ask_user");
        request.Header("x-api-key").Should().NotContain("test-key", "the log redacts it, and the key was sent");
    }

    [Fact]
    public async Task Two_users_share_one_runtime_and_each_call_runs_as_its_own_user() {
        await using var rig = await Rig.StartAsync((agents, _) => agents.ModelEndpoint(endpoint =>
            endpoint.SessionHeaders = context => new Dictionary<string, string> { ["x-user"] = context.User.FindFirst("sub")!.Value }));
        var edSession = await rig.Host.OpenAsync(Ed);
        var ritaSession = await rig.Host.OpenAsync(Rita);

        var turns = await Task.WhenAll(
            rig.Host.RunToEndAsync(Ed, edSession, """call notes_create {"title":"from ed"}""", Approve),
            rig.Host.RunToEndAsync(Rita, ritaSession, """call notes_create {"title":"from rita"}""", Approve));

        turns[0][^1].Text.Should().Contain("\"author\":\"ed\"", "ed's call ran as ed");
        turns[1][^1].Text.Should().Contain("forbidden", "rita may not create a note");
        rig.Host.Notes.Notes.Should().ContainSingle().Which.Author.Should().Be("ed");
        rig.Runtime.Generation.Should().Be(1);
        var messages = rig.Fakes.Model.Requests.Where(static r => r.Path == "/v1/messages").ToList();
        messages.Select(static r => r.Header("x-user")).Distinct().Should().BeEquivalentTo("ed", "rita");
    }

    [Fact]
    public async Task A_refused_payload_reaches_the_model_as_an_error_with_its_field_errors() {
        await using var rig = await Rig.StartAsync();
        var session = await rig.Host.OpenAsync(Ed);

        var runs = await rig.Host.RunToEndAsync(Ed, session, """call notes_create {"title":"no"}""", Approve);

        runs[^1].Text.Should().Contain("fieldErrors").And.Contain("3 to 40");
        runs[^1].Results.Single().Content.ToString().Should().Contain("fieldErrors", "the result is what the model got");
        rig.Host.Notes.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_waits_for_its_approval_and_a_declined_one_runs_nothing() {
        await using var rig = await Rig.StartAsync();
        var session = await rig.Host.OpenAsync(Ed);

        var declined = await rig.Host.RunToEndAsync(Ed, session, """call notes_create {"title":"declined"}""",
            interrupt => AgentTestHost.Approve(interrupt, false, "not now"));
        var asked = await rig.Host.RunAsync(Ed, session, """call notes_create {"title":"approved"}""");
        rig.Host.Notes.Notes.Should().BeEmpty("nothing runs before the approval");
        var approved = await rig.Host.ResumeAsync(Ed, session, Approve(asked.Interrupts.Single()));

        declined[^1].Text.Should().Contain("approval.declined").And.Contain("not now");
        approved.Text.Should().Contain("approved");
        rig.Host.Notes.Notes.Select(static n => n.Title).Should().Equal("approved");
        rig.Host.Notes.Calls.Single().IdempotencyKey.Should().Be(AgentCall.KeyFor(session, asked.Interrupts[0].ToolCallId!),
            "the call's key, from the runtime's tool call id, is the idempotency key");
    }

    [Fact]
    public async Task Two_calls_in_one_message_end_one_run_with_both_approvals_and_the_endpoints_long_ids_intact() {
        await using var rig = await Rig.StartAsync();
        rig.Fakes.Model.LongToolUseIds = true;
        var session = await rig.Host.OpenAsync(Ed);

        var asked = await rig.Host.RunAsync(Ed, session,
            """both notes_create {"title":"First"} && notes_create {"title":"Second"}""");

        // The runtime's assistant message lists both calls: the run ends once both wait, not on a timing window.
        var ids = asked.Interrupts.Select(static i => i.ToolCallId!).ToList();
        ids.Should().HaveCount(2).And.OnlyContain(static id => id.Length > 400, "the id reaches the user unshortened");
        var resumed = await rig.Host.ResumeAsync(Ed, session, [.. asked.Interrupts.Select(Approve)]);

        resumed.Results.Should().HaveCount(2);
        rig.Host.Notes.Notes.Select(static n => n.Title).Should().BeEquivalentTo(["First", "Second"]);
        rig.Host.Notes.Calls.Select(static c => c.IdempotencyKey).Should()
            .BeEquivalentTo(ids.Select(id => AgentCall.KeyFor(session, id)), "each call's key is bounded and its own");
        resumed.Text.Should().Contain("\"title\":\"First\"").And.Contain("\"title\":\"Second\"",
            "the model got both results back");
        rig.Host.Notes.Notes.Select(static n => n.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task An_expired_approval_cancels_the_turn_without_model_output_and_the_next_turn_works() {
        await using var rig = await Rig.StartAsync();
        var session = await rig.Host.OpenAsync(Ed);
        var ct = TestContext.Current.CancellationToken;

        var asked = await rig.Host.RunAsync(Ed, session, """call notes_create {"title":"late"}""");
        asked.Interrupts.Should().ContainSingle();
        var requests = rig.Fakes.Model.Requests.Count(static r => r.Path == "/v1/messages");

        rig.Host.Time.Advance(TimeSpan.FromMinutes(10));
        await rig.Host.Get<AgentRuns>().WhenClosedAsync(session).WaitAsync(TimeSpan.FromSeconds(30), ct);

        rig.Fakes.Model.Requests.Count(static r => r.Path == "/v1/messages").Should().Be(requests,
            "a cancelled turn asks the model nothing more");
        var next = await rig.Host.RunAsync(Ed, session, "history?");
        next.Error.Should().BeNull();
        next.Text.Should().StartWith("I was sent");
        rig.Host.Notes.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_lost_runtime_closes_the_parked_turn_and_the_next_turn_resumes_on_a_new_runtime() {
        await using var rig = await Rig.StartAsync();
        var session = await rig.Host.OpenAsync(Ed);
        var ct = TestContext.Current.CancellationToken;
        await rig.Host.RunAsync(Ed, session, "call notes_list {}");

        var asked = await rig.Host.RunAsync(Ed, session, """call notes_create {"title":"crash"}""");
        asked.Interrupts.Should().ContainSingle();
        foreach (var child in RuntimeChildren())
            Process.GetProcessById(child).Kill(entireProcessTree: true);
        await rig.Host.Get<AgentRuns>().WhenClosedAsync(session).WaitAsync(TimeSpan.FromSeconds(30), ct);

        await using (var scope = rig.Host.As(Ed)) {
            var thread = (await scope.ServiceProvider.GetRequiredService<AgentSessions>().ReadAsync(session, ct)).Value!;
            thread.Interrupts.Should().BeEmpty();
            thread.Messages[^1].GetProperty("error").GetString().Should().Be(CopilotAgentRuntime.RuntimeLost);
        }

        var resumed = await rig.Host.RunAsync(Ed, session, "history?");
        resumed.Text.Should().MatchRegex(@"I was sent ([3-9]|\d\d+) messages");
        rig.Runtime.Generation.Should().Be(2);
        rig.Host.Notes.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task Ask_user_becomes_an_input_required_interrupt_and_its_answer_reaches_the_model() {
        await using var rig = await Rig.StartAsync();
        var session = await rig.Host.OpenAsync(Ed);

        var asked = await rig.Host.RunAsync(Ed, session,
            """call ask_user {"question":"Which color?","choices":["red","blue"],"allow_freeform":false}""");

        var interrupt = asked.Interrupts.Should().ContainSingle().Subject;
        interrupt.Reason.Should().Be("input_required");
        interrupt.Message.Should().Be("Which color?");
        // The choices are the answer's enum when the model forbids free text, its examples otherwise.
        var answer = interrupt.ResponseSchema!.Value.GetProperty("properties").GetProperty("answer");
        (answer.TryGetProperty("enum", out var choices) ? choices : answer.GetProperty("examples"))
            .EnumerateArray().Select(static c => c.GetString()).Should().Equal("red", "blue");

        var answered = await rig.Host.ResumeAsync(Ed, session, AgentTestHost.Answer(interrupt, """{"answer":"red"}"""));

        answered.Error.Should().BeNull();
        answered.Text.Should().Contain("red");
    }

    [Fact]
    public async Task An_agent_without_questions_is_not_offered_ask_user() {
        await using var rig = await Rig.StartAsync((agents, _) =>
            agents.Agent("quiet", agent => agent.Instructions("Work.").Module("Notes").WithoutQuestions()));
        var session = await rig.Host.OpenAsync(Ed, "quiet");

        await rig.Host.RunAsync(Ed, session, "hello");

        rig.Fakes.Model.Requests.Last(static r => r.Path == "/v1/messages").ToolNames.Should().NotContain("ask_user");
    }

    [Fact]
    public async Task A_fresh_runtime_resumes_a_session_from_the_store_alone() {
        var sessions = Path.Combine(Path.GetTempPath(), "elarion-agent-sessions-" + Guid.CreateVersion7().ToString("N"));
        try {
            string session;
            await using (var first = await Rig.StartAsync(sessions: sessions)) {
                session = await first.Host.OpenAsync(Ed);
                await first.Host.RunAsync(Ed, session, "call notes_list {}");
            }

            // The test host keeps the store under the directory it is given (AgentsOptions.SessionDirectory).
            File.Exists(Path.Combine(sessions, "agent-sessions", session, "files", "session-state", "events.jsonl"))
                .Should().BeTrue("the runtime wrote the session's event log to the store");

            await using var second = await Rig.StartAsync(sessions: sessions);
            var run = await second.Host.RunAsync(Ed, session, "history?");

            run.Text.Should().MatchRegex(@"I was sent ([3-9]|\d\d+) messages");
        }
        finally {
            if (Directory.Exists(sessions))
                Directory.Delete(sessions, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_remote_mcp_servers_tools_are_offered_as_the_agent_chooses_and_ask_before_they_run(bool discovery) {
        await using var rig = await Rig.StartAsync((agents, fakes) => agents
            .McpServer("remote", server => {
                server.Url = fakes.McpUrl;
                server.Headers["x-app"] = "notes";
                server.SessionHeaders = context => new Dictionary<string, string> { ["x-user"] = context.User.FindFirst("sub")!.Value };
            })
            .Agent("researcher", agent => agent.Instructions("Research.").Operations("notes.list").McpTools("remote", "web_search")
                .AccessMode(AgentAccessMode.ReadWrite, AgentAccessMode.ReadWrite)));
        rig.Fakes.Mcp.Discovery = discovery;
        var session = await rig.Host.OpenAsync(Ed, "researcher");

        var runs = await rig.Host.RunToEndAsync(Ed, session, """call remote-web_search {"query":"elarion"}""", Approve);

        runs[0].Interrupts.Should().ContainSingle().Which.Reason.Should().Be("tool_call");
        runs[^1].Results.Should().ContainSingle().Which.Content.ToString().Should().Contain("results for elarion",
            "a remote tool's result is what the server answered");
        runs[^1].Text.Should().Contain("results for elarion");
        rig.Fakes.Model.Requests.First(static r => r.Path == "/v1/messages").ToolNames
            .Should().BeEquivalentTo("notes_list", "remote-web_search", "ask_user");
        var call = rig.Fakes.Mcp.Requests.Where(static r => r.RpcMethod == "tools/call").Should().ContainSingle().Subject;
        call.Headers.Should().Contain("x-app", "notes").And.Contain("x-user", "ed");
        var opened = rig.Fakes.Mcp.Requests.Select(static r => r.RpcMethod).ToList();
        if (discovery) {
            opened.Should().Contain("server/discover").And.NotContain("notifications/initialized");
            call.Headers.Should().Contain("mcp-protocol-version", FakeMcpServer.DiscoveryRevision)
                .And.Contain("mcp-method", "tools/call");
        }
        else
            opened.Should().Contain("initialize");
    }

    [Fact]
    public async Task A_read_only_session_offers_only_queries_and_runs_a_remote_tool_only_with_its_read_only_hint() {
        await using var rig = await Rig.StartAsync((agents, fakes) => agents
            .McpServer("remote", server => server.Url = fakes.McpUrl)
            .Agent("reader", agent => agent.Instructions("Read.").Module("Notes").McpTools("remote", "*")));
        var session = await rig.Host.OpenAsync(Ed, "reader");

        var hinted = await rig.Host.RunToEndAsync(Ed, session, """call remote-fetch_page {"url":"https://example.invalid/"}""", Approve);
        var unhinted = await rig.Host.RunAsync(Ed, session, """call remote-web_search {"query":"elarion"}""");

        rig.Fakes.Model.Requests.First(static r => r.Path == "/v1/messages").ToolNames
            .Should().BeEquivalentTo("notes_list", "remote-fetch_page", "remote-web_search", "ask_user");
        hinted[0].Interrupts.Should().ContainSingle("the runtime reported fetch_page's readOnlyHint; it still asks");
        hinted[^1].Results.Should().ContainSingle().Which.Content.ToString().Should().Contain("results for");
        unhinted.Interrupts.Should().BeEmpty();
        unhinted.Text.Should().Contain("has not given this agent write access");
        rig.Fakes.Mcp.Requests.Count(static r => r.RpcMethod == "tools/call").Should().Be(1);
    }

    [Fact]
    public async Task Only_an_agent_that_names_a_skill_folder_is_offered_the_skill_tool() {
        var skills = Path.Combine(Path.GetTempPath(), "elarion-agent-skills-" + Guid.CreateVersion7().ToString("N"));
        Directory.CreateDirectory(Path.Combine(skills, "note-etiquette"));
        await File.WriteAllTextAsync(Path.Combine(skills, "note-etiquette", "SKILL.md"), """
            ---
            name: note-etiquette
            description: How to title a note.
            ---
            Titles start with a verb.
            """, TestContext.Current.CancellationToken);
        try {
            await using var rig = await Rig.StartAsync((agents, _) =>
                agents.Agent("writer", agent => agent.Instructions("Write.").Module("Notes").Skill(skills)));
            var plain = await rig.Host.OpenAsync(Ed);
            var skilled = await rig.Host.OpenAsync(Ed, "writer");

            await rig.Host.RunAsync(Ed, plain, "hello");
            var plainTools = rig.Fakes.Model.Requests.Last(static r => r.Path == "/v1/messages").ToolNames;
            await rig.Host.RunAsync(Ed, skilled, "hello");
            var skilledRequest = rig.Fakes.Model.Requests.Last(static r => r.Path == "/v1/messages");

            plainTools.Should().NotContain("skill");
            skilledRequest.ToolNames.Should().Contain("skill");
            skilledRequest.Body!.ToJsonString().Should().Contain("note-etiquette");
        }
        finally {
            Directory.Delete(skills, true);
        }
    }

    // The runtime processes this test process started, by process id.
    private static IReadOnlyList<int> RuntimeChildren() {
        using var ps = Process.Start(new ProcessStartInfo("ps", "-ax -o pid=,ppid=,comm=") {
            RedirectStandardOutput = true, UseShellExecute = false
        })!;
        var output = ps.StandardOutput.ReadToEnd();
        ps.WaitForExit();
        return [
            .. output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => line.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries))
                .Where(static parts => parts.Length == 3 && int.Parse(parts[1]) == Environment.ProcessId &&
                                       parts[2].Contains("copilot", StringComparison.Ordinal))
                .Select(static parts => int.Parse(parts[0]))
        ];
    }
}
