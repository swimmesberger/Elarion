using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Previews;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Results;
using Elarion.Agents;
using Elarion.Agents.Independent;
using Elarion.Agents.Independent.Operations;
using Elarion.AppPasswords;
using Elarion.Auditing;
using Elarion.Queues;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Agents;

public sealed record GetMail(string Id) : IQuery;

public sealed record MailText(string Text);

public sealed record CreateDraft(string Text, bool Preview = false, string? PreviewFingerprint = null) : IPreviewableRequest;

public sealed record DraftCreated(string Text) : IPreviewOutcome<DraftCreated> {
    public string? PreviewFingerprint { get; init; }

    public DraftCreated WithPreviewFingerprint(string? fingerprint) => this with { PreviewFingerprint = fingerprint };
}

public sealed record SendDraft(string Text) : ICommand;

public sealed record DeleteDraft(string Text) : ICommand, IDecidingRequest {
    public IReadOnlyList<DecisionAnswer>? Decisions { get; init; }
}

public sealed record AskRole : IQuery;

public sealed record AskClaim : IQuery;

public sealed record AskSignedIn : IQuery;

/// <summary>A draft as the application keeps it: who wrote it, and in which task.</summary>
public sealed record StoredDraft(string Text, string Author, Guid? TaskId);

/// <summary>What the handlers of the test application did.</summary>
public sealed class InboxState {
    public ConcurrentQueue<StoredDraft> Drafts { get; } = new();

    public ConcurrentQueue<string> Sent { get; } = new();

    public ConcurrentQueue<DeleteDraft> Deletions { get; } = new();

    public ConcurrentQueue<AgentTaskEnded> Ended { get; } = new();

    /// <summary>The audit records of the drafts that were written.</summary>
    public ConcurrentQueue<AuditRecord> Records { get; } = new();

    /// <summary>Whether writing a draft announces it: not at all, in the operation, or in the handler of a message it sends.</summary>
    public string? Announces { get; set; }

    /// <summary>Told of each draft in the scope of the operation that writes it.</summary>
    public Action<IServiceProvider>? Wrote { get; set; }

    /// <summary>What the last announcement of a draft answered.</summary>
    public OccasionAnnouncement? Announced { get; set; }

    /// <summary>The trace each draft was written in.</summary>
    public ConcurrentQueue<string?> Traces { get; } = new();

    /// <summary>Whether the application's hook on the claims of an account fails.</summary>
    public bool ClaimsFail { get; set; }
}

/// <summary>Gives every service account a claim of the application.</summary>
internal sealed class SalesClaims(InboxState state) : IServiceAccountClaims {
    public ValueTask<IReadOnlyList<Claim>> GetAsync(ServiceAccount account, CancellationToken cancellationToken = default) {
        if (state.ClaimsFail) throw new InvalidOperationException("The directory is away.");
        return ValueTask.FromResult<IReadOnlyList<Claim>>([new Claim("department", "sales")]);
    }
}

/// <summary>Tells of a draft: at once, or from the handler of a message, as a job or a durable event would.</summary>
internal sealed class DraftNews : IQueueHandlerSource {
    private const string Name = "tests.draft_written";

    public IReadOnlyList<QueueHandlerDescriptor> Handlers { get; } = [
        new QueueHandlerDescriptor {
            Name = Name, Queues = ["tests"], KeepDead = false,
            OpenAsync = static (_, messages, _) => new ValueTask<object>(messages[0].Key!),
            DispatchAsync = static async (services, key, ct) => {
                await AnnounceAsync(services, (string)key, ct);
                return null;
            }
        }
    ];

    public static async ValueTask TellAsync(IServiceProvider services, string draft, CancellationToken ct) {
        var state = services.GetRequiredService<InboxState>();
        if (state.Announces == "here") await AnnounceAsync(services, draft, ct);
        else if (state.Announces == "later")
            await services.GetRequiredService<IQueueStore>().EnqueueAsync(new StoredMessage {
                Id = Guid.CreateVersion7(), Name = Name, Key = draft, Body = "{}",
                DueAt = services.GetRequiredService<TimeProvider>().GetUtcNow()
            }, ct);
    }

    private static async ValueTask AnnounceAsync(IServiceProvider services, string draft, CancellationToken ct) {
        services.GetRequiredService<InboxState>().Announced = await services.GetRequiredService<IAgentOccasions>()
            .AnnounceAsync(IndependentAgentFixture.DraftWritten, draft, $"The draft {draft} was written.", ct);
    }
}

/// <summary>Runs an operation behind a rule, and answers the same at its gate, as a generated pipeline does.</summary>
internal sealed class GuardedHandler<TRequest, TValue>(Func<IServiceProvider, bool> rule, IServiceProvider services,
    Func<TRequest, CancellationToken, ValueTask<Result<TValue>>> run) : IHandler<TRequest, Result<TValue>>, IOperationGate where TRequest : notnull {
    public ValueTask<Result<TValue>> HandleAsync(TRequest request, CancellationToken ct) {
        return rule(services) ? run(request, ct) : ValueTask.FromResult<Result<TValue>>(Denied());
    }

    public ValueTask<AppError?> EvaluateAsync(IServiceProvider scope, CancellationToken ct) {
        return ValueTask.FromResult(rule(scope) ? null : Denied());
    }

    private static AppError Denied() => AppError.Forbidden("Access denied.", "forbidden");
}

/// <summary>A runtime whose turn each test writes; it reports 10 tokens in and 5 out.</summary>
public sealed class TaskRuntime : IAgentRuntime {
    public ConcurrentQueue<AgentTurn> Turns { get; } = new();

    public ConcurrentQueue<string> Forgotten { get; } = new();

    /// <summary>What the model does, and the report it ends with.</summary>
    public Func<AgentTurn, CancellationToken, Task<string>> Do { get; set; } = static (_, _) => Task.FromResult("Nothing to do.");

    public async Task RunTurnAsync(AgentTurn turn, CancellationToken ct) {
        Turns.Enqueue(turn);
        var report = await Do(turn, ct);
        ct.ThrowIfCancellationRequested();
        turn.Emit(new AgentUsage { Model = "scripted", InputTokens = 10, OutputTokens = 5 });
        turn.Emit(new AgentTurnEnded { Text = report });
    }

    public ValueTask ForgetSessionAsync(string sessionId, CancellationToken ct) {
        Forgotten.Enqueue(sessionId);
        return ValueTask.CompletedTask;
    }

    private static int _calls;

    public static Task<AgentToolReply> CallAsync(AgentTurn turn, string tool, string arguments, CancellationToken ct) {
        using var document = JsonDocument.Parse(arguments);
        return turn.CallToolAsync(tool, document.RootElement.Clone(), $"call-{Interlocked.Increment(ref _calls)}", ct);
    }
}

public sealed class RecordingEvents(InboxState state) : IIntegrationEventBus {
    public ValueTask PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default) where TEvent : IIntegrationEvent {
        if (@event is AgentTaskEnded ended) state.Ended.Enqueue(ended);
        return ValueTask.CompletedTask;
    }
}

public sealed class IndependentAgentFixture : PostgreSqlStoreFixture {
    public const string MailArrived = "inbox.mailArrived";
    public const string DraftWritten = "drafts.written";
    public const string ReadMail = "inbox.get";
    public const string Write = "drafts.create";
    public const string Send = "drafts.send";

    protected override void AddStore(IServiceCollection services) => AddApplication(services);

    /// <summary>The test application, without its database.</summary>
    internal static void AddApplication(IServiceCollection services) {
        var options = new AgentsOptions();
        options.ModelEndpoint.BaseUrl = new Uri("http://127.0.0.1:9/");
        options.Models["auto"] = new AgentModelLimits { ContextTokens = 150_000, MaxOutputTokens = 4096 };
        new AgentsBuilder(options).IndependentAgents(static independent => independent.Module("Mail")
            .Occasion(MailArrived, "A customer's mail arrived", ReadMail)
            .Occasion(DraftWritten, "A draft was written", Write));

        var mail = new OperationClientMetadata { Module = "Mail" };
        services.AddSingleton(new OperationDispatcher()
            .Map<GetMail, MailText>("inbox.get", client: mail)
            .Map<CreateDraft, DraftCreated>("drafts.create", client: mail)
            .Map<SendDraft, Unit>("drafts.send", client: mail)
            .Map<DeleteDraft, Unit>("drafts.delete", client: mail, errors: [
                new ErrorContract {
                    Code = "drafts.shared", Kind = ErrorKind.DecisionRequired,
                    Decision = new DecisionContract { Options = ["keep", "delete"] }
                }
            ])
            .Map<AskRole, MailText>("rights.role", client: mail)
            .Map<AskClaim, MailText>("rights.claim", client: mail)
            .Map<AskSignedIn, MailText>("rights.signedIn", client: mail)
            .Freeze());
        services.ConfigureElarionJson(static json => json.EnableReflectionFallback = true);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection().Build());
        services.AddElarionClaimsCurrentUser();
        services.AddElarionAuditing();
        services.AddElarionAuthorization();
        services.AddScoped<IServiceAccountClaims, SalesClaims>();
        services.AddSingleton<InboxState>();
        services.AddSingleton<TaskRuntime>();
        services.AddSingleton<IAgentRuntime>(static sp => sp.GetRequiredService<TaskRuntime>());
        services.AddScoped<IIntegrationEventBus, RecordingEvents>();
        services.AddElarionQueues(static queues => queues.RunWorker = false);

        services.AddSingleton<IQueueHandlerSource, DraftNews>();

        Add<GetMail, MailText>(services, ReadMail, static _ => static request => new MailText($"The mail {request.Id}"));
        Add<CreateDraft, DraftCreated>(services, Write, static sp => async (request, ct) => {
            var state = sp.GetRequiredService<InboxState>();
            var user = sp.GetRequiredService<ICurrentUser>();
            if (!request.Preview) state.Drafts.Enqueue(new StoredDraft(request.Text, user.UserId, user.GetAgentTaskId()));
            var audit = sp.GetRequiredService<AuditScope>();
            audit.Begin("drafts.create", "Mail", user.UserId, null);
            state.Records.Enqueue(audit.BuildRecord(AuditOutcome.Succeeded, null));
            state.Traces.Enqueue(System.Diagnostics.Activity.Current?.TraceId.ToHexString());
            state.Wrote?.Invoke(sp);
            if (!request.Preview) await DraftNews.TellAsync(sp, request.Text, ct);
            return new DraftCreated(request.Text);
        });
        Add<SendDraft, Unit>(services, Send, static sp => request => {
            sp.GetRequiredService<InboxState>().Sent.Enqueue(request.Text);
            return Unit.Value;
        });
        Add<DeleteDraft, Unit>(services, Write, static sp => request => {
            sp.GetRequiredService<InboxState>().Deletions.Enqueue(request);
            return request.Decisions is { Count: > 0 }
                ? Unit.Value
                : AppError.DecisionRequired("drafts.shared", "The draft is shared: keep it for the others, or delete it?");
        });
        Ask<AskRole>(services, static user => user.IsInRole("editor"));
        Ask<AskClaim>(services, static user => user.HasClaim("department", "sales"));
        Ask<AskSignedIn>(services, static user => user.IsAuthenticated);
        services.AddElarionAgents(options, Path.GetTempPath());
        services.AddElarionPostgreSqlAgentSessions();
        IndependentAgentsModuleElarionModuleServices.ConfigureDefaultServices(services);
    }

    private static void Ask<TRequest>(IServiceCollection services, Func<ICurrentUser, bool> rule) where TRequest : notnull {
        AddRule<TRequest, MailText>(services, sp => rule(sp.GetRequiredService<ICurrentUser>()),
            static _ => static (_, _) => ValueTask.FromResult<Result<MailText>>(new MailText("Yes")));
    }

    private static void Add<TRequest, TValue>(IServiceCollection services, string permission,
        Func<IServiceProvider, Func<TRequest, Result<TValue>>> run) where TRequest : notnull {
        Add<TRequest, TValue>(services, permission, sp => {
            var ready = run(sp);
            return (request, _) => ValueTask.FromResult(ready(request));
        });
    }

    private static void Add<TRequest, TValue>(IServiceCollection services, string permission,
        Func<IServiceProvider, Func<TRequest, CancellationToken, ValueTask<Result<TValue>>>> run) where TRequest : notnull {
        AddRule(services, sp => sp.GetRequiredService<IPermissionChecker>().Holds(permission), run);
    }

    private static void AddRule<TRequest, TValue>(IServiceCollection services, Func<IServiceProvider, bool> rule,
        Func<IServiceProvider, Func<TRequest, CancellationToken, ValueTask<Result<TValue>>>> run) where TRequest : notnull {
        services.AddScoped(sp => new GuardedHandler<TRequest, TValue>(rule, sp, run(sp)));
        services.AddScoped<IHandler<TRequest, Result<TValue>>>(static sp => sp.GetRequiredService<GuardedHandler<TRequest, TValue>>());
        services.AddKeyedScoped<IOperationGate>(typeof(TRequest), static (sp, _) => sp.GetRequiredService<GuardedHandler<TRequest, TValue>>());
        services.AddWayIn<TRequest, Result<TValue>>();
    }
}

/// <summary>One host of the test application, and what the tests do with it.</summary>
public sealed class IndependentAgentApp(StoreTestHost host, FakeTimeProvider? clock = null) : IAsyncDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public StoreTestHost Host => host;

    public FakeTimeProvider Clock => clock!;

    public IndependentAgentLimits Limits {
        set => host.Services.GetRequiredService<AgentsOptions>().Independent!.Limits = value;
    }

    public InboxState State => host.Services.GetRequiredService<InboxState>();

    public TaskRuntime Runtime => host.Services.GetRequiredService<TaskRuntime>();

    public async Task<T> InAsync<T>(Func<IServiceProvider, Task<T>> work) {
        await using var scope = host.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    public Task<ServiceAccount> AccountAsync(params string[] permissions) => AccountAsync(false, permissions);

    public Task<ServiceAccount> AccountAsync(bool allowsAppPasswords, string[] permissions, params string[] roles) {
        return InAsync(async services => (await services.GetRequiredService<IServiceAccounts>().CreateAsync(new ServiceAccountDetails {
            Name = "Agent " + Guid.CreateVersion7().ToString("N"), Permissions = permissions, Roles = roles, AllowsAppPasswords = allowsAppPasswords
        }, Ct)).Value!);
    }

    /// <summary>An agent that is on, with these permissions.</summary>
    public async Task<Guid> AgentAsync(string instructions, params string[] permissions) {
        var account = await AccountAsync(permissions);
        (await SetPurposeAsync(account.Id, 0, instructions)).IsSuccess.Should().BeTrue();
        (await AgentsAsync(agents => agents.TurnOnAsync(account.Id, Ct))).IsSuccess.Should().BeTrue();
        return account.Id;
    }

    public Task<Result<IndependentAgent>> SetPurposeAsync(Guid agent, long version, string instructions, params string[] muted) {
        return AgentsAsync(agents => agents.SetPurposeAsync(agent, version,
            new AgentPurpose { Instructions = instructions, MutedOccasions = muted }, Ct));
    }

    public Task<Result<IndependentAgent>> AgentsAsync(Func<IndependentAgents, ValueTask<Result<IndependentAgent>>> work) {
        return InAsync(async services => await work(services.GetRequiredService<IndependentAgents>()));
    }

    public Task<OccasionAnnouncement> AnnounceAsync(string key, string text, string occasion = IndependentAgentFixture.MailArrived) {
        return InAsync(async services =>
            await services.GetRequiredService<IAgentOccasions>().AnnounceAsync(occasion, key, text, Ct));
    }

    /// <summary>Announces as a request of somebody else would, also when it is called while a task runs.</summary>
    public async Task<OccasionAnnouncement> AnnounceFromOutsideAsync(string key, string text) {
        System.Diagnostics.Activity.Current = null;
        return await AnnounceAsync(key, text);
    }

    public Task<Result<Guid>> RunNowAsync(Guid agent) {
        return InAsync(async services => await services.GetRequiredService<IndependentAgents>().RunNowAsync(agent, Ct));
    }

    /// <summary>Runs an agent as the request of a person does, also when it is called while a task runs.</summary>
    public async Task<Result<Guid>> RunNowFromOutsideAsync(Guid agent) {
        System.Diagnostics.Activity.Current = null;
        return await RunNowAsync(agent);
    }

    public Task ChangeAccountAsync(Guid id, params string[] permissions) {
        return InAsync(async services => {
            var accounts = services.GetRequiredService<IServiceAccounts>();
            var account = (await accounts.FindAsync(id, Ct))!;
            var updated = await accounts.UpdateAsync(id, new ServiceAccountDetails {
                Name = account.Name, Permissions = permissions, AllowsAppPasswords = false
            }, Ct);
            updated.IsSuccess.Should().BeTrue();
            return true;
        });
    }

    /// <summary>A task a person gave the agent, whichever occasions it hears.</summary>
    public async Task<Guid> TaskAsync(Guid agent) {
        var task = Guid.CreateVersion7();
        await host.ScalarAsync<Guid>(
            """
            INSERT INTO elarion_agent_tasks (id, service_account_id, woken_by, texts, texts_left_out, chain, times_turned_off, state,
                attempt, stop_asked, given_at, input_tokens, output_tokens, ran_ms)
            VALUES ($1, $2, 'person', '[]', 0, ARRAY[$2], 0, 'waiting', 0, false, now(), 0, 0, 0) RETURNING id
            """, task, agent);
        return await InAsync(async services => {
            await services.GetRequiredService<AgentTaskMessages>()
                .SendAsync(task, services.GetRequiredService<TimeProvider>().GetUtcNow(), Ct);
            return task;
        });
    }

    /// <summary>Runs every message that is due.</summary>
    public Task DrainAsync() {
        return host.Services.GetRequiredService<IQueueTestSupport>()
            .RunDueAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct);
    }

    public Task<string> StateOfAsync(Guid task) => host.ScalarAsync<string>("SELECT state FROM elarion_agent_tasks WHERE id = $1", task);

    /// <summary>The calls of a task: operation, kind, error and whether it was refused.</summary>
    public Task<string> StepsOfAsync(Guid task) {
        return host.ScalarAsync<string>(
            """
            SELECT coalesce(string_agg(operation || ' ' || kind || ' ' || coalesce(error_code, 'ok') || CASE WHEN refused THEN ' refused' ELSE '' END,
                '; ' ORDER BY attempt, number), '') FROM elarion_agent_task_steps WHERE task_id = $1
            """, task);
    }

    public ValueTask DisposeAsync() => host.DisposeAsync();
}
