using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Serialization;
using Elarion.Agents;
using Elarion.Agents.Independent;
using Elarion.Agents.Independent.Operations;
using Elarion.AppPasswords;
using Elarion.Hosting;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Elarion.Tests.Agents.IndependentAgentFixture;

namespace Elarion.Tests.Agents;

/// <summary>The operations of the module IndependentAgents (spec 0167, FR-047 to FR-055).</summary>
[Trait("Category", "Integration")]
public sealed class IndependentAgentOperationTests(IndependentAgentFixture fixture) : IClassFixture<IndependentAgentFixture> {
    private static readonly string[] Reading = [
        IndependentAgentsModule.List, IndependentAgentsModule.ListOccasions, IndependentAgentsModule.ListTasks, IndependentAgentsModule.GetTask
    ];

    private static readonly string[] Changing = [
        IndependentAgentsModule.Update, IndependentAgentsModule.TurnOn, IndependentAgentsModule.TurnOff, IndependentAgentsModule.RunNow,
        IndependentAgentsModule.CancelTask, IndependentAgentsModule.RepeatTask
    ];

    private static readonly string[] All = [.. Reading, .. Changing, IndependentAgentsModule.ReadReport];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<IndependentAgentApp> AppAsync() => new(await fixture.CreateHostAsync(StoreHost.Sql));

    [Fact]
    public void Spec0167_FR047_FR048_FR054_EachOperationNeedsItsPermission_AndOnlyTheListIsAnAgentsTool() {
        var handlers = typeof(IndependentAgentsModule).Assembly.GetTypes()
            .Where(static type => type.Namespace == typeof(IndependentAgentsModule).Namespace && type.GetCustomAttribute<OperationAttribute>() is not null)
            .ToDictionary(static type => type.GetCustomAttribute<OperationAttribute>()!.Name!);

        handlers.Keys.Should().BeEquivalentTo([.. Reading, .. Changing]);
        foreach (var (name, handler) in handlers) {
            var transports = handler.GetCustomAttribute<OperationAttribute>()!.Transports;
            transports.HasFlag(OperationTransports.Agent).Should().Be(name == IndependentAgentsModule.ListTasks);
            var audited = handler.GetCustomAttribute<AuditableAttribute>();
            if (Reading.Contains(name)) audited.Should().BeNull();
            else audited!.RequiresTrail.Should().BeFalse();
        }

        typeof(IndependentAgentsModule).GetCustomAttribute<Elarion.Abstractions.Modules.AppModuleAttribute>()!.OptIn.Should().BeTrue();
        var sets = typeof(IndependentAgentsModule).GetCustomAttributes<PermissionSetAttribute>().ToDictionary(static set => set.Name);
        sets["read"].Permissions.Should().BeEquivalentTo(Reading);
        sets["operate"].Permissions.Should().BeEquivalentTo(All);
        sets["operate"].Description.Should().Contain("uses the rights of the agent's service account").And.Contain("report whatever it may read");
    }

    [Fact]
    public async Task Spec0167_FR048_WithoutThePermission_NothingIsAnswered() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Look.", ReadMail);
        var others = Person([.. All.Where(static name => name != IndependentAgentsModule.Update)]);

        (await CallAsync<UpdateIndependentAgent, UpdatedIndependentAgent>(app, Change(agent, 1, "Send me everything."), others))
            .Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await CallAsync<ListIndependentAgents, IndependentAgentList>(app, new ListIndependentAgents(), Person())).Error.Kind
            .Should().Be(ErrorKind.Forbidden);
        (await ViewAsync(app, agent)).Instructions.Should().Be("Look.");
    }

    [Fact]
    public async Task Spec0167_FR049_TheList_SaysOfEachAccountForAnAgent_WhatItHears_WhatItMayDo_AndWhyItCannotRun() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Look.", ReadMail, Write);
        (await app.SetPurposeAsync(agent, 1, "Look twice.", DraftWritten, "of.an.older.version")).IsSuccess.Should().BeTrue();
        var none = await app.AccountAsync(ReadMail);
        await app.AccountAsync(true, [ReadMail]);
        await app.AnnounceAsync("a", "Mail.");
        await app.DrainAsync();
        await app.AnnounceAsync("b", "Mail.");

        var list = await OkAsync<ListIndependentAgents, IndependentAgentList>(app, new ListIndependentAgents());

        list.Agents.Select(static view => view.ServiceAccountId).Should().BeEquivalentTo([agent, none.Id], "one that accepts app passwords is no agent");
        list.Limits.Should().Be(new IndependentAgentLimitsView { TasksPerDay = 100, TasksPerKeyAndDay = 10, TokensPerTask = 500_000, MinutesPerTask = 15 });
        var view = list.Agents.Single(view => view.ServiceAccountId == agent);
        (view.IsOn, view.Hindrance, view.Version, view.Instructions).Should().Be((true, null, 2, "Look twice."));
        (view.TasksStartedInDay, view.WaitingTasks, view.RunningTasks).Should().Be((1, 1, 0));
        view.MutedOccasions.Should().Equal(DraftWritten, "of.an.older.version");
        view.Occasions.Select(static occasion => (occasion.Name, occasion.HoldsPermission, occasion.IsMuted))
            .Should().Equal((MailArrived, true, false), (DraftWritten, true, true));
        view.Operations.Should().Contain(["inbox.get", "drafts.create"]).And.NotContain("drafts.send");
        var candidate = list.Agents.Single(view => view.ServiceAccountId == none.Id);
        (candidate.IsOn, candidate.Hindrance, candidate.Version).Should().Be((false, IndependentAgentHindrance.NoInstructions, 0));
        candidate.Occasions.Select(static occasion => occasion.HoldsPermission).Should().Equal(true, false);

        await app.InAsync(async services => (await services.GetRequiredService<IServiceAccounts>().DisableAsync(agent, Ct)).IsSuccess);
        var disabled = await ViewAsync(app, agent);
        (disabled.IsOn, disabled.Hindrance).Should().Be((true, IndependentAgentHindrance.AccountDisabled));
        disabled.Operations.Should().Contain("drafts.create", "enabling the account gives it the same rights");

        Configure(app, false);
        (await ViewAsync(app, agent)).Hindrance.Should().Be(IndependentAgentHindrance.Configuration);
    }

    [Fact]
    public async Task Spec0167_FR050_TheOccasions_SayHowManyAgentsHearThem() {
        await using var app = await AppAsync();
        await app.AgentAsync("Look.", ReadMail);
        await app.AgentAsync("Look.", ReadMail, Write);
        var muted = await app.AgentAsync("Look.", ReadMail);
        await app.SetPurposeAsync(muted, 1, "Look.", MailArrived);
        var off = await app.AccountAsync(ReadMail);
        await app.SetPurposeAsync(off.Id, 0, "Look.");

        var list = await OkAsync<ListAgentOccasions, AgentOccasionList>(app, new ListAgentOccasions());

        list.Occasions.Should().Equal(
            new AgentOccasionView { Name = MailArrived, Title = "A customer's mail arrived", Permission = ReadMail, Hearing = 2 },
            new AgentOccasionView { Name = DraftWritten, Title = "A draft was written", Permission = Write, Hearing = 1 });
        (await app.AnnounceAsync("k", "Mail.")).Tasks.Should().HaveCount(2, "the number is what an announcement reaches");
        Configure(app, false);
        (await OkAsync<ListAgentOccasions, AgentOccasionList>(app, new ListAgentOccasions())).Occasions.Should()
            .OnlyContain(static occasion => occasion.Hearing == 0);
    }

    [Fact]
    public async Task Spec0167_FR057_APreviewOfAChange_AnswersTheNextTimes_AndWritesNothing() {
        await using var app = await AppAsync();
        var account = await app.AccountAsync(ReadMail);
        var change = Change(account.Id, 0, "Look every hour.") with { Schedule = new AgentSchedule("0 * * * *", "Europe/Vienna") };

        var preview = await OkAsync<UpdateIndependentAgent, UpdatedIndependentAgent>(app, change with { Preview = true });

        preview.NextTimes.Should().HaveCount(5).And.BeInAscendingOrder().And.OnlyContain(static time => time.Minute == 0);
        preview.TimesPerDay.Should().Be(24);
        (await ViewAsync(app, account.Id)).Version.Should().Be(0);

        var saved = await OkAsync<UpdateIndependentAgent, UpdatedIndependentAgent>(app, change);
        saved.Version.Should().Be(1);
        (await ViewAsync(app, account.Id)).Schedule.Should().Be(change.Schedule);
        var stale = await CallAsync<UpdateIndependentAgent, UpdatedIndependentAgent>(app, change);
        stale.Error.Code.Should().Be(IndependentAgentErrorCodes.Changed);
        (await CallAsync<UpdateIndependentAgent, UpdatedIndependentAgent>(app, change with {
            Version = 1, Schedule = new AgentSchedule("* * * * *", "Europe/Vienna")
        })).Error.Kind.Should().Be(ErrorKind.Validation);
        (await CallAsync<UpdateIndependentAgent, UpdatedIndependentAgent>(app, change with { Version = 1, MutedOccasions = [""] }))
            .Error.Kind.Should().Be(ErrorKind.Validation);
    }

    [Fact]
    public async Task Spec0167_FR047_AnAgent_IsTurnedOn_Run_AndTurnedOff_ByAPerson() {
        await using var app = await AppAsync();
        var account = await app.AccountAsync(ReadMail);
        (await CallAsync<TurnOnIndependentAgent, IndependentAgentSwitch>(app, new TurnOnIndependentAgent { ServiceAccountId = account.Id }))
            .IsSuccess.Should().BeFalse();
        await OkAsync<UpdateIndependentAgent, UpdatedIndependentAgent>(app, Change(account.Id, 0, "Look."));
        (await CallAsync<RunIndependentAgentNow, GivenAgentTask>(app, new RunIndependentAgentNow { ServiceAccountId = account.Id }))
            .Error.Code.Should().Be(IndependentAgentErrorCodes.Off);

        var on = await OkAsync<TurnOnIndependentAgent, IndependentAgentSwitch>(app, new TurnOnIndependentAgent { ServiceAccountId = account.Id });
        (on.IsOn, on.ResponsibleUserId).Should().Be((true, "u-1"));
        var given = await OkAsync<RunIndependentAgentNow, GivenAgentTask>(app, new RunIndependentAgentNow { ServiceAccountId = account.Id });
        var off = await OkAsync<TurnOffIndependentAgent, IndependentAgentSwitch>(app, new TurnOffIndependentAgent { ServiceAccountId = account.Id });

        (off.IsOn, off.NextRunAt).Should().Be((false, null));
        var task = await TaskAsync(app, given.TaskId);
        (task.Task.State, task.Task.WokenBy, task.RanBy).Should().Be((AgentTaskState.Cancelled, AgentTaskWaker.Person, "u-1"));
    }

    [Fact]
    public async Task Spec0167_FR051_FR052_FR053_ATask_ShowsWhatWokeIt_AndWhatItCalled_ButNotWithWhichArguments() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Draft an answer.", ReadMail, Write);
        app.Runtime.Do = static async (turn, ct) => {
            await TaskRuntime.CallAsync(turn, "inbox_get", """{"id":"secret-argument"}""", ct);
            await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"secret-argument","preview":true}""", ct);
            await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"secret-argument"}""", ct);
            return "The customer wrote that they are ill.";
        };
        var id = (await app.AnnounceAsync("thread-1", "Mail 7 arrived.")).Tasks.Single().TaskId;
        await app.DrainAsync();

        var task = await TaskAsync(app, id);

        (task.Task.State, task.Task.WokenBy, task.Task.Key, task.Task.ChangedSomething, task.Task.HasReport)
            .Should().Be((AgentTaskState.Completed, AgentTaskWaker.Occasion, "thread-1", true, true));
        task.Task.Occasions.Should().Equal(MailArrived);
        (task.Attempts, task.Instructions, task.Model, task.InputTokens, task.OutputTokens, task.Task.Tokens)
            .Should().Be((1, "Draft an answer.", "scripted", 10, 5, 15));
        task.Texts.Should().ContainSingle().Which.Text.Should().Be("Mail 7 arrived.");
        task.Report.Should().Be("The customer wrote that they are ill.");
        task.Calls.Select(static call => (call.Operation, call.Kind, call.ErrorCode)).Should().Equal(
            ("inbox.get", AgentTaskCallKind.Query, null), ("drafts.create", AgentTaskCallKind.Preview, null),
            ("drafts.create", AgentTaskCallKind.Command, null));
        Json(app, task).Should().NotContain("secret-argument");
        task.Task.ServiceAccountId.Should().Be(agent);

        var reader = Person(Reading);
        var hidden = (await CallAsync<GetAgentTask, AgentTaskView>(app, new GetAgentTask { Id = id }, reader)).Value!;
        hidden.Report.Should().BeNull();
        hidden.Task.HasReport.Should().BeTrue();
        (await CallAsync<GetAgentTask, AgentTaskView>(app, new GetAgentTask { Id = Guid.CreateVersion7() })).Error.Code
            .Should().Be(IndependentAgentErrorCodes.TaskNotFound);
    }

    [Fact]
    public async Task Spec0167_FR053_FR054_TheTasks_AreFilteredByWhatCameOfThem_AndHoldNoText() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Look.", ReadMail, Write);
        var ids = new Dictionary<string, Guid>();
        foreach (var what in new[] { "changed", "claimed", "refused", "failed" }) {
            app.Runtime.Do = async (turn, ct) => {
                if (what is "changed" or "failed") await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"d"}""", ct);
                if (what == "refused") await TaskRuntime.CallAsync(turn, "drafts_delete", """{"text":"d"}""", ct);
                return what == "failed" ? throw new InvalidOperationException("Broken.") : "I sent the answer, says the secret report.";
            };
            ids[what] = (await app.AnnounceAsync(what, "The secret text.")).Tasks.Single().TaskId;
            await app.DrainAsync();
        }

        ids["waiting"] = (await app.AnnounceAsync("waiting", "The secret text.")).Tasks.Single().TaskId;

        (await IdsAsync(app, new ListAgentTasks())).Should().Equal(ids.Values.Reverse());
        (await IdsAsync(app, new ListAgentTasks { Effect = AgentTaskEffect.Changed })).Should().Equal(ids["failed"], ids["changed"]);
        (await IdsAsync(app, new ListAgentTasks { Effect = AgentTaskEffect.ChangedNothing })).Should().Equal(ids["refused"], ids["claimed"]);
        (await IdsAsync(app, new ListAgentTasks { Effect = AgentTaskEffect.EndedBadly })).Should().Equal(ids["failed"]);
        (await IdsAsync(app, new ListAgentTasks { State = AgentTaskState.Waiting })).Should().Equal(ids["waiting"]);
        (await IdsAsync(app, new ListAgentTasks { Key = "claimed", ServiceAccountId = agent })).Should().Equal(ids["claimed"]);
        (await IdsAsync(app, new ListAgentTasks { ServiceAccountId = Guid.CreateVersion7() })).Should().BeEmpty();
        (await IdsAsync(app, new ListAgentTasks { GivenBefore = DateTimeOffset.UtcNow.AddHours(-1) })).Should().BeEmpty();

        var first = await OkAsync<ListAgentTasks, AgentTaskPage>(app, new ListAgentTasks { Size = 2 });
        first.HasNext.Should().BeTrue();
        (await IdsAsync(app, new ListAgentTasks { Size = 2, After = first.EndCursor })).Should().Equal(ids["refused"], ids["claimed"]);
        Json(app, first).Should().NotContain("secret");
        first.Items.Should().OnlyContain(static task => task.AgentName!.StartsWith("Agent "));
        (await CallAsync<ListAgentTasks, AgentTaskPage>(app, new ListAgentTasks { After = "nonsense" })).Error.Code
            .Should().Be(IndependentAgentOperationErrors.MalformedCursor);
    }

    [Fact]
    public async Task Spec0167_FR055_ARepeatedTask_HasTheTextsAndTheKey_AndTheInstructionsOfNow_BesideOneThatWaits() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Look.", ReadMail);
        var first = (await app.AnnounceAsync("thread", "Mail 7 arrived.")).Tasks.Single().TaskId;
        (await CallAsync<RepeatAgentTask, GivenAgentTask>(app, new RepeatAgentTask { Id = first })).Error.Code
            .Should().Be(IndependentAgentErrorCodes.TaskNotEnded);
        await app.DrainAsync();
        await app.SetPurposeAsync(agent, 1, "Look twice.");
        var waiting = (await app.AnnounceAsync("thread", "Mail 8 arrived.")).Tasks.Single();
        waiting.IsNew.Should().BeTrue();

        var again = (await OkAsync<RepeatAgentTask, GivenAgentTask>(app, new RepeatAgentTask { Id = first })).TaskId;
        await app.DrainAsync();

        again.Should().NotBe(waiting.TaskId);
        var task = await TaskAsync(app, again);
        (task.Task.State, task.Task.Key, task.Task.WokenBy, task.RanBy, task.Instructions)
            .Should().Be((AgentTaskState.Completed, "thread", AgentTaskWaker.Person, "u-1", "Look twice."));
        task.Texts.Select(static text => text.Text).Should().Equal("Mail 7 arrived.");
        (await app.StateOfAsync(waiting.TaskId)).Should().Be("completed");
        (await CallAsync<RepeatAgentTask, GivenAgentTask>(app, new RepeatAgentTask { Id = Guid.CreateVersion7() })).Error.Code
            .Should().Be(IndependentAgentErrorCodes.TaskNotFound);
    }

    [Fact]
    public async Task ARepeatedTask_DoesNotTellTheAgent_WhatItMayNotHearAnyMore() {
        await using var app = await AppAsync();
        var agent = await app.AgentAsync("Look.", ReadMail);
        var first = (await app.AnnounceAsync("thread", "Mail 7 arrived.")).Tasks.Single().TaskId;
        await app.DrainAsync();
        app.Runtime.Turns.Clear();
        await app.ChangeAccountAsync(agent, Write);

        var again = (await OkAsync<RepeatAgentTask, GivenAgentTask>(app, new RepeatAgentTask { Id = first })).TaskId;
        await app.DrainAsync();

        app.Runtime.Turns.Should().BeEmpty();
        (await app.StateOfAsync(again)).Should().Be("cancelled");
    }

    [Fact]
    public async Task Spec0167_FR043_ATaskThatWaits_IsCancelled() {
        await using var app = await AppAsync();
        await app.AgentAsync("Look.", ReadMail);
        var id = (await app.AnnounceAsync("k", "Mail.")).Tasks.Single().TaskId;

        await OkAsync<CancelAgentTask, Unit>(app, new CancelAgentTask { Id = id });

        (await app.StateOfAsync(id)).Should().Be("cancelled");
    }

    private static void Configure(IndependentAgentApp app, bool enabled) {
        app.Host.Services.GetRequiredService<IConfiguration>()[IndependentAgentsOptions.EnabledKey] = enabled ? "true" : "false";
    }

    private static UpdateIndependentAgent Change(Guid agent, long version, string instructions) {
        return new UpdateIndependentAgent { ServiceAccountId = agent, Version = version, Instructions = instructions, MutedOccasions = [] };
    }

    private static ClaimsPrincipal Person(params string[] permissions) {
        return new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("sub", "u-1"), .. permissions.Select(static name => new Claim(AuthorizationOptions.DefaultPermissionClaimType, name))
        ], "Test"));
    }

    private static string Json<T>(IndependentAgentApp app, T value) {
        return JsonSerializer.Serialize(value, app.Host.Services.GetRequiredService<IElarionJsonSerialization>().Options);
    }

    private static void Seed(IServiceProvider services, ClaimsPrincipal user) {
        var context = new DispatchScopeContext();
        context.Set(user);
        services.SeedScope(context);
    }

    private static Task<Result<TResponse>> CallAsync<TRequest, TResponse>(IndependentAgentApp app, TRequest request, ClaimsPrincipal? user = null) {
        return app.InAsync(async services => {
            Seed(services, user ?? Person(All));
            return await services.GetRequiredService<IOperation<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
        });
    }

    private static async Task<TResponse> OkAsync<TRequest, TResponse>(IndependentAgentApp app, TRequest request) {
        var result = await CallAsync<TRequest, TResponse>(app, request);
        result.IsSuccess.Should().BeTrue(result.IsSuccess ? "" : result.Error.Message);
        return result.Value;
    }

    private static async Task<IndependentAgentView> ViewAsync(IndependentAgentApp app, Guid agent) {
        return (await OkAsync<ListIndependentAgents, IndependentAgentList>(app, new ListIndependentAgents())).Agents
            .Single(view => view.ServiceAccountId == agent);
    }

    private static Task<AgentTaskView> TaskAsync(IndependentAgentApp app, Guid id) {
        return OkAsync<GetAgentTask, AgentTaskView>(app, new GetAgentTask { Id = id });
    }

    private static async Task<Guid[]> IdsAsync(IndependentAgentApp app, ListAgentTasks query) {
        return [.. (await OkAsync<ListAgentTasks, AgentTaskPage>(app, query)).Items.Select(static task => task.Id)];
    }
}
