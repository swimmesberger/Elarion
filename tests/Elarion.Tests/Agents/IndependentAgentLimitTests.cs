using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Pipeline;
using Elarion.Agents;
using Elarion.Agents.Independent;
using Elarion.AppPasswords;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static Elarion.Tests.Agents.IndependentAgentFixture;

namespace Elarion.Tests.Agents;

/// <summary>What keeps independent agents from running for ever (spec 0167): no loops, the limits, the expiry and the clean-up.</summary>
[Trait("Category", "Integration")]
public sealed class IndependentAgentLimitTests(IndependentAgentFixture fixture) : IClassFixture<IndependentAgentFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<IndependentAgentApp> AppAsync(IndependentAgentLimits? limits = null) {
        // Whole microseconds, as PostgreSQL keeps them.
        var clock = new FakeTimeProvider(new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10 * 10, TimeSpan.Zero));
        return new IndependentAgentApp(await fixture.CreateHostAsync(StoreHost.Sql,
            services => services.AddSingleton<TimeProvider>(clock)), clock) { Limits = limits ?? new IndependentAgentLimits() };
    }

    private static Func<AgentTurn, CancellationToken, Task<string>> Drafts() {
        var number = 0;
        return async (turn, ct) => {
            await TaskRuntime.CallAsync(turn, "drafts_create", $$"""{"text":"{{Interlocked.Increment(ref number)}}"}""", ct);
            return "Done.";
        };
    }

    [Theory]
    [InlineData("here")]
    [InlineData("later")]
    public async Task Two_agents_that_wake_each_other_come_to_rest(string announces) {
        await using var app = await AppAsync();
        app.State.Announces = announces;
        var one = await app.AgentAsync("Draft.", ReadMail, Write);
        var two = await app.AgentAsync("Draft.", Write);
        app.Runtime.Do = Drafts();

        await app.AnnounceAsync("thread", "Mail.");
        await app.DrainAsync();

        // The mail wakes the first, its draft the second, and that one's draft nobody.
        app.State.Drafts.Select(static draft => draft.Author).Should().Equal(one.ToString(), two.ToString());
        app.State.Announced!.Tasks.Should().BeEmpty();
        app.State.Announced.CausedByThemselves.Should().BeEquivalentTo([one, two]);
        (await app.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_agent_tasks AS t JOIN elarion_agent_tasks AS c ON c.id = t.follows_from "
            + "WHERE t.service_account_id = $1 AND c.service_account_id = $2", two, one)).Should().Be(1);
    }

    [Fact]
    public async Task A_task_that_a_person_and_an_agent_led_to_keeps_only_the_agents_of_both() {
        await using var app = await AppAsync();
        app.State.Announces = "here";
        var one = await app.AgentAsync("Draft.", ReadMail, Write);
        var two = await app.AgentAsync("Draft.", Write);
        app.Runtime.Do = Drafts();
        await app.AnnounceAsync("1", "A person wrote it.", DraftWritten);
        await app.Host.ScalarAsync<object>("DELETE FROM elarion_agent_tasks WHERE service_account_id = $1 RETURNING id", one);
        await app.AnnounceAsync("mail", "Mail.");
        // Held back, so the draft of the first agent finds it waiting.
        await app.Host.ScalarAsync<object>("DELETE FROM elarion_queue_messages WHERE key IN "
            + "(SELECT id::text FROM elarion_agent_tasks WHERE service_account_id = $1) RETURNING id", two);

        app.Runtime.Do = async (turn, ct) => {
            if (turn.Message.Contains("Mail."))
                await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"1"}""", ct);
            return "Done.";
        };
        await app.DrainAsync();

        (await app.Host.ScalarAsync<Guid[]>("SELECT chain FROM elarion_agent_tasks WHERE service_account_id = $1", two)).Should().Equal(two);
    }

    [Fact]
    public async Task An_operation_runs_in_the_trace_of_its_task_whichever_thread_the_runtime_calls_on() {
        using var spans = new ActivityCollector(AgentTaskTelemetry.ActivitySourceName);
        await using var app = await AppAsync();
        await app.AgentAsync("Draft.", ReadMail, Write);
        app.Runtime.Do = static async (turn, ct) => {
            Task<AgentToolReply> call;
            using (ExecutionContext.SuppressFlow())
                call = Task.Run(() => TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"x"}""", ct), ct);
            await call;
            return "Done.";
        };
        using var request = new Activity("request").Start();
        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        request.Stop();

        await app.DrainAsync();

        app.State.Traces.Should().Equal(task.ToString("N"));
        var span = spans.Activities.Should().ContainSingle(span => span.TraceId.ToHexString() == task.ToString("N")).Subject;
        span.OperationName.Should().Be("agent task");
        span.Links.Should().ContainSingle().Which.Context.TraceId.Should().Be(request.TraceId);
    }

    [Fact]
    public async Task More_tasks_than_an_agent_may_start_wait_each_for_the_place_that_comes_free_for_it() {
        await using var app = await AppAsync(new IndependentAgentLimits { TasksPerDay = 2 });
        await app.AgentAsync("Look.", ReadMail);
        var start = app.Clock.GetUtcNow();
        await app.AnnounceAsync("1", "Mail.");
        await app.DrainAsync();
        app.Clock.Advance(TimeSpan.FromHours(1));
        await app.AnnounceAsync("2", "Mail.");
        await app.DrainAsync();

        var third = (await app.AnnounceAsync("3", "Mail.")).Tasks[0].TaskId;
        await app.DrainAsync();
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var fourth = (await app.AnnounceAsync("4", "Mail.")).Tasks[0].TaskId;
        await app.DrainAsync();

        (await WaitOfAsync(app, third)).Should().Be(("tasks_per_day", start.AddDays(1)));
        (await WaitOfAsync(app, fourth)).Should().Be(("tasks_per_day", start.AddHours(25)));
        app.Clock.Advance(start.AddDays(1) - app.Clock.GetUtcNow());
        await app.DrainAsync();
        (await app.StateOfAsync(third)).Should().Be("completed");
        (await app.StateOfAsync(fourth)).Should().Be("waiting");
        app.Clock.Advance(TimeSpan.FromHours(1));
        await app.DrainAsync();
        (await app.StateOfAsync(fourth)).Should().Be("completed");
    }

    [Fact]
    public async Task One_key_does_not_take_all_the_tasks_of_an_agent() {
        await using var app = await AppAsync(new IndependentAgentLimits { TasksPerKeyAndDay = 1 });
        await app.AgentAsync("Look.", ReadMail);
        var start = app.Clock.GetUtcNow();
        await app.AnnounceAsync("k", "First.");
        await app.DrainAsync();

        var again = (await app.AnnounceAsync("k", "Second.")).Tasks[0].TaskId;
        var other = (await app.AnnounceAsync("other", "Mail.")).Tasks[0].TaskId;
        await app.DrainAsync();

        (await WaitOfAsync(app, again)).Should().Be(("tasks_per_key", start.AddDays(1)));
        (await app.StateOfAsync(other)).Should().Be("completed");
        (await app.AnnounceAsync("k", "Third.")).Tasks[0].Should().Be(new AnnouncedAgentTask(
            (await app.AnnounceAsync("k", "Fourth.")).Tasks[0].ServiceAccountId, again, false));
    }

    [Fact]
    public async Task Two_nodes_that_start_at_once_do_not_take_one_place_twice() {
        await using var app = await AppAsync(new IndependentAgentLimits { TasksPerDay = 1 });
        await using var peer = new IndependentAgentApp(fixture.CreatePeer(app.Host,
            services => services.AddSingleton<TimeProvider>(app.Clock)), app.Clock) { Limits = new IndependentAgentLimits { TasksPerDay = 1 } };
        await app.AgentAsync("Look.", ReadMail);
        for (var key = 1; key <= 6; key++) await app.AnnounceAsync($"{key}", "Mail.");

        await Task.WhenAll(app.DrainAsync(), peer.DrainAsync());

        (app.Runtime.Turns.Count + peer.Runtime.Turns.Count).Should().Be(1);
        (await app.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_agent_tasks WHERE waits_for = 'tasks_per_day'")).Should().Be(5);
    }

    [Fact]
    public async Task A_task_that_uses_too_many_tokens_ends_and_is_not_tried_again() {
        await using var app = await AppAsync(new IndependentAgentLimits { TokensPerTask = 100 });
        await app.AgentAsync("Look.", ReadMail);
        app.Runtime.Do = static async (turn, ct) => {
            turn.Emit(new AgentUsage { Model = "scripted", InputTokens = 60, OutputTokens = 20 });
            await TaskRuntime.CallAsync(turn, "inbox_get", """{"id":"1"}""", ct);
            turn.Emit(new AgentUsage { Model = "scripted", InputTokens = 60, OutputTokens = 20 });
            await Task.Delay(Timeout.Infinite, ct);
            return "Never.";
        };

        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        await app.DrainAsync();

        (await EndOfAsync(app, task)).Should().Be("failed agents.token_limit 120 40");
        app.Runtime.Turns.Should().ContainSingle();
    }

    [Fact]
    public async Task A_task_that_runs_too_long_ends_and_begins_no_further_call() {
        await using var app = await AppAsync(new IndependentAgentLimits { TimePerTask = TimeSpan.FromMinutes(5) });
        await app.AgentAsync("Draft.", ReadMail, Write);
        app.Runtime.Do = async (turn, ct) => {
            app.Clock.Advance(TimeSpan.FromMinutes(5));
            await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"x"}""", CancellationToken.None);
            await Task.Delay(Timeout.Infinite, ct);
            return "Never.";
        };

        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        await app.DrainAsync();

        (await EndOfAsync(app, task)).Should().Be("failed agents.time_limit 0 0");
        app.State.Drafts.Should().BeEmpty();
    }

    [Fact]
    public async Task The_attempts_of_a_task_share_its_limits() {
        await using var app = await AppAsync(new IndependentAgentLimits { TokensPerTask = 100 });
        await app.AgentAsync("Look.", ReadMail);
        app.Runtime.Do = static (turn, _) => {
            turn.Emit(new AgentUsage { Model = "scripted", InputTokens = 40, OutputTokens = 20 });
            throw new InvalidOperationException("The endpoint is away.");
        };

        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        await app.DrainAsync();
        (await app.StateOfAsync(task)).Should().Be("running");
        app.Clock.Advance(TimeSpan.FromSeconds(30));
        await app.DrainAsync();

        (await EndOfAsync(app, task)).Should().Be("failed agents.token_limit 80 40");
        app.Runtime.Turns.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_task_that_does_not_start_in_time_expires() {
        await using var app = await AppAsync(new IndependentAgentLimits { TasksPerKeyAndDay = 1, ExpireAfter = TimeSpan.FromHours(2) });
        await app.AgentAsync("Look.", ReadMail);
        await app.AnnounceAsync("k", "First.");
        await app.DrainAsync();
        var late = (await app.AnnounceAsync("k", "Second.")).Tasks[0].TaskId;
        await app.DrainAsync();

        app.Clock.Advance(TimeSpan.FromHours(2));
        await app.DrainAsync();

        (await app.StateOfAsync(late)).Should().Be("expired", "its message came for the expiry, which is before the place comes free");
        app.State.Ended.Last().State.Should().Be(AgentTaskState.Expired);
        app.Runtime.Turns.Should().ContainSingle();
    }

    [Fact]
    public async Task The_upkeep_deletes_what_a_dead_process_left_and_ended_tasks_past_their_time() {
        await using var app = await AppAsync();
        await app.AgentAsync("Look.", ReadMail);
        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        await app.DrainAsync();
        var sessions = app.Host.Services.GetRequiredService<IAgentSessionStore>();
        var id = AgentTaskConversations.IdOf(task, 1);
        await sessions.CreateAsync(new AgentSession { Id = id, OwnerId = "x", Agent = "x", CreatedAt = app.Clock.GetUtcNow() }, Ct);
        await app.Host.ScalarAsync<Guid>("UPDATE elarion_agent_tasks SET session_id = $2 WHERE id = $1 RETURNING id", task, id);

        app.Clock.Advance(TimeSpan.FromDays(29));
        await UpkeepAsync(app);
        (await sessions.FindAsync(id, Ct)).Should().BeNull();
        (await app.StateOfAsync(task)).Should().Be("completed");

        app.Clock.Advance(TimeSpan.FromDays(2));
        await UpkeepAsync(app);
        (await app.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_agent_tasks")).Should().Be(0);
    }

    [Fact]
    public async Task The_upkeep_deletes_the_purpose_of_an_account_that_is_gone_once_its_tasks_ended() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Look.", ReadMail);
        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        await app.InAsync(async services => await services.GetRequiredService<IServiceAccounts>().DeleteAsync(agent, Ct));

        await UpkeepAsync(app);
        (await app.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_independent_agents")).Should().Be(1);
        await app.DrainAsync();
        await UpkeepAsync(app);

        (await app.StateOfAsync(task)).Should().Be("cancelled");
        (await app.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_independent_agents")).Should().Be(0);
    }

    [Fact]
    public async Task The_upkeep_makes_a_task_go_on_that_lost_its_message() {
        await using var app = await AppAsync();
        await app.AgentAsync("Look.", ReadMail);
        var task = (await app.AnnounceAsync("k", "Mail.")).Tasks[0].TaskId;
        await app.Host.ScalarAsync<object>("DELETE FROM elarion_queue_messages RETURNING id");

        app.Clock.Advance(TimeSpan.FromMinutes(61));
        await UpkeepAsync(app);
        await app.DrainAsync();

        (await app.StateOfAsync(task)).Should().Be("completed");
    }

    [Fact]
    public void A_limit_of_nothing_refuses_the_start() {
        var options = new AgentsOptions();
        new AgentsBuilder(options).IndependentAgents(static independent =>
            independent.Module("Mail").Limits(new IndependentAgentLimits { TasksPerDay = 0 }));

        options.Independent!.Mistakes.Should().ContainSingle().Which.Should().Contain("more than zero");
    }

    private static Task UpkeepAsync(IndependentAgentApp app) => app.Host.Services.GetRequiredService<AgentTaskUpkeep>().RunAsync(Ct);

    private static async Task<(string, DateTimeOffset)> WaitOfAsync(IndependentAgentApp app, Guid task) {
        return (await app.Host.ScalarAsync<string>("SELECT waits_for FROM elarion_agent_tasks WHERE id = $1", task),
            await app.Host.ScalarAsync<DateTime>("SELECT waits_until FROM elarion_agent_tasks WHERE id = $1", task));
    }

    private static Task<string> EndOfAsync(IndependentAgentApp app, Guid task) {
        return app.Host.ScalarAsync<string>("SELECT state || ' ' || error_code || ' ' || input_tokens || ' ' || output_tokens "
            + "FROM elarion_agent_tasks WHERE id = $1", task);
    }
}
