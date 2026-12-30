using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using AGUI.Abstractions;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Previews;
using Elarion.Abstractions.Results;
using Elarion.Agents;
using Elarion.Tests.Agents.Fakes;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Agents;

/// <summary>
/// Spec 0058, "Approve what the agent does" and "Own and continue sessions": AG-UI runs through
/// <see cref="AgentSessions"/> with a scripted runtime.
/// </summary>
public sealed class AgentSessionTests {
    private static readonly ClaimsPrincipal Ed = AgentTestHost.User("ed", "editor");
    private static readonly ClaimsPrincipal Rita = AgentTestHost.User("rita", "editor");

    private static Task<string> OpenAsync(AgentTestHost host, ClaimsPrincipal user) => host.OpenAsync(user);

    private static AGUIResume Approve(AGUIInterrupt interrupt, bool approved = true, string? reason = null) =>
        AgentTestHost.Approve(interrupt, approved, reason);

    [Fact]
    public async Task A_query_runs_without_asking() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var run = await host.RunAsync(Ed, session, "call notes_list {}");

        run.Interrupts.Should().BeEmpty();
        run.Results.Should().ContainSingle().Which.ToolCallId.Should().Be("call-1");
        run.Finished!.Outcome.Should().BeNull();
        run.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_command_runs_only_after_the_user_approves() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var asked = await host.RunAsync(Ed, session, """call notes_create {"title":"Groceries"}""");

        var interrupt = asked.Interrupts.Should().ContainSingle().Subject;
        interrupt.Reason.Should().Be("tool_call");
        interrupt.ToolCallId.Should().Be("call-1");
        asked.Types.Should().Equal("RUN_STARTED", "TOOL_CALL_START", "TOOL_CALL_ARGS", "TOOL_CALL_END", "RUN_FINISHED");
        host.Notes.Notes.Should().BeEmpty("nothing runs before the approval");

        var resumed = await host.ResumeAsync(Ed, session, Approve(interrupt));

        host.Notes.Notes.Should().ContainSingle().Which.Author.Should().Be("ed");
        resumed.Results.Should().ContainSingle().Which.ToolCallId.Should().Be("call-1");
        resumed.Finished!.Outcome.Should().BeNull();
    }

    [Fact]
    public async Task A_declined_command_tells_the_model_and_runs_nothing() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var runs = await host.RunToEndAsync(Ed, session, """call notes_create {"title":"Groceries"}""",
            interrupt => Approve(interrupt, false, "not now"));

        runs[^1].Text.Should().Contain("approval.declined").And.Contain("not now");
        runs[^1].Results.Single().Content.ToString().Should().Contain("approval.declined");
        host.Notes.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_dismissed_approval_is_a_decline() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var runs = await host.RunToEndAsync(Ed, session, """call notes_create {"title":"Groceries"}""", AgentTestHost.Cancel);

        runs[^1].Text.Should().Contain("approval.declined").And.Contain("dismissed");
        host.Notes.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task An_expired_approval_cancels_the_turn_and_the_next_run_works() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);
        var ct = TestContext.Current.CancellationToken;

        var asked = await host.RunAsync(Ed, session, """call notes_create {"title":"Groceries"}""");
        var interrupt = asked.Interrupts.Should().ContainSingle().Subject;
        DateTimeOffset.Parse(interrupt.ExpiresAt!).Should().Be(host.Time.GetUtcNow() + TimeSpan.FromMinutes(10));

        host.Time.Advance(TimeSpan.FromMinutes(10));
        await host.Get<AgentRuns>().WhenClosedAsync(session).WaitAsync(TimeSpan.FromSeconds(10), ct);

        host.Notes.Notes.Should().BeEmpty();
        host.Runtime.Turns.Should().ContainSingle("the cancelled turn produced no further model output");
        (await host.ResumeAsync(Ed, session, Approve(interrupt))).Error!.Code.Should().Be(AgentRunErrors.NothingToResume);

        await using (var scope = host.As(Ed)) {
            var thread = (await scope.ServiceProvider.GetRequiredService<AgentSessions>().ReadAsync(session, ct)).Value!;
            thread.Interrupts.Should().BeEmpty();
            thread.Messages.Select(static m => m.GetProperty("role").GetString()).Should().Equal("user", "assistant", "tool");
            var notRun = thread.Messages[2];
            notRun.GetProperty("toolCallId").GetString().Should().Be("call-1");
            notRun.GetProperty("error").GetString().Should().Be(AgentRuns.InterruptExpired);
        }

        var next = await host.RunAsync(Ed, session, "call notes_list {}");
        next.Finished!.Outcome.Should().BeNull();
        next.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_consumer_that_leaves_a_running_turn_cancels_it() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);
        var ct = TestContext.Current.CancellationToken;

        await using (var scope = host.As(Ed)) {
            var started = await scope.ServiceProvider.GetRequiredService<AgentSessions>()
                .RunAsync(AgentTestHost.Input(session, "wait"), ct);
            await foreach (var e in started.Value!.WithCancellation(ct)) {
                e.Should().BeOfType<RunStartedEvent>();
                break;
            }
        }

        await host.Get<AgentRuns>().WhenClosedAsync(session).WaitAsync(TimeSpan.FromSeconds(10), ct);
        host.Get<AgentRuns>().IsOpen(session).Should().BeFalse();
        (await host.RunAsync(Ed, session, "call notes_list {}")).Error.Should().BeNull(
            "the next turn may start once the cancelled one let go");
    }

    [Fact]
    public async Task A_previewable_command_previews_first_and_commits_with_the_fingerprint() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var asked = await host.RunAsync(Ed, session, """call notes_import {"count":3}""");

        var interrupt = asked.Interrupts.Should().ContainSingle().Subject;
        interrupt.Metadata!.Value.GetProperty("elarion:preview").GetProperty("count").GetInt32().Should().Be(3);
        host.Notes.Imports.Should().ContainSingle().Which.Preview.Should().BeTrue();

        await host.ResumeAsync(Ed, session, Approve(interrupt));

        host.Notes.Imports.Select(static i => (i.Preview, i.PreviewFingerprint)).Should()
            .Equal((true, (string?)null), (false, ImportNotesHandler.Fingerprint));
    }

    [Fact]
    public async Task A_decision_goes_to_the_user_with_its_options_and_the_resume_runs_it_as_the_user() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var approval = (await host.RunAsync(Ed, session, """call notes_archive {"id":1}""")).Interrupts.Single();
        approval.Reason.Should().Be("tool_call", "archiving is a command: it asks first");
        var asked = await host.ResumeAsync(Ed, session, Approve(approval));

        var interrupt = asked.Interrupts.Should().ContainSingle().Subject;
        interrupt.Reason.Should().Be("elarion:decision");
        interrupt.ToolCallId.Should().Be("call-1");
        interrupt.Message.Should().Contain("shared");
        interrupt.ResponseSchema!.Value.GetProperty("properties").GetProperty("option").GetProperty("enum")
            .EnumerateArray().Select(static o => o.GetString()).Should().Equal("keep", "archive");
        interrupt.Metadata!.Value.GetProperty("elarion:code").GetString().Should().Be("notes.archive_shared");
        host.Runtime.Turns.Single().HasEnded.Should().BeFalse("the model waits for the person's decision");

        (await host.ResumeAsync(Ed, session, AgentTestHost.Answer(interrupt, """{"option":"never"}""")))
            .Error!.Code.Should().Be(AgentRunErrors.InvalidResume, "only a declared option answers a decision");
        var decided = await host.ResumeAsync(Ed, session, AgentTestHost.Answer(interrupt, """{"option":"archive"}"""));

        host.Notes.Archives.Last().Decisions.Should().ContainSingle()
            .Which.Should().Be(new DecisionAnswer { Code = "notes.archive_shared", Option = "archive" });
        decided.Results.Should().ContainSingle().Which.Content.ToString().Should().NotContain("error");
        decided.Text.Should().NotContain("keep", "the model never sees the options");
    }

    // Spec 0058, FR-009: a decision is the user's. A model that sends an answer itself does not answer it, whatever the
    // casing or the number of times it writes the member.
    [Theory]
    [InlineData("""{"id":1,"decisions":[{"code":"notes.archive_shared","option":"archive"}]}""")]
    [InlineData("""{"id":1,"Decisions":[{"code":"notes.archive_shared","option":"archive"}]}""")]
    [InlineData("""{"decisions":[],"id":1,"DECISIONS":[{"code":"notes.archive_shared","option":"archive"}]}""")]
    [InlineData("""{"id":1,"decisions":[],"decisions":[{"code":"notes.archive_shared","option":"archive"}]}""")]
    public async Task A_decision_the_model_answers_itself_still_goes_to_the_user(string arguments) {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var approval = (await host.RunAsync(Ed, session, "call notes_archive " + arguments)).Interrupts.Single();
        var asked = await host.ResumeAsync(Ed, session, Approve(approval));

        var interrupt = asked.Interrupts.Should().ContainSingle().Subject;
        interrupt.Reason.Should().Be("elarion:decision");
        host.Notes.Archives.Should().ContainSingle().Which.Decisions.Should().BeNull();

        await host.ResumeAsync(Ed, session, AgentTestHost.Answer(interrupt, """{"option":"keep"}"""));

        host.Notes.Archives.Last().Decisions.Should().ContainSingle("only the user's answer reaches the operation")
            .Which.Should().Be(new DecisionAnswer { Code = "notes.archive_shared", Option = "keep" });
        approval.Metadata!.Value.GetProperty("elarion:arguments").GetRawText().Should().Be("""{"id":1}""",
            "the user approves what runs");
    }

    [Fact]
    public async Task A_decision_the_model_answers_itself_goes_to_the_user_under_a_policy_that_does_not_ask() {
        await using var host = AgentTestHost.Create(services: RunWithoutAsking);
        var session = await OpenAsync(host, Ed);

        var asked = await host.RunAsync(Ed, session,
            """call notes_archive {"id":1,"decisions":[{"code":"notes.archive_shared","option":"archive"}]}""");

        asked.Interrupts.Should().ContainSingle().Which.Reason.Should().Be("elarion:decision");
        host.Notes.Archives.Should().ContainSingle().Which.Decisions.Should().BeNull();
    }

    [Fact]
    public async Task A_decisions_member_with_a_wire_name_of_its_own_is_the_users_too() {
        var merges = new List<MergeNotes>();
        await using var host = AgentTestHost.Create(services: services => {
            RunWithoutAsking(services);
            services.AddSingleton(new OperationDispatcher()
                .Map<MergeNotes, Unit>("notes.merge", client: new OperationClientMetadata { Module = "Notes" }, errors: [
                    new ErrorContract {
                        Code = MergeNotesHandler.Code, Kind = ErrorKind.DecisionRequired,
                        Decision = new DecisionContract { Options = [DecisionAnswer.Confirm] }
                    }
                ])
                .Freeze());
            services.AddScoped<IHandler<MergeNotes, Result<Unit>>>(_ => new MergeNotesHandler(merges));
            services.AddWayIn<MergeNotes, Result<Unit>>();
        });
        var session = await OpenAsync(host, Ed);

        var asked = await host.RunAsync(Ed, session,
            """call notes_merge {"id":1,"answers":[{"code":"notes.merge_shared"}]}""");
        host.Runtime.Turns.Single().Tools.Single().InputSchema.GetProperty("properties").EnumerateObject()
            .Select(static p => p.Name).Should().Equal("id");
        var interrupt = asked.Interrupts.Should().ContainSingle().Subject;
        interrupt.Reason.Should().Be("elarion:decision");
        var decided = await host.ResumeAsync(Ed, session, AgentTestHost.Answer(interrupt, """{"option":"confirm"}"""));

        decided.Interrupts.Should().BeEmpty("the user's answer reaches the member the request reads");
        merges.Select(static m => m.Decisions?.Count).Should().Equal(null, 1);
    }

    private sealed record MergeNotes(int Id) : ICommand, IDecidingRequest {
        [JsonPropertyName("answers")]
        public IReadOnlyList<DecisionAnswer>? Decisions { get; init; }
    }

    private sealed class MergeNotesHandler(List<MergeNotes> merges) : IHandler<MergeNotes, Result<Unit>> {
        public const string Code = "notes.merge_shared";

        public ValueTask<Result<Unit>> HandleAsync(MergeNotes command, CancellationToken ct) {
            merges.Add(command);
            return ValueTask.FromResult<Result<Unit>>(command.IsConfirmed(Code)
                ? Unit.Value
                : AppError.DecisionRequired(Code, "The note is shared; merge it for everyone?"));
        }
    }

    // An approved call that is itself a preview would write nothing and tell the user and the model that it did.
    [Theory]
    [InlineData("""{"count":3,"preview":true}""")]
    [InlineData("""{"count":3,"preview":false,"Preview":true}""")]
    public async Task A_model_that_asks_for_a_preview_reads_it_and_nobody_approves_a_call_that_writes_nothing(
        string arguments) {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var run = await host.RunAsync(Ed, session, "call notes_import " + arguments);

        run.Interrupts.Should().BeEmpty();
        run.Results.Should().ContainSingle().Which.Content.ToString().Should().Contain(ImportNotesHandler.Fingerprint);
        host.Notes.Imports.Should().ContainSingle().Which.Preview.Should().BeTrue();
    }

    [Fact]
    public async Task A_fingerprint_the_model_sends_does_not_replace_the_one_of_the_preview_the_user_saw() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var asked = await host.RunAsync(Ed, session, """call notes_import {"count":3,"previewFingerprint":"made-up"}""");
        asked.Interrupts.Single().Metadata!.Value.GetProperty("elarion:preview").GetProperty("count").GetInt32().Should().Be(3);
        await host.ResumeAsync(Ed, session, Approve(asked.Interrupts.Single()));

        host.Notes.Imports.Select(static i => i.Preview).Should().Equal(true, false);
        host.Notes.Imports.Last().PreviewFingerprint.Should().Be(ImportNotesHandler.Fingerprint);
    }

    // The members have the names the application's JSON options give them, in the request and in the outcome.
    [Theory]
    [InlineData("""{"count":3}""")]
    [InlineData("""{"count":3,"preview_fingerprint":"made-up"}""")]
    public async Task Under_a_snake_case_policy_the_commit_sends_the_fingerprint_of_the_preview(string arguments) {
        await using var host = AgentTestHost.Create(services: static services =>
            services.ConfigureElarionJson(static json => json.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower));
        var session = await OpenAsync(host, Ed);

        var runs = await host.RunToEndAsync(Ed, session, "call notes_import " + arguments, static i => Approve(i));

        host.Notes.Imports.Select(static i => i.Preview).Should().Equal(true, false);
        host.Notes.Imports.Last().PreviewFingerprint.Should().Be(ImportNotesHandler.Fingerprint);
        runs[^1].Text.Should().NotContain("error");
    }

    // A preview asked for under a name the request does not read is no preview: the command would write before anybody
    // approved it.
    [Fact]
    public async Task Preview_members_with_wire_names_of_their_own_still_preview_before_the_user_approves() {
        var moves = new List<MoveNotes>();
        await using var host = HostOf<MoveNotes, MoveOutcome>("notes.move", new MoveNotesHandler(moves));
        var session = await OpenAsync(host, Ed);

        var asked = await host.RunAsync(Ed, session, """call notes_move {"count":3}""");
        moves.Should().ContainSingle().Which.Preview.Should().BeTrue("nothing is written before the approval");
        await host.ResumeAsync(Ed, session, Approve(asked.Interrupts.Single()));

        moves.Select(static m => (m.Preview, m.PreviewFingerprint)).Should().Equal((true, (string?)null), (false, "fp-3"));
    }

    [Fact]
    public async Task Options_that_read_only_the_exact_name_get_the_preview_the_fingerprint_and_the_decision() {
        await using var host = AgentTestHost.Create(services: static services => services.ConfigureElarionJson(static json => {
            json.PropertyNamingPolicy = null;
            json.PropertyNameCaseInsensitive = false;
        }));
        var session = await OpenAsync(host, Ed);

        await host.RunToEndAsync(Ed, session, """
            call notes_import {"Count":3}
            call notes_archive {"Id":1}
            """, static i => i.Reason == "tool_call" ? Approve(i) : AgentTestHost.Answer(i, """{"option":"keep"}"""));

        host.Notes.Imports.Select(static i => (i.Preview, i.PreviewFingerprint)).Should()
            .Equal((true, (string?)null), (false, ImportNotesHandler.Fingerprint));
        host.Notes.Archives.Last().Decisions.Should().ContainSingle()
            .Which.Should().Be(new DecisionAnswer { Code = "notes.archive_shared", Option = "keep" });
    }

    [Fact]
    public async Task A_command_whose_preview_cannot_be_asked_for_on_the_wire_asks_like_any_command() {
        var calls = new List<HiddenPreview>();
        await using var host = HostOf<HiddenPreview, MoveOutcome>("notes.hide", new HiddenPreviewHandler(calls));
        var session = await OpenAsync(host, Ed);

        var asked = await host.RunAsync(Ed, session, """call notes_hide {"count":3}""");
        calls.Should().BeEmpty("nothing runs before the approval");
        await host.ResumeAsync(Ed, session, Approve(asked.Interrupts.Should().ContainSingle().Subject));

        calls.Should().ContainSingle();
    }

    private static AgentTestHost HostOf<TRequest, TResponse>(string operation, IHandler<TRequest, Result<TResponse>> handler)
        where TRequest : class {
        return AgentTestHost.Create(services: services => {
            services.AddSingleton(new OperationDispatcher()
                .Map<TRequest, TResponse>(operation, client: new OperationClientMetadata { Module = "Notes" })
                .Freeze());
            services.AddScoped(_ => handler);
            services.AddWayIn<TRequest, Result<TResponse>>();
        });
    }

    private sealed record MoveNotes(
        int Count,
        [property: JsonPropertyName("dryRun")] bool Preview = false,
        [property: JsonPropertyName("seen")] string? PreviewFingerprint = null) : IPreviewableRequest;

    private sealed record HiddenPreview(int Count) : IPreviewableRequest {
        [JsonIgnore]
        public bool Preview { get; init; }

        [JsonIgnore]
        public string? PreviewFingerprint { get; init; }
    }

    private sealed record MoveOutcome(int Count) : IPreviewOutcome<MoveOutcome> {
        [JsonPropertyName("stamp")]
        public string? PreviewFingerprint { get; init; }

        public MoveOutcome WithPreviewFingerprint(string? fingerprint) => this with { PreviewFingerprint = fingerprint };
    }

    private sealed class MoveNotesHandler(List<MoveNotes> moves) : IHandler<MoveNotes, Result<MoveOutcome>> {
        public ValueTask<Result<MoveOutcome>> HandleAsync(MoveNotes command, CancellationToken ct) {
            moves.Add(command);
            return ValueTask.FromResult<Result<MoveOutcome>>(new MoveOutcome(command.Count) {
                PreviewFingerprint = $"fp-{command.Count}"
            });
        }
    }

    private sealed class HiddenPreviewHandler(List<HiddenPreview> calls) : IHandler<HiddenPreview, Result<MoveOutcome>> {
        public ValueTask<Result<MoveOutcome>> HandleAsync(HiddenPreview command, CancellationToken ct) {
            calls.Add(command);
            return ValueTask.FromResult<Result<MoveOutcome>>(new MoveOutcome(command.Count));
        }
    }

    // Both members only narrow a call. Dropping them would turn the model's dry run into a write, and a commit it tied to
    // what it saw into one that is not checked.
    [Fact]
    public async Task Under_a_policy_that_does_not_ask_the_model_may_preview_and_commit_what_it_saw() {
        await using var host = AgentTestHost.Create(services: RunWithoutAsking);
        var session = await OpenAsync(host, Ed);

        await host.RunAsync(Ed, session, """
            call notes_import {"count":3,"preview":true}
            call notes_import {"count":3,"previewFingerprint":"fp-1"}
            """);

        host.Notes.Imports.Select(static i => (i.Preview, i.PreviewFingerprint)).Should()
            .Equal((true, (string?)null), (false, ImportNotesHandler.Fingerprint));
    }

    private static void RunWithoutAsking(IServiceCollection services) {
        services.AddSingleton<IAgentApprovalPolicy, NeverAsks>();
    }

    private sealed class NeverAsks : IAgentApprovalPolicy {
        public AgentApprovalMode Decide(AgentApprovalRequest request) => AgentApprovalMode.RunWithoutAsking;
    }

    [Fact]
    public async Task A_runtime_failure_ends_the_run_with_one_run_error() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var run = await host.RunAsync(Ed, session, "throw");

        run.Types.Should().Equal("RUN_STARTED", "RUN_ERROR");
        run.Error!.Code.Should().Be("agent.failed");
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

        await host.RunAsync(Ed, session, "call notes_list {}");

        var turn = host.Runtime.Turns.Should().ContainSingle().Subject;
        turn.SystemPrompt.Should().StartWith(AgentPrompt.DefaultBaseText).And.EndWith("Help with notes.");
        turn.Model.Should().Be(new AgentModel { Name = "auto", Limits = new AgentModelLimits { ContextTokens = 150_000, MaxOutputTokens = 4096 } });
        turn.Endpoint.Headers.Should().Contain("x-app", "notes").And.Contain("x-user", "ed").And.Contain("x-session", session);
        turn.Skills.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_user_cannot_see_run_resume_read_or_delete_a_session_and_is_refused_before_any_event() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);
        var ct = TestContext.Current.CancellationToken;
        var asked = await host.RunAsync(Ed, session, """call notes_create {"title":"Groceries"}""");

        await using var scope = host.As(Rita);
        var sessions = scope.ServiceProvider.GetRequiredService<AgentSessions>();
        (await sessions.GetAsync(session, ct)).Error!.Code.Should().Be(AgentSessions.SessionNotFound);
        (await sessions.ReadAsync(session, ct)).Error!.Code.Should().Be(AgentSessions.SessionNotFound);
        // The refusal is the run's result, before any event is streamed (FR-010).
        (await sessions.RunAsync(AgentTestHost.Input(session, "call notes_list {}"), ct)).Error!.Code
            .Should().Be(AgentSessions.SessionNotFound);
        (await sessions.RunAsync(new RunAgentInput {
            ThreadId = session, RunId = "r", Resume = [Approve(asked.Interrupts[0])]
        }, ct)).Error!.Code.Should().Be(AgentSessions.SessionNotFound);
        (await sessions.DeleteAsync(session, ct)).Error!.Code.Should().Be(AgentSessions.SessionNotFound);
        (await sessions.ListAsync(ct)).Value.Should().BeEmpty();
        host.Runtime.Turns.Should().ContainSingle();
        host.Notes.Notes.Should().BeEmpty("Rita's resume answered nothing");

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
    public async Task A_second_turn_while_one_runs_is_refused() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);
        var ct = TestContext.Current.CancellationToken;

        await using var scope = host.As(Ed);
        var first = await scope.ServiceProvider.GetRequiredService<AgentSessions>()
            .RunAsync(AgentTestHost.Input(session, "wait"), ct);
        using var gone = new CancellationTokenSource();
        await using var reader = first.Value!.WithCancellation(gone.Token).GetAsyncEnumerator();
        (await reader.MoveNextAsync()).Should().BeTrue();
        var waiting = reader.MoveNextAsync();
        await WaitUntilAsync(() => host.Runtime.Turns.Count == 1);

        (await host.RunAsync(Ed, session, "call notes_list {}")).Error!.Code.Should().Be(AgentSessions.TurnRunning);

        await gone.CancelAsync();
        await FluentActions.Awaiting(async () => await waiting).Should().ThrowAsync<OperationCanceledException>();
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
    public async Task Two_calls_of_one_message_end_one_run_with_both_approvals_and_a_resume_must_answer_both() {
        await using var host = AgentTestHost.Create();
        var session = await OpenAsync(host, Ed);

        var asked = await host.RunAsync(Ed, session,
            """both notes_create {"title":"First"} && notes_create {"title":"Second"}""");

        asked.Interrupts.Select(static i => i.ToolCallId).Should().BeEquivalentTo(["call-1a", "call-1b"]);
        var first = asked.Interrupts.Single(static i => i.ToolCallId == "call-1a");
        var second = asked.Interrupts.Single(static i => i.ToolCallId == "call-1b");
        (await host.ResumeAsync(Ed, session, Approve(second))).Error!.Code.Should().Be(AgentRunErrors.ResumeIncomplete);
        host.Notes.Notes.Should().BeEmpty("an incomplete resume acts on nothing");

        var resumed = await host.ResumeAsync(Ed, session, Approve(second), Approve(first, false, "one is enough"));

        host.Notes.Notes.Select(static n => n.Title).Should().Equal("Second");
        resumed.Results.Select(static r => r.ToolCallId).Should().BeEquivalentTo(["call-1a", "call-1b"]);
        resumed.Events.OfType<RunFinishedEvent>().Should().ContainSingle().Which.Outcome.Should().BeNull();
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
