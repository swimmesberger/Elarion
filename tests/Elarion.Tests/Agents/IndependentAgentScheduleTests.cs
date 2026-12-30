using AwesomeAssertions;
using Elarion.Agents;
using Elarion.Agents.Independent;
using Elarion.AppPasswords;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static Elarion.Tests.Agents.IndependentAgentFixture;

namespace Elarion.Tests.Agents;

/// <summary>Independent agents that wake by the clock, and one that a person runs (spec 0167, FR-020 to FR-023).</summary>
[Trait("Category", "Integration")]
public sealed class IndependentAgentScheduleTests(IndependentAgentFixture fixture) : IClassFixture<IndependentAgentFixture> {
    private static readonly DateTimeOffset Morning = new(2026, 6, 1, 7, 0, 0, TimeSpan.Zero);
    private static readonly AgentSchedule Daily = new("0 8 * * *", "UTC");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<IndependentAgentApp> AppAsync() {
        var clock = new FakeTimeProvider(Morning);
        return new IndependentAgentApp(await fixture.CreateHostAsync(StoreHost.Sql,
            services => services.AddSingleton<TimeProvider>(clock)), clock);
    }

    private static async Task<Guid> ScheduledAsync(IndependentAgentApp app, AgentSchedule? schedule = null) {
        // It hears no occasion: the clock asks for no permission of one.
        var agent = await app.AgentAsync("Tidy up.");
        (await SetAsync(app, agent, 1, schedule ?? Daily)).IsSuccess.Should().BeTrue();
        return agent;
    }

    private static Task<Elarion.Abstractions.Result<IndependentAgent>> SetAsync(IndependentAgentApp app, Guid agent, long version,
        AgentSchedule? schedule) {
        return app.AgentsAsync(agents => agents.SetPurposeAsync(agent, version,
            new AgentPurpose { Instructions = "Tidy up.", Schedule = schedule }, Ct));
    }

    private static async Task AtAsync(IndependentAgentApp app, DateTimeOffset time) {
        app.Clock.SetUtcNow(time);
        await app.DrainAsync();
    }

    private static Task<long> TasksAsync(IndependentAgentApp app) => app.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_agent_tasks");

    private static async Task<DateTimeOffset?> NextAsync(IndependentAgentApp app, Guid agent) {
        return (await app.InAsync(async services => await services.GetRequiredService<IndependentAgents>().FindAsync(agent, Ct)))!.NextRunAt;
    }

    [Fact]
    public async Task Each_time_gives_one_task_that_knows_when_the_last_one_ran() {
        await using var app = await AppAsync();
        var agent = await ScheduledAsync(app);
        await app.DrainAsync();
        app.Runtime.Turns.Should().BeEmpty("the time has not come");
        (await NextAsync(app, agent)).Should().Be(Morning.AddHours(1));

        await AtAsync(app, Morning.AddHours(1));
        await AtAsync(app, Morning.AddHours(25));

        app.Runtime.Turns.Select(static turn => turn.Message).Should().SatisfyRespectively(
            static first => first.Should().Contain("for the first time"),
            static second => second.Should().Contain("you started at 2026-06-01 08:00:00Z"));
        (await NextAsync(app, agent)).Should().Be(Morning.AddHours(49));
    }

    [Fact]
    public async Task Two_nodes_give_one_task_for_one_time() {
        await using var app = await AppAsync();
        await using var peer = new IndependentAgentApp(fixture.CreatePeer(app.Host,
            services => services.AddSingleton<TimeProvider>(app.Clock)), app.Clock);
        await ScheduledAsync(app);
        app.Clock.Advance(TimeSpan.FromHours(1));

        await Task.WhenAll(app.DrainAsync(), peer.DrainAsync());

        (await TasksAsync(app)).Should().Be(1);
        (app.Runtime.Turns.Count + peer.Runtime.Turns.Count).Should().Be(1);
    }

    [Fact]
    public async Task A_week_without_a_node_gives_one_task() {
        await using var app = await AppAsync();
        var agent = await ScheduledAsync(app);

        await AtAsync(app, Morning.AddDays(7).AddHours(3));

        (await TasksAsync(app)).Should().Be(1);
        (await NextAsync(app, agent)).Should().Be(Morning.AddDays(8).AddHours(1));
    }

    [Fact]
    public async Task Times_while_the_agent_is_off_give_no_task_then_or_later() {
        await using var app = await AppAsync();
        var agent = await ScheduledAsync(app);
        await app.AgentsAsync(agents => agents.TurnOffAsync(agent, Ct));
        (await NextAsync(app, agent)).Should().BeNull();

        await AtAsync(app, Morning.AddHours(2));
        await app.AgentsAsync(agents => agents.TurnOnAsync(agent, Ct));
        await app.DrainAsync();

        (await TasksAsync(app)).Should().Be(0);
        (await NextAsync(app, agent)).Should().Be(Morning.AddHours(25));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Times_while_the_account_cannot_act_or_the_configuration_says_no_give_no_task(bool account) {
        await using var app = await AppAsync();
        var agent = await ScheduledAsync(app);
        var configuration = app.Host.Services.GetRequiredService<IConfiguration>();
        if (account) await app.InAsync(async services => await services.GetRequiredService<IServiceAccounts>().DisableAsync(agent, Ct));
        else configuration[IndependentAgentsOptions.EnabledKey] = "false";

        await AtAsync(app, Morning.AddHours(1));
        if (account) await app.InAsync(async services => await services.GetRequiredService<IServiceAccounts>().EnableAsync(agent, Ct));
        else configuration[IndependentAgentsOptions.EnabledKey] = null;
        await app.DrainAsync();
        (await TasksAsync(app)).Should().Be(0);

        await AtAsync(app, Morning.AddHours(25));
        (await TasksAsync(app)).Should().Be(1, "the schedule went on");
    }

    [Fact]
    public async Task While_a_task_of_the_schedule_waits_no_second_one_is_made() {
        await using var app = await AppAsync();
        app.Limits = new IndependentAgentLimits { TasksPerDay = 1 };
        await ScheduledAsync(app, new AgentSchedule("0 * * * *", "UTC"));

        for (var hour = 1; hour <= 5; hour++) await AtAsync(app, Morning.AddHours(hour));

        (await TasksAsync(app)).Should().Be(2, "one ran and one waits for the limit");
        app.Runtime.Turns.Should().ContainSingle();
    }

    [Fact]
    public async Task Another_schedule_counts_from_the_moment_it_is_saved_earlier_and_later() {
        await using var app = await AppAsync();
        var agent = await ScheduledAsync(app);

        await SetAsync(app, agent, 2, new AgentSchedule("30 7 * * *", "UTC"));
        await AtAsync(app, Morning.AddMinutes(30));
        (await TasksAsync(app)).Should().Be(1);

        await SetAsync(app, agent, 3, new AgentSchedule("0 20 * * *", "UTC"));
        await AtAsync(app, Morning.AddDays(1).AddMinutes(30).AddHours(-1));
        (await TasksAsync(app)).Should().Be(2, "at 20:00, and not at the time of the schedule before");

        await SetAsync(app, agent, 4, null);
        await AtAsync(app, Morning.AddDays(9));
        (await TasksAsync(app)).Should().Be(2);
    }

    [Fact]
    public async Task The_upkeep_sends_the_message_of_a_schedule_that_lost_it() {
        await using var app = await AppAsync();
        await ScheduledAsync(app);
        await app.Host.ScalarAsync<object>("DELETE FROM elarion_queue_messages RETURNING id");

        await app.Host.Services.GetRequiredService<AgentTaskUpkeep>().RunAsync(Ct);
        await app.DrainAsync();
        (await TasksAsync(app)).Should().Be(0);
        await AtAsync(app, Morning.AddHours(1));

        (await TasksAsync(app)).Should().Be(1);
    }

    [Fact]
    public async Task A_person_runs_an_agent_also_while_a_task_of_its_schedule_waits_and_the_schedule_stays() {
        await using var app = await AppAsync();
        var agent = await ScheduledAsync(app);
        app.Clock.Advance(TimeSpan.FromHours(1));
        var ran = Guid.Empty;
        app.Runtime.Do = async (_, _) => {
            if (ran == Guid.Empty) {
                ran = (await app.RunNowFromOutsideAsync(agent)).Value;
                await app.DrainAsync();
                (await app.StateOfAsync(ran)).Should().Be("waiting", "another task without a key runs");
            }

            return "Done.";
        };

        await app.DrainAsync();

        (await app.StateOfAsync(ran)).Should().Be("completed");
        (await TasksAsync(app)).Should().Be(2);
        (await NextAsync(app, agent)).Should().Be(Morning.AddHours(25));
        (await app.Host.ScalarAsync<string>("SELECT woken_by FROM elarion_agent_tasks WHERE id = $1", ran)).Should().Be("person");
    }

    [Fact]
    public async Task An_agent_that_is_off_is_not_run_and_none_runs_itself() {
        await using var app = await AppAsync();
        var agent = await ScheduledAsync(app);
        string? own = null;
        app.Runtime.Do = async (_, _) => {
            own = (await app.RunNowAsync(agent)).Error?.Code;
            return "Done.";
        };
        await app.RunNowAsync(agent);
        await app.DrainAsync();
        await app.AgentsAsync(agents => agents.TurnOffAsync(agent, Ct));

        own.Should().Be(IndependentAgentErrorCodes.CausedByItself);
        (await app.RunNowAsync(agent)).Error!.Code.Should().Be(IndependentAgentErrorCodes.Off);
        (await app.RunNowAsync(Guid.CreateVersion7())).Error!.Code.Should().Be(IndependentAgentErrorCodes.NotFound);
    }

    [Fact]
    public async Task A_wrong_schedule_is_refused_with_the_reason() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Tidy up.");

        var error = (await SetAsync(app, agent, 1, new AgentSchedule("*/5 * * * *", "UTC"))).Error!;

        error.Kind.Should().Be(Elarion.Abstractions.ErrorKind.Validation);
        error.Message.Should().Contain("15 minutes apart");
    }
}

/// <summary>Which schedules an agent can have, and when they come.</summary>
public sealed class AgentScheduleTests {
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 7, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("0 8 * * *")]
    [InlineData("*/15 * * * *")]
    [InlineData("0 8,20 * * MON-FRI")]
    [InlineData("0 6 29 2 *")]
    [InlineData("45 23 * * *")]
    [InlineData("0 0 1 1 *")]
    public void These_can_be_used(string cron) {
        new AgentSchedule(cron, "Europe/Vienna").Check(Now).Should().BeNull();
    }

    [Theory]
    [InlineData("", "UTC", "five fields")]
    [InlineData("0 0 8 * * *", "UTC", "five fields")]
    [InlineData("0 25 * * *", "UTC", "outside the range")]
    [InlineData("0 8 30 2 *", "UTC", "does not come")]
    [InlineData("0 8 * * *", "Europe/Atlantis", "no time zone")]
    [InlineData("* * * * *", "UTC", "at 00:00 and at 00:01")]
    [InlineData("0,10 8 * * *", "UTC", "at 08:00 and at 08:10")]
    [InlineData("0,50 0,23 * * *", "UTC", "at 23:50 and at 00:00")]
    [InlineData("0,50 0,23 * * MON", "UTC", "at 23:50 and at 00:00")]
    [InlineData("*/45 * * * *", "UTC", null)]
    [InlineData("*/50 * * * *", "UTC", "at 00:50 and at 01:00")]
    public void These_say_why_not(string cron, string zone, string? reason) {
        if (reason is null) new AgentSchedule(cron, zone).Check(Now).Should().BeNull();
        else new AgentSchedule(cron, zone).Check(Now).Should().Contain(reason);
    }

    [Theory]
    // The clock goes from 02:00 to 03:00, and in October from 03:00 back to 02:00.
    [InlineData("2027-03-27T12:00:00Z", "2027-03-28T01:00:00Z")]
    [InlineData("2027-03-28T01:00:00Z", "2027-03-29T00:30:00Z")]
    [InlineData("2027-10-30T12:00:00Z", "2027-10-31T01:30:00Z")]
    [InlineData("2027-10-31T01:30:00Z", "2027-11-01T01:30:00Z")]
    public void It_comes_once_on_the_nights_the_clock_changes(string after, string next) {
        new AgentSchedule("30 2 * * *", "Europe/Vienna").NextAfter(DateTimeOffset.Parse(after)).Should().Be(DateTimeOffset.Parse(next));
    }
}
