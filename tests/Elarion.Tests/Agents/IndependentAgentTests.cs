using AwesomeAssertions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Pipeline;
using Elarion.Agents;
using Elarion.AppPasswords;
using Elarion.Hosting;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using static Elarion.Tests.Agents.IndependentAgentFixture;

namespace Elarion.Tests.Agents;

/// <summary>Independent agents on PostgreSQL (spec 0167): their purpose, the occasions that wake them, and their tasks.</summary>
[Trait("Category", "Integration")]
public sealed class IndependentAgentTests(IndependentAgentFixture fixture) : IClassFixture<IndependentAgentFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<IndependentAgentApp> AppAsync() => new(await fixture.CreateHostAsync(StoreHost.Sql));

    [Fact]
    public async Task An_announced_mail_leads_to_a_draft_whose_author_is_the_agent() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Draft an answer to complaints.", ReadMail, Write);
        app.Runtime.Do = static async (turn, ct) => {
            await TaskRuntime.CallAsync(turn, "inbox_get", """{"id":"7"}""", ct);
            await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"Sorry"}""", ct);
            return "I drafted an answer.";
        };

        var heard = await app.AnnounceAsync("thread-1", "Mail 7 arrived.");
        await app.DrainAsync();

        var task = heard.Tasks.Should().ContainSingle().Subject;
        task.Should().Be(new AnnouncedAgentTask(agent, task.TaskId, true));
        app.State.Drafts.Should().Equal(new StoredDraft("Sorry", agent.ToString(), task.TaskId));
        (await app.StateOfAsync(task.TaskId)).Should().Be("completed");
        (await app.StepsOfAsync(task.TaskId)).Should().Be("inbox.get query ok; drafts.create command ok");
        (await app.Host.ScalarAsync<string>("SELECT report || '|' || model || '|' || input_tokens || '|' || output_tokens || '|' || "
            + "instructions FROM elarion_agent_tasks WHERE id = $1", task.TaskId))
            .Should().Be("I drafted an answer.|scripted|10|5|Draft an answer to complaints.");
        app.State.Ended.Should().ContainSingle().Which.State.Should().Be(AgentTaskState.Completed);
        var record = app.State.Records.Should().ContainSingle().Subject;
        (record.UserId, record.Details!["agent.task_id"]).Should().Be((agent.ToString(), task.TaskId.ToString()));
        var turn = app.Runtime.Turns.Should().ContainSingle().Subject;
        turn.SystemPrompt.Should().Contain("Draft an answer to complaints.").And.NotContain("Mail 7");
        turn.Message.Should().Contain("Mail 7 arrived.").And.NotContain("complaints");
        (await app.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_agent_sessions")).Should().Be(0);
    }

    [Fact]
    public async Task Who_hears_an_occasion_is_decided_by_the_permission_the_mute_and_the_switch() {
        await using var app = await AppAsync();
        var hears = await app.AgentAsync("Look.", ReadMail);
        await app.AgentAsync("Lacks the permission.", Write);
        var muted = await app.AgentAsync("Muted.", ReadMail);
        await app.SetPurposeAsync(muted, 1, "Muted.", MailArrived);
        var off = await app.AccountAsync(ReadMail);
        await app.SetPurposeAsync(off.Id, 0, "Off.");

        (await app.AnnounceAsync("k", "Mail.")).Tasks.Select(static task => task.ServiceAccountId).Should().Equal(hears);

        await app.ChangeAccountAsync(hears);
        (await app.AnnounceAsync("k2", "Mail.")).Tasks.Should().BeEmpty("the permission was taken away");
    }

    [Fact]
    public async Task Texts_for_a_waiting_key_become_one_task_that_keeps_the_latest_twenty() {
        await using var app = await AppAsync();
        await app.AgentAsync("Look.", ReadMail);

        var first = await app.AnnounceAsync("thread", "Text 1.");
        for (var number = 2; number <= 25; number++)
            (await app.AnnounceAsync("thread", $"Text {number}.")).Tasks.Single()
                .Should().Be(first.Tasks[0] with { IsNew = false });
        await app.DrainAsync();

        var message = app.Runtime.Turns.Should().ContainSingle().Subject.Message;
        message.Should().Contain("(5 earlier messages are left out.)").And.Contain("Text 6.").And.Contain("Text 25.")
            .And.NotContain("Text 5.");
        message.IndexOf("Text 6.", StringComparison.Ordinal).Should().BeLessThan(message.IndexOf("Text 25.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_caller_that_rolls_back_leaves_no_task() {
        await using var app = await AppAsync();
        await app.AgentAsync("Look.", ReadMail);

        await app.InAsync(async services => {
            await using (await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct))
                await services.GetRequiredService<IAgentOccasions>().AnnounceAsync(MailArrived, "k", "Mail.", Ct);
            return true;
        });

        (await app.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_agent_tasks")).Should().Be(0);
    }

    [Theory]
    [InlineData("nobody.declares", "k", "text")]
    [InlineData(MailArrived, "", "text")]
    public async Task A_wrong_announcement_fails(string occasion, string key, string text) {
        await using var app = await AppAsync();
        await FluentActions.Awaiting(() => app.AnnounceAsync(key, text, occasion)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => app.AnnounceAsync(new string('k', 201), text)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => app.AnnounceAsync("k", new string('t', 2001))).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task The_model_is_offered_what_the_account_may_call_and_a_call_of_more_is_refused() {
        await using var app = await AppAsync();
        await app.AgentAsync("You may send.", ReadMail, Write);
        AgentToolReply? reply = null;
        app.Runtime.Do = async (turn, ct) => {
            reply = await TaskRuntime.CallAsync(turn, "drafts_send", """{"text":"Hello"}""", ct);
            return "I could not send it.";
        };

        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        await app.DrainAsync();

        app.Runtime.Turns.Single().Tools.Select(static tool => tool.Operation)
            .Should().Equal("drafts.create", "drafts.delete", "inbox.get", "rights.claim", "rights.signedIn");
        reply!.ErrorCode.Should().Be("forbidden");
        app.State.Sent.Should().BeEmpty();
        (await app.StepsOfAsync(task)).Should().Be("drafts.send command forbidden refused");
        (await app.StateOfAsync(task)).Should().Be("completed");
    }

    [Fact]
    public async Task A_right_taken_away_counts_from_the_next_call_on() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Draft.", ReadMail, Write);
        app.Runtime.Do = async (turn, ct) => {
            await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"One"}""", ct);
            await app.ChangeAccountAsync(agent, ReadMail);
            await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"Two"}""", ct);
            return "Done.";
        };

        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        await app.DrainAsync();

        app.State.Drafts.Select(static draft => draft.Text).Should().Equal("One");
        (await app.StepsOfAsync(task)).Should().Be("drafts.create command ok; drafts.create command forbidden refused");
    }

    [Fact]
    public async Task A_decision_is_a_persons_and_an_answer_the_model_sends_is_dropped() {
        await using var app = await AppAsync();
        await app.AgentAsync("Tidy.", ReadMail, Write);
        AgentToolReply? reply = null;
        app.Runtime.Do = async (turn, ct) => {
            reply = await TaskRuntime.CallAsync(turn, "drafts_delete",
                """{"text":"x","decisions":[{"code":"drafts.shared","option":"delete"}]}""", ct);
            return "A person has to decide.";
        };

        await app.AnnounceAsync("k", "Mail.");
        await app.DrainAsync();

        app.State.Deletions.Should().ContainSingle().Which.Decisions.Should().BeNullOrEmpty();
        reply!.ErrorCode.Should().Be("agents.needs_person");
        reply.Text.Should().NotContain("keep").And.NotContain("shared");
    }

    [Theory]
    [InlineData("""{"text":"x","preview":true}""", "preview", 0)]
    [InlineData("""{"text":"x","preview":true,"Preview":false}""", "command", null)]
    [InlineData("""{"text":"x","preview":false}""", "command", 1)]
    public async Task Only_a_certain_preview_counts_as_one(string arguments, string kind, int? drafts) {
        await using var app = await AppAsync();
        await app.AgentAsync("Draft.", ReadMail, Write);
        app.Runtime.Do = async (turn, ct) => {
            await TaskRuntime.CallAsync(turn, "drafts_create", arguments, ct);
            return "Done.";
        };

        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        await app.DrainAsync();

        (await app.StepsOfAsync(task)).Should().StartWith($"drafts.create {kind} ");
        if (drafts is { } count) app.State.Drafts.Should().HaveCount(count);
    }

    [Fact]
    public async Task Turned_off_what_waits_is_cancelled_and_what_runs_begins_no_further_call() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Draft.", ReadMail, Write);
        var waiting = Guid.Empty;
        app.Runtime.Do = async (turn, ct) => {
            await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"One"}""", ct);
            waiting = (await app.AnnounceFromOutsideAsync("k2", "Another.")).Tasks[0].TaskId;
            (await app.AgentsAsync(agents => agents.TurnOffAsync(agent, Ct))).Value!.IsOn.Should().BeFalse();
            await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"Two"}""", CancellationToken.None);
            return "Done.";
        };

        var running = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        await app.DrainAsync();

        app.State.Drafts.Select(static draft => draft.Text).Should().Equal("One");
        (await app.StateOfAsync(running)).Should().Be("cancelled");
        (await app.StateOfAsync(waiting)).Should().Be("cancelled");
        app.Runtime.Turns.Should().ContainSingle();
    }

    [Fact]
    public async Task A_task_that_commits_after_the_agent_was_turned_off_is_cancelled_also_when_it_is_on_again() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Look.", ReadMail);
        var task = await app.InAsync(async services => {
            await using var unit = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            var heard = await services.GetRequiredService<IAgentOccasions>().AnnounceAsync(MailArrived, "k", "Mail.", Ct);
            await app.AgentsAsync(agents => agents.TurnOffAsync(agent, Ct));
            await app.AgentsAsync(agents => agents.TurnOnAsync(agent, Ct));
            await unit.CommitAsync(Ct);
            return heard.Tasks[0].TaskId;
        });

        await app.DrainAsync();

        (await app.StateOfAsync(task)).Should().Be("cancelled");
        app.Runtime.Turns.Should().BeEmpty();
    }

    [Fact]
    public async Task Disabling_the_account_ends_a_running_task_before_its_next_call() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Draft.", ReadMail, Write);
        app.Runtime.Do = async (turn, ct) => {
            await app.InAsync(async services => await services.GetRequiredService<IServiceAccounts>().DisableAsync(agent, Ct));
            await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"x"}""", CancellationToken.None);
            return "Done.";
        };

        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        await app.DrainAsync();

        app.State.Drafts.Should().BeEmpty();
        (await app.StateOfAsync(task)).Should().Be("cancelled");
    }

    [Fact]
    public async Task The_configuration_keeps_every_agent_off() {
        await using var app = await AppAsync();
        await app.AgentAsync("Look.", ReadMail);
        var waiting = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        app.Host.Services.GetRequiredService<IConfiguration>()[IndependentAgentsOptions.EnabledKey] = "false";

        (await app.AnnounceAsync("k2", "Mail.")).Tasks.Should().BeEmpty();
        await app.DrainAsync();

        (await app.StateOfAsync(waiting)).Should().Be("cancelled");
        app.Runtime.Turns.Should().BeEmpty();
    }

    [Fact]
    public async Task A_task_whose_occasions_are_not_heard_any_more_is_cancelled_and_loses_those_texts() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Look.", ReadMail, Write);
        await app.AnnounceAsync("both", "A mail.");
        await app.AnnounceAsync("both", "A draft.", DraftWritten);
        var gone = (await app.AnnounceAsync("mail", "Only a mail.")).Tasks[0].TaskId;
        await app.ChangeAccountAsync(agent, Write);

        await app.DrainAsync();

        (await app.StateOfAsync(gone)).Should().Be("cancelled");
        app.Runtime.Turns.Should().ContainSingle().Which.Message.Should().Contain("A draft.").And.NotContain("A mail.");
    }

    [Fact]
    public async Task A_failure_after_a_command_ends_the_task_and_one_before_it_is_tried_again() {
        await using var app = await AppAsync();
        await app.AgentAsync("Draft.", ReadMail, Write);
        app.Runtime.Do = static async (turn, ct) => {
            if (turn.Message.Contains("write")) await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"x"}""", ct);
            throw new InvalidOperationException("The endpoint is away.");
        };

        var wrote = (await app.AnnounceAsync("a", "Please write.")).Tasks[0].TaskId;
        var read = (await app.AnnounceAsync("b", "Only look.")).Tasks[0].TaskId;
        await app.DrainAsync();

        (await app.StateOfAsync(wrote)).Should().Be("failed");
        (await app.StateOfAsync(read)).Should().Be("running", "it is tried again later");
        for (var attempt = 2; attempt <= 3; attempt++) {
            await app.Host.ScalarAsync<object>("UPDATE elarion_queue_messages SET due_on_utc = now() - interval '1 minute' RETURNING id");
            await app.DrainAsync();
        }

        (await app.StateOfAsync(read)).Should().Be("failed");
        app.Runtime.Turns.Should().HaveCount(4, "one for the task that wrote, three for the other");
        app.State.Ended.Select(static ended => ended.State).Should().Equal(AgentTaskState.Failed, AgentTaskState.Failed);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("inbox.get", "")]
    [InlineData("inbox.get,drafts.create,drafts.send", "editor")]
    public async Task An_agent_gets_the_answers_a_script_with_the_same_rights_gets(string permissions, string roles) {
        await using var app = await AppAsync();
        string[] held = permissions.Split(',', StringSplitOptions.RemoveEmptyEntries);
        string[] has = roles.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var agent = await app.AccountAsync(false, held, has);
        var script = await app.AccountAsync(true, held, has);
        await app.SetPurposeAsync(agent.Id, 0, "Try everything.");
        await app.AgentsAsync(agents => agents.TurnOnAsync(agent.Id, Ct));
        (string Operation, string Arguments)[] calls = [
            ("inbox.get", """{"id":"7"}"""), ("drafts.create", """{"text":"x"}"""), ("drafts.send", """{"text":"x"}"""),
            ("rights.role", "{}"), ("rights.claim", "{}"), ("rights.signedIn", "{}")
        ];
        var asAgent = new List<string>();
        app.Runtime.Do = async (turn, ct) => {
            foreach (var (operation, arguments) in calls)
                asAgent.Add((await TaskRuntime.CallAsync(turn, operation.Replace('.', '_'), arguments, ct)).Text);
            return "Done.";
        };

        // An account without the permission of an occasion hears none, so the task is put there as a run by a person will be.
        var task = await app.TaskAsync(agent.Id);
        await app.DrainAsync();
        var asScript = await app.InAsync(async services => {
            var principal = await services.GetRequiredService<IServiceAccountPrincipals>().CreateAsync(script, "AppPassword", Ct);
            var invoker = services.GetRequiredService<AgentToolInvoker>();
            var tools = services.GetRequiredService<AgentToolCatalog>()
                .For(new AgentDefinition { Name = "script", Tools = services.GetRequiredService<AgentsOptions>().Independent!.Tools });
            var answers = new List<string>();
            foreach (var (operation, arguments) in calls) {
                using var document = System.Text.Json.JsonDocument.Parse(arguments);
                answers.Add((await invoker.InvokeAsync(tools.Single(tool => tool.Operation == operation), document.RootElement,
                    principal!, new AgentCall { SessionId = "s", ToolCallId = operation, Agent = "script" }, Ct)).Text);
            }

            return answers;
        });

        (await app.StateOfAsync(task)).Should().Be("completed");
        asAgent.Should().Equal(asScript).And.HaveCount(calls.Length);
        asAgent.Count(static answer => answer.Contains("forbidden")).Should().Be(3 - held.Length + (has.Length == 0 ? 1 : 0));
    }

    [Fact]
    public async Task A_task_that_no_start_reaches_fails_and_its_key_goes_on() {
        await using var app = await AppAsync();
        await app.AgentAsync("Look.", ReadMail);
        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        app.State.ClaimsFail = true;

        for (var round = 0; round < 20 && await app.StateOfAsync(task) == "waiting"; round++) {
            await app.DrainAsync();
            await app.Host.ScalarAsync<object>("UPDATE elarion_queue_messages SET due_on_utc = now() - interval '1 minute' RETURNING id");
        }

        (await app.StateOfAsync(task)).Should().Be("failed");
        app.Runtime.Turns.Should().BeEmpty();
        app.State.ClaimsFail = false;
        var next = (await app.AnnounceAsync("k", "Another.")).Tasks[0];
        await app.DrainAsync();
        (await app.StateOfAsync(next.TaskId)).Should().Be("completed");
    }

    [Fact]
    public async Task A_cancelled_task_ends_when_it_waits_and_stops_before_its_next_call_when_it_runs() {
        await using var app = await AppAsync();
        await app.AgentAsync("Draft.", ReadMail, Write);
        var waiting = (await app.AnnounceAsync("k1", "Mail.")).Tasks[0].TaskId;
        (await CancelAsync(waiting)).IsSuccess.Should().BeTrue();
        (await app.StateOfAsync(waiting)).Should().Be("cancelled");
        var running = (await app.AnnounceAsync("k2", "Mail.")).Tasks[0].TaskId;
        app.Runtime.Do = async (turn, _) => {
            await CancelAsync(running);
            await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"x"}""", CancellationToken.None);
            return "Done.";
        };

        await app.DrainAsync();

        (await app.StateOfAsync(running)).Should().Be("cancelled");
        app.State.Drafts.Should().BeEmpty();
        (await CancelAsync(running)).IsSuccess.Should().BeTrue("it has ended, which is what was asked for");
        (await CancelAsync(Guid.CreateVersion7())).Error!.Code.Should().Be(IndependentAgentErrorCodes.TaskNotFound);

        Task<Elarion.Abstractions.Result> CancelAsync(Guid task) {
            return app.InAsync(async services => await services.GetRequiredService<IndependentAgents>().CancelTaskAsync(task, Ct));
        }
    }

    [Fact]
    public async Task An_announcement_while_no_agent_is_on_asks_the_database_once() {
        var trips = new RoundTrips();
        await using var app = new IndependentAgentApp(await fixture.CreateHostAsync(StoreHost.Sql, trips.AddTo));
        await app.AnnounceAsync("warm", "Mail.");
        trips.Clear();

        (await app.AnnounceAsync("k", "Mail.")).Tasks.Should().BeEmpty();

        trips.Sent.Should().ContainSingle(string.Join("\n---\n", trips.Sent));
    }

    [Fact]
    public async Task A_purpose_needs_an_account_without_app_passwords_and_the_version_it_is_based_on() {
        await using var app = await AppAsync();
        var script = await app.AccountAsync(true, [ReadMail]);
        var account = await app.AccountAsync(ReadMail);

        (await app.SetPurposeAsync(script.Id, 0, "x")).Error!.Code.Should().Be(IndependentAgentErrorCodes.NotFound);
        (await app.AgentsAsync(agents => agents.TurnOnAsync(account.Id, Ct))).Error!.Code
            .Should().Be(IndependentAgentErrorCodes.NoInstructions);
        (await app.SetPurposeAsync(account.Id, 0, "First.", "a.muted")).Value!.Version.Should().Be(1);
        (await app.SetPurposeAsync(account.Id, 0, "Late.")).Error!.Code.Should().Be(IndependentAgentErrorCodes.Changed);
        (await app.SetPurposeAsync(account.Id, 1, "Second.", "a.muted")).Value!.Version.Should().Be(2);

        var kept = await app.InAsync(async services => await services.GetRequiredService<IndependentAgents>().FindAsync(account.Id, Ct));
        kept!.IsOn.Should().BeFalse();
        kept.Purpose.Instructions.Should().Be("Second.");
        kept.Purpose.MutedOccasions.Should().Equal("a.muted");
    }

    // What a process leaves that died in an attempt: the row says it runs, and the calls it recorded are there.
    private static Task<string> DieInAttemptAsync(IndependentAgentApp app, Guid task, string kind, bool refused = false) {
        return app.Host.ScalarAsync<string>(
            """
            WITH step AS (INSERT INTO elarion_agent_task_steps (task_id, attempt, number, operation, kind, started_at, refused)
                VALUES ($1, 1, 1, 'drafts.create', $2, now(), $3))
            UPDATE elarion_agent_tasks SET state = 'running', attempt = 1, started_at = now() WHERE id = $1 RETURNING state
            """, task, kind, refused);
    }

    [Theory]
    [InlineData("command", false, "interrupted", 0)]
    [InlineData("command", true, "completed", 1)]
    [InlineData("query", false, "completed", 1)]
    [InlineData("preview", false, "completed", 1)]
    public async Task A_task_whose_process_died_runs_again_only_when_no_command_began(string kind, bool refused, string state, int turns) {
        await using var app = await AppAsync();
        await app.AgentAsync("Draft.", ReadMail, Write);
        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        await DieInAttemptAsync(app, task, kind, refused);

        await app.DrainAsync();

        (await app.StateOfAsync(task)).Should().Be(state);
        app.Runtime.Turns.Should().HaveCount(turns);
    }

    [Fact]
    public async Task An_attempt_that_was_replaced_begins_no_further_call() {
        await using var app = await AppAsync();
        await app.AgentAsync("Draft.", ReadMail, Write);
        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        app.Runtime.Do = async (turn, _) => {
            await app.Host.ScalarAsync<int>("UPDATE elarion_agent_tasks SET attempt = attempt + 1 WHERE id = $1 RETURNING attempt", task);
            await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"x"}""", CancellationToken.None);
            return "Done.";
        };

        await app.DrainAsync();

        app.State.Drafts.Should().BeEmpty();
        (await app.StateOfAsync(task)).Should().Be("running", "it is the other attempt's to end");
    }

    [Fact]
    public async Task Two_tasks_of_one_key_run_one_after_the_other() {
        await using var app = await AppAsync();
        await app.AgentAsync("Look.", ReadMail);
        var open = 0;
        var most = 0;
        var second = Guid.Empty;
        app.Runtime.Do = async (turn, _) => {
            most = Math.Max(most, Interlocked.Increment(ref open));
            if (turn.Message.Contains("First")) {
                var heard = (await app.AnnounceFromOutsideAsync("k", "Second.")).Tasks[0];
                heard.IsNew.Should().BeTrue("a task that runs takes no text any more");
                second = heard.TaskId;
                await app.DrainAsync();
                (await app.StateOfAsync(second)).Should().Be("waiting");
            }

            Interlocked.Decrement(ref open);
            return "Done.";
        };

        await app.AnnounceAsync("k", "First.");
        await app.DrainAsync();

        most.Should().Be(1);
        (await app.StateOfAsync(second)).Should().Be("completed", "the end of the first sent its message");
    }

    [Fact]
    public async Task Two_callers_that_announce_one_key_at_once_do_not_make_each_other_fail() {
        await using var app = await AppAsync();
        await app.AgentAsync("One.", ReadMail);
        await app.AgentAsync("Two.", ReadMail);

        await Task.WhenAll(Enumerable.Range(1, 12).Select(number => app.AnnounceAsync("k", $"Text {number}.")));
        await app.DrainAsync();

        app.Runtime.Turns.Should().HaveCount(2);
        foreach (var turn in app.Runtime.Turns)
            Enumerable.Range(1, 12).Should().OnlyContain(number => turn.Message.Contains($"Text {number}."));
    }

    [Fact]
    public async Task A_task_that_an_open_announcement_holds_starts_a_moment_later() {
        await using var app = await AppAsync();
        await app.AgentAsync("Look.", ReadMail);
        var task = (await app.AnnounceAsync("k", "First.")).Tasks[0].TaskId;

        await app.InAsync(async services => {
            await using var unit = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            await services.GetRequiredService<IAgentOccasions>().AnnounceAsync(MailArrived, "k", "Second.", Ct);
            await app.DrainAsync().WaitAsync(TimeSpan.FromSeconds(20), Ct);
            app.Runtime.Turns.Should().BeEmpty();
            await unit.CommitAsync(Ct);
            return true;
        });
        await app.Host.ScalarAsync<object>("UPDATE elarion_queue_messages SET due_on_utc = now() - interval '1 minute' RETURNING id");
        await app.DrainAsync();

        (await app.StateOfAsync(task)).Should().Be("completed");
        app.Runtime.Turns.Should().ContainSingle().Which.Message.Should().Contain("First.").And.Contain("Second.");
    }

    [Fact]
    public async Task An_account_that_accepts_app_passwords_again_stops_being_an_agent() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Look.", ReadMail);
        await app.InAsync(async services => await services.GetRequiredService<IServiceAccounts>().UpdateAsync(agent,
            new ServiceAccountDetails { Name = "Open again", Permissions = [ReadMail], AllowsAppPasswords = true }, Ct));

        (await app.AnnounceAsync("k", "Mail.")).Tasks.Should().BeEmpty();
        (await app.AgentsAsync(agents => agents.TurnOnAsync(agent, Ct))).Error!.Code.Should().Be(IndependentAgentErrorCodes.NotFound);
    }

    [Fact]
    public async Task A_changed_purpose_is_on_the_audit_record_with_the_text_before_and_after() {
        await using var app = await AppAsync();
        var account = await app.AccountAsync(ReadMail);
        await app.SetPurposeAsync(account.Id, 0, "Before.");

        var record = await app.InAsync(async services => {
            var audit = services.GetRequiredService<Elarion.Auditing.AuditScope>();
            audit.Begin("independentAgents.update", "IndependentAgents", "ed", null);
            await services.GetRequiredService<IndependentAgents>()
                .SetPurposeAsync(account.Id, 1, new AgentPurpose { Instructions = "After." }, Ct);
            return audit.BuildRecord(Elarion.Abstractions.Auditing.AuditOutcome.Succeeded, null);
        });

        record.ResourceId.Should().Be(account.Id.ToString());
        var change = record.Changes.Should().ContainSingle().Subject;
        (change.Property, change.OldValue, change.NewValue).Should().Be(("instructions", "Before.", "After."));
    }
}

/// <summary>What a host has to get right to turn independent agents on, and what one that does not gets (spec 0167, FR-009, FR-010).</summary>
public sealed class IndependentAgentStartTests {
    private static string? Check(Action<IndependentAgentsBuilder> configure) {
        using var host = new Disposable(AgentTestHost.Create(agents => agents.IndependentAgents(configure)));
        return AgentsStartCheck.Check(host.Host.Services);
    }

    private sealed record Disposable(AgentTestHost Host) : IDisposable {
        public void Dispose() => Host.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Fact]
    public void A_wrong_declaration_refuses_the_start_and_says_what_to_change() {
        Check(static independent => independent.Module("Notes")).Should().BeNull("a host without an occasion is allowed");
        Check(static _ => { }).Should().Contain("offered no operation");
        Check(static independent => independent.Module("Notes").Occasion("a", "A", "p").Occasion("a", "B", "p"))
            .Should().Contain("'a' is declared twice");
        Check(static independent => independent.Module("Notes").Occasion("a", "A", "")).Should().Contain("'a' has no permission");
    }

    [Theory]
    [InlineData(ElarionDatabaseKind.PostgreSql, false)]
    [InlineData(ElarionDatabaseKind.Sqlite, true)]
    [InlineData(ElarionDatabaseKind.InMemory, true)]
    public async Task They_need_PostgreSql(ElarionDatabaseKind kind, bool refused) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, elarion => {
            elarion.UseDatabase(new ElarionDatabase {
                Kind = kind, ConnectionString = kind == ElarionDatabaseKind.InMemory ? null : "Host=unused"
            });
            new AgentsBuilder(elarion.Options<AgentsOptions>()).IndependentAgents(static independent => independent.Module("Notes"));
        }, AgentsPackageDefaults.Register, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = false }));

        builder.Services.Any(static service => service.ServiceType == typeof(IAgentOccasions)).Should().Be(!refused);
        if (!refused) return;

        using var host = builder.Build();
        (await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken)).Should()
            .ThrowAsync<InvalidOperationException>()).WithMessage("*independent agents need PostgreSQL*UsePostgreSql*");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_module_without_them_refuses_the_start_unless_it_is_switched_off(bool switchedOff) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, elarion => {
            elarion.UseDatabase(new ElarionDatabase { Kind = ElarionDatabaseKind.InMemory });
            elarion.Services.AddSingleton(new ElarionCapabilityUse {
                Capability = ElarionCapability.Agents, Module = "IndependentAgents", Handler = "ListIndependentAgentsHandler",
                IsModuleSwitchedOff = switchedOff
            });
        }, AgentsPackageDefaults.Register, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = false }));
        using var host = builder.Build();

        var start = FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken));
        if (switchedOff) await start.Should().NotThrowAsync();
        else (await start.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*module IndependentAgents needs independent agents*");
    }

    [Fact]
    public async Task A_host_without_an_agent_runtime_is_told_so_at_its_start() {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, static elarion => {
            elarion.UseDatabase(new ElarionDatabase { Kind = ElarionDatabaseKind.InMemory });
            new AgentsBuilder(elarion.Options<AgentsOptions>()).Agent("assistant", static agent => agent.Instructions("Help."));
            elarion.Services.AddSingleton(new ElarionCapabilityUse {
                Capability = ElarionCapability.Agents, Module = "Agents", Handler = "CreateAgentSessionHandler"
            });
        }, AgentsPackageDefaults.Register, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = false }));
        using var host = builder.Build();

        (await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken)).Should()
            .ThrowAsync<InvalidOperationException>()).WithMessage("*need an agent runtime*");
    }

    [Fact]
    public async Task A_host_that_does_not_turn_them_on_gets_nothing_of_them() {
        await using var host = AgentTestHost.Create();

        host.Services.GetService<IAgentOccasions>().Should().BeNull();
        host.Services.GetServices<Elarion.Abstractions.Queues.IQueueHandlerSource>().Should().BeEmpty();
        host.Services.GetServices<Elarion.Migrations.MigrationStream>().Select(static stream => stream.Name)
            .Should().NotContain("Elarion.Agents.Tasks");
    }
}
