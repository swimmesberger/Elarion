using System.Data.Common;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Pipeline;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Jobs;
using Elarion.Workflows;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Elarion.Tests.Workflows;

/// <summary>The answer of every test step: small, or as large as a test makes it.</summary>
public sealed record StepValue(string Tag, int Number, string? Data = null);

/// <summary>A command whose handler runs in the command transaction and writes a business row of its tag.</summary>
public sealed record WriteStep(string Tag, int Number = 0) : ICommand<WriteStep, StepValue>;

/// <summary>A command whose handler declares <c>[NoTransaction]</c>: it runs at least once.</summary>
public sealed record OnceStep(string Tag, int Number = 0) : ICommand<OnceStep, StepValue>;

/// <summary>A query: it runs at least once, without a transaction.</summary>
public sealed record ReadStep(string Tag, int Number = 0) : IRequest<ReadStep, StepValue>;

/// <summary>
/// A command that answers nothing: a plain <see cref="ICommand"/>, whose handler is an <see cref="IHandler{T}"/> that runs in
/// the command transaction, writes a business row of its tag and answers <see cref="Result"/>.
/// </summary>
public sealed record PlainStep(string Tag, int Number = 0) : ICommand;

/// <summary>A command whose handler is a <c>[Job]</c> that runs in the command transaction: a step that runs as that job.</summary>
public sealed record JobStep(string Tag, int Number = 0) : ICommand<JobStep, StepValue>, IJobStepCommand;

/// <summary>A command whose handler is a <c>[Job]</c> with <c>[NoTransaction]</c>.</summary>
public sealed record OnceJobStep(string Tag, int Number = 0) : ICommand<OnceJobStep, StepValue>, IJobStepCommand;

/// <summary>A command whose handler is a <c>[Job(WhenWaiting = Keep)]</c> with a key.</summary>
public sealed record KeepJobStep(string Tag, int Number = 0) : ICommand<KeepJobStep, StepValue>, IJobStepCommand;

/// <summary>A command whose handler is a <c>[Job]</c> with an ordered key: a failed one holds up the jobs behind it.</summary>
public sealed record OrderedJobStep(string Tag, int Number = 0) : ICommand<OrderedJobStep, StepValue>, IJobStepCommand;

/// <summary>The input of every test workflow: the tag that picks the test's method.</summary>
public sealed record ScriptInput(string Tag);

/// <summary>The value of the test workflows' signals: a person's decision.</summary>
public sealed record Approval(bool Granted, string? By = null);

[JsonSerializable(typeof(StepValue))]
[JsonSerializable(typeof(ScriptInput))]
[JsonSerializable(typeof(Approval))]
[JsonSerializable(typeof(JobStep))]
[JsonSerializable(typeof(OnceJobStep))]
[JsonSerializable(typeof(KeepJobStep))]
[JsonSerializable(typeof(OrderedJobStep))]
internal sealed partial class WorkflowTestsJsonContext : JsonSerializerContext;

/// <summary>A call of a step's handler, as the handler saw it: its id is that of its message, or of the job it runs as.</summary>
public sealed record StepCall(object Request, string Tag, int Number, Guid? Id, string? TenantId) {
    /// <summary>The token the handler got: a request to stop the run, or a shutdown, cancels it.</summary>
    public CancellationToken Token { get; init; }

    /// <summary>Waits until the handler is asked to stop.</summary>
    public async Task StopRequestedAsync() {
        await Task.Delay(Wait.Default, Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!Token.IsCancellationRequested) throw new TimeoutException($"Nobody asked the step {Tag} to stop.");
    }
}

/// <summary>What the step handlers do, by tag; by default they answer their tag and number.</summary>
public sealed class StepScript {
    private readonly ConcurrentDictionary<string, Func<StepCall, Task<Result<StepValue>>>> _byTag = new(StringComparer.Ordinal);

    public ConcurrentQueue<StepCall> Calls { get; } = new();

    public void On(string tag, Func<StepCall, Task<Result<StepValue>>> behavior) {
        _byTag[tag] = behavior;
    }

    public IReadOnlyList<StepCall> CallsOf(string tag) {
        return Calls.Where(call => call.Tag == tag).ToList();
    }

    internal async Task<Result<StepValue>> RunAsync(StepCall call) {
        Calls.Enqueue(call);
        return _byTag.TryGetValue(call.Tag, out var behavior)
            ? await behavior(call)
            : Result<StepValue>.Success(new StepValue(call.Tag, call.Number));
    }
}

/// <summary>The method of each test's workflow run, by the tag of its input: the test writes it.</summary>
public static class WorkflowScripts {
    private static readonly ConcurrentDictionary<string, Func<ScriptInput, IWorkflowRun, ValueTask<Result>>> ByTag =
        new(StringComparer.Ordinal);

    public static void On(string tag, Func<ScriptInput, IWorkflowRun, ValueTask<Result>> method) {
        ByTag[tag] = method;
    }

    internal static ValueTask<Result> RunAsync(ScriptInput input, IWorkflowRun run) {
        return ByTag.TryGetValue(input.Tag, out var method)
            ? method(input, run)
            : throw new InvalidOperationException($"No method is scripted for the tag '{input.Tag}'.");
    }
}

/// <summary>The workflow whose method each test scripts, with the signals its methods wait for.</summary>
public sealed class ScriptedWorkflow : IWorkflow<ScriptInput> {
    public static readonly Signal<Approval> Approval = new("approval");

    public static readonly Signal<Approval> Veto = new("veto");

    public ValueTask<Result> RunAsync(ScriptInput input, IWorkflowRun run) => WorkflowScripts.RunAsync(input, run);
}

/// <summary>A signal no workflow declares: a wait for it, or a send of it, is refused.</summary>
public static class StraySignals {
    public static readonly Signal<Approval> Stray = new("stray");
}

/// <summary>A workflow that was renamed: an old node knows it by its former name only.</summary>
public sealed class RenamedWorkflow : IWorkflow<ScriptInput> {
    public ValueTask<Result> RunAsync(ScriptInput input, IWorkflowRun run) => WorkflowScripts.RunAsync(input, run);
}

/// <summary>
/// The trial of the plan, "A run that suspends is never continued": the method keeps an object alive across its first
/// step, which suspends the run, so only the abandoned method references it. Compiled with runtime async, as the test
/// project's other methods on net11.0.
/// </summary>
public sealed class CanaryWorkflow : IWorkflow<ScriptInput> {
    public static readonly ConcurrentDictionary<string, WeakReference> Canaries = new(StringComparer.Ordinal);

    public async ValueTask<Result> RunAsync(ScriptInput input, IWorkflowRun run) {
        var canary = new object();
        Canaries[input.Tag] = new WeakReference(canary);
        var answer = await run.StepAsync("suspends", new ReadStep(input.Tag));
        GC.KeepAlive(canary);
        return answer.IsSuccess ? Result.Success() : answer.Error;
    }
}

/// <summary>The same trial with the compiler's own state machine, the model of a host that opts out of runtime async.</summary>
public sealed class ClassicCanaryWorkflow : IWorkflow<ScriptInput> {
    public static readonly ConcurrentDictionary<string, WeakReference> Canaries = new(StringComparer.Ordinal);

    [RuntimeAsyncMethodGeneration(false)]
    public async ValueTask<Result> RunAsync(ScriptInput input, IWorkflowRun run) {
        var canary = new object();
        Canaries[input.Tag] = new WeakReference(canary);
        var answer = await run.StepAsync("suspends", new ReadStep(input.Tag));
        GC.KeepAlive(canary);
        return answer.IsSuccess ? Result.Success() : answer.Error;
    }
}

/// <summary>The test workflows and step handlers, registered the way the generators register them.</summary>
internal static class WorkflowTestRegistration {
    /// <summary>How long a failed advance waits: longer than a test, which makes it due itself.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

    public const string Scripted = "test.scripted";
    public const string Renamed = "test.renamed";
    public const string RenamedFormer = "test.renamed-former";
    public const string StepJob = "test.step-job";
    public const string OnceStepJob = "test.once-step-job";
    public const string KeepStepJob = "test.keep-step-job";
    public const string OrderedStepJob = "test.ordered-step-job";

    /// <summary>The queue of <see cref="JobStep"/>'s job.</summary>
    public const string StepQueue = "steps";

    /// <summary>
    /// The workflow store, the step handlers and the test workflows. <paramref name="drain"/> leaves out the host's own
    /// workers, so the test support's drain advances the runs, with the test host's replay check.
    /// <paramref name="formerNode"/> knows the renamed workflow by its former name only. <paramref name="version"/> makes
    /// the node one build of the application (spec 0083, FR-032): its build identity is the version, and the scripted
    /// workflow calls the method scripted for <c>{tag}@{version}</c>, so two nodes run two versions of one workflow.
    /// </summary>
    public static void Add(IServiceCollection services, StepScript script, bool drain = true, bool formerNode = false,
        string? version = null) {
        if (version is not null) services.AddSingleton(new WorkflowBuild(version));
        // Short, so a node takes a crashed one's messages over within the test.
        services.AddElarionQueues(configure: options => {
            // Short for the tests that crash a worker; a drain holds its lease beside a loop of writes on SQLite.
            if (!drain) options.LeaseDuration = TimeSpan.FromSeconds(2);
            options.PollingInterval = TimeSpan.FromMilliseconds(50);
            options.RetryDelay = static _ => RetryDelay;
            if (drain) options.RunWorker = false;
        });
        services.AddElarionWorkflows();

        services.AddSingleton(script);
        services.ConfigureElarionJson(static options => options.TypeInfoResolvers.Add(WorkflowTestsJsonContext.Default));

        AddStep<WriteStep, WriteStepHandler>(services, transactional: true);
        AddStep<OnceStep, OnceStepHandler>(services, transactional: false);
        AddStep<ReadStep, ReadStepHandler>(services, transactional: false);
        AddPlainStep(services);
        AddJobStep<JobStep>(services, StepJob, transactional: true, static d => d with {
            Queue = StepQueue, Key = static c => "step:" + ((JobStep)c).Tag, RetryPolicy = JobStoreRegistration.QuickRetry
        });
        AddJobStep<OnceJobStep>(services, OnceStepJob, transactional: false);
        AddJobStep<KeepJobStep>(services, KeepStepJob, transactional: true, static d => d with {
            WhenWaiting = WhenWaiting.Keep, Key = static c => "keep-step:" + ((KeepJobStep)c).Tag
        });
        AddJobStep<OrderedJobStep>(services, OrderedStepJob, transactional: true, static d => d with {
            InOrder = true, Key = static c => "ordered-step:" + ((OrderedJobStep)c).Tag
        });

        var scripted = Describe<ScriptedWorkflow>(Scripted, []) with {
            Signals = [ScriptedWorkflow.Approval, ScriptedWorkflow.Veto]
        };
        services.AddSingleton(version is null
            ? scripted
            : scripted with {
                RunAsync = (input, run) => WorkflowScripts.RunAsync(new ScriptInput($"{((ScriptInput)input).Tag}@{version}"), run)
            });
        services.AddSingleton(formerNode
            ? Describe<RenamedWorkflow>(RenamedFormer, [])
            : Describe<RenamedWorkflow>(Renamed, [RenamedFormer]));
        services.AddSingleton(Describe<CanaryWorkflow>("test.canary", []));
        services.AddSingleton(Describe<ClassicCanaryWorkflow>("test.classic-canary", []));
    }

    /// <summary>A workflow of the scripted input, as the generator describes one.</summary>
    internal static WorkflowDescriptor Describe<TWorkflow>(string name, string[] aliases)
        where TWorkflow : class, IWorkflow<ScriptInput>, new() {
        return new WorkflowDescriptor {
            Name = name,
            Aliases = aliases,
            Module = "WorkflowTests",
            WorkflowType = typeof(TWorkflow),
            InputType = typeof(ScriptInput),
            SerializeInput = static (input, _) => JsonSerializer.Serialize((ScriptInput)input, TypeInfo<ScriptInput>()),
            DeserializeInput = static (stored, _) => JsonSerializer.Deserialize(stored, TypeInfo<ScriptInput>())!,
            RunAsync = static (input, run) => new TWorkflow().RunAsync((ScriptInput)input, run)
        };
    }

    // The handler's pipeline as the generator emits it: a transaction stage for a command that runs in one, and the
    // handler's metadata keyed by its request, which a step reads its [NoTransaction] and [Transaction] from.
    private static void AddStep<TRequest, THandler>(IServiceCollection services, bool transactional)
        where TRequest : notnull
        where THandler : class, IHandler<TRequest, Result<StepValue>> {
        services.TryAddScoped<THandler>();
        services.Add(ServiceDescriptor.KeyedSingleton(typeof(TRequest),
            new HandlerMetadata(typeof(THandler), typeof(TRequest), typeof(Result<StepValue>))));
        services.AddScoped<IHandler<TRequest, Result<StepValue>>>(sp => {
            var handler = sp.GetRequiredService<THandler>();
            if (!transactional) return handler;

            return new TransactionDecorator<TRequest, Result<StepValue>>(
                handler,
                sp.GetRequiredService<IUnitOfWork>(),
                sp.GetServices<IUnitOfWorkFailureTranslator>(),
                sp.GetServices<IConcurrencyFailureClassifier>(),
                loggerFactory: sp.GetService<ILoggerFactory>(),
                declaration: new TransactionDeclaration(Retries: 0));
        });
    }

    // A handler of IHandler<T>, registered as the generator registers one: as IHandler<T, Result<Unit>>, in the transaction.
    private static void AddPlainStep(IServiceCollection services) {
        services.TryAddScoped<PlainStepHandler>();
        services.Add(ServiceDescriptor.KeyedSingleton(typeof(PlainStep),
            new HandlerMetadata(typeof(PlainStepHandler), typeof(PlainStep), typeof(Result<Unit>))));
        services.AddScoped<IHandler<PlainStep, Result<Unit>>>(sp => new TransactionDecorator<PlainStep, Result<Unit>>(
            sp.GetRequiredService<PlainStepHandler>(),
            sp.GetRequiredService<IUnitOfWork>(),
            sp.GetServices<IUnitOfWorkFailureTranslator>(),
            sp.GetServices<IConcurrencyFailureClassifier>(),
            loggerFactory: sp.GetService<ILoggerFactory>(),
            declaration: new TransactionDeclaration(Retries: 0)));
    }

    // A step whose handler is a [Job], registered as the generator registers one: the descriptor, with the answer a step's
    // job keeps; the dispatch through the pipeline, which hands a [NoTransaction] job's response over; and the completion
    // stage inside the transaction stage of a job that runs in one.
    private static void AddJobStep<TCommand>(IServiceCollection services, string name, bool transactional,
        Func<JobDescriptor, JobDescriptor>? shape = null) where TCommand : class, ICommand, IJobStepCommand {
        var descriptor = new JobDescriptor {
            Name = name,
            Module = "WorkflowTests",
            HandlerType = typeof(JobStepHandler<TCommand>),
            CommandType = typeof(TCommand),
            RunsInTransaction = transactional,
            Serialize = static (command, _) => JsonSerializer.Serialize((TCommand)command, TypeInfo<TCommand>()),
            Deserialize = static (json, _) => JsonSerializer.Deserialize(json, TypeInfo<TCommand>())!,
            SerializeAnswer = static (response, options) => JobAnswers.Serialize(((Result<StepValue>)response).Value, options),
            DispatchAsync = transactional
                ? static async (services, command, ct) => {
                    var response = await services.GetRequiredService<IHandler<TCommand, Result<StepValue>>>()
                        .HandleAsync((TCommand)command, ct);
                    return ResultInspection.TryGetError(response, out var error) ? error : null;
                }
                : static async (services, command, ct) => {
                    var response = await services.GetRequiredService<IHandler<TCommand, Result<StepValue>>>()
                        .HandleAsync((TCommand)command, ct);
                    if (ResultInspection.TryGetError(response, out var error)) return error;
                    JobAnswers.Answered(services, response);
                    return null;
                }
        };
        services.AddSingleton(shape?.Invoke(descriptor) ?? descriptor);
        services.AddScoped<IHandler<TCommand, Result<StepValue>>>(sp => {
            var handler = new JobStepHandler<TCommand>(sp.GetRequiredService<StepScript>(), sp.GetRequiredService<ISqlSession>(),
                sp, transactional);
            if (!transactional) return handler;

            return new TransactionDecorator<TCommand, Result<StepValue>>(
                new MessageCompletionDecorator<TCommand, Result<StepValue>>(handler, sp.GetService<IMessageContext>()),
                sp.GetRequiredService<IUnitOfWork>(),
                sp.GetServices<IUnitOfWorkFailureTranslator>(),
                sp.GetServices<IConcurrencyFailureClassifier>(),
                loggerFactory: sp.GetService<ILoggerFactory>(),
                declaration: new TransactionDeclaration(System.Data.IsolationLevel.ReadUncommitted, Retries: 0));
        });
    }

    private static JsonTypeInfo<T> TypeInfo<T>() {
        return (JsonTypeInfo<T>)WorkflowTestsJsonContext.Default.GetTypeInfo(typeof(T))!;
    }
}

/// <summary>The tag and number of a test step's command.</summary>
public interface IJobStepCommand {
    string Tag { get; }

    int Number { get; }
}

/// <summary>
/// The handler of a step that runs as a job: in the command transaction it writes a business row of its tag, which commits
/// with the job's end; then it does what the script says.
/// </summary>
internal sealed class JobStepHandler<TCommand>(StepScript script, ISqlSession session, IServiceProvider services, bool writes)
    : IHandler<TCommand, Result<StepValue>> where TCommand : class, IJobStepCommand {
    public async ValueTask<Result<StepValue>> HandleAsync(TCommand request, CancellationToken ct) {
        if (writes) {
            var id = Guid.NewGuid().ToString("N");
            await session.ExecuteAsync($"INSERT INTO store_demo_rows (id, tag) VALUES ({id}, {request.Tag})", ct);
        }

        return await script.RunAsync(StepCalls.Of(request, request.Tag, request.Number, services, ct));
    }
}

internal static class StepCalls {
    public static StepCall Of(object request, string tag, int number, IServiceProvider services, CancellationToken ct) {
        var id = services.GetRequiredService<IJobContext>().JobId ?? services.GetRequiredService<IMessageContext>().MessageId;
        return new StepCall(request, tag, number, id,
            (services.GetService(typeof(ITenantContext)) as ITenantContext)?.TenantId) { Token = ct };
    }
}

/// <summary>Writes a business row of its tag in the command transaction, then does what the script says.</summary>
internal sealed class WriteStepHandler(StepScript script, ISqlSession session, IServiceProvider services)
    : IHandler<WriteStep, Result<StepValue>> {
    public async ValueTask<Result<StepValue>> HandleAsync(WriteStep request, CancellationToken ct) {
        var id = Guid.NewGuid().ToString("N");
        await session.ExecuteAsync($"INSERT INTO store_demo_rows (id, tag) VALUES ({id}, {request.Tag})", ct);
        return await script.RunAsync(StepCalls.Of(request, request.Tag, request.Number, services, ct));
    }
}

/// <summary>A handler outside the command transaction, such as one that calls another system.</summary>
[NoTransaction]
internal sealed class OnceStepHandler(StepScript script, IServiceProvider services) : IHandler<OnceStep, Result<StepValue>> {
    public async ValueTask<Result<StepValue>> HandleAsync(OnceStep request, CancellationToken ct) {
        return await script.RunAsync(StepCalls.Of(request, request.Tag, request.Number, services, ct));
    }
}

/// <summary>A query's handler.</summary>
internal sealed class ReadStepHandler(StepScript script, IServiceProvider services) : IHandler<ReadStep, Result<StepValue>> {
    public async ValueTask<Result<StepValue>> HandleAsync(ReadStep request, CancellationToken ct) {
        return await script.RunAsync(StepCalls.Of(request, request.Tag, request.Number, services, ct));
    }
}

/// <summary>Writes a business row of its tag in the command transaction, then does what the script says, and answers no value.</summary>
internal sealed class PlainStepHandler(StepScript script, ISqlSession session, IServiceProvider services)
    : IHandler<PlainStep> {
    public async ValueTask<Result> HandleAsync(PlainStep request, CancellationToken ct) {
        var id = Guid.NewGuid().ToString("N");
        await session.ExecuteAsync($"INSERT INTO store_demo_rows (id, tag) VALUES ({id}, {request.Tag})", ct);
        var answer = await script.RunAsync(StepCalls.Of(request, request.Tag, request.Number, services, ct));
        return answer.IsSuccess ? Result.Success() : answer.Error;
    }
}

/// <summary>What one advance of a run, or one attempt of a job, did on a test's drain.</summary>
/// <param name="Name">The name of the message or the job.</param>
/// <param name="RunId">The run an advance was of; <see langword="null"/> for a job.</param>
/// <param name="Error">What it failed with; for the last advance of a run, the run's error.</param>
internal sealed record DrainReport(string Name, Guid? RunId, AppError? Error);

/// <summary>Runs what is due on the test, and asks what a run waits for.</summary>
internal static class WorkflowDrain {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Runs the due messages and jobs until none is due, each as a worker does, with the test host's replay check (FR-040,
    /// FR-041).
    /// </summary>
    public static async Task<IReadOnlyList<DrainReport>> DrainDueAsync(this JobTestHost host) {
        var scopes = host.Services.GetRequiredService<IServiceScopeFactory>();
        var reports = (await JobDrain.MessagesOf(host.Services).RunDueAsync(scopes, 200, Ct)).Select(static call => new DrainReport(
            call.Name.StartsWith(JobMessages.Prefix, StringComparison.Ordinal) ? call.Name[JobMessages.Prefix.Length..] : call.Name,
            (call.Request as WorkflowAdvanceRequest)?.RunId, call.Error)).ToList();

        // The error a run ended with is its method's or a step's answer, and no failure of the advance that wrote it.
        await using var scope = host.CreateScope();
        foreach (var runId in reports.Select(static report => report.RunId).OfType<Guid>().Distinct().ToList()) {
            var last = reports.FindLastIndex(report => report.RunId == runId);
            if (await scope.Get<IWorkflows>().GetAsync(runId, Ct) is { Error: { } error } && reports[last].Error is null)
                reports[last] = reports[last] with { Error = error };
        }

        return reports;
    }

    /// <summary>Runs the due messages only, so the jobs of the runs' steps still wait.</summary>
    public static Task AdvanceRunsAsync(this JobTestHost host) {
        // Every message but those of the jobs.
        var advances = host.Services.GetRequiredService<QueueCatalog>().Names
            .Where(static name => !name.StartsWith(JobMessages.Prefix, StringComparison.Ordinal)).ToList();
        return JobDrain.MessagesOf(host.Services)
            .RunDueAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct, advances);
    }

    /// <summary>When the run's next advance is due; <see langword="null"/> when none is.</summary>
    public static async Task<DateTimeOffset?> DueAtAsync(this JobTestHost host, Guid runId) {
        await using var scope = host.CreateScope();
        return (await scope.Get<WorkflowRunBrowser>().FindAsync(runId, Ct))?.DueAt;
    }

    /// <summary>Whether an advance of the run is in progress.</summary>
    public static async Task<bool> IsAdvancingAsync(this JobTestHost host, Guid runId) {
        return await host.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_queue_messages WHERE key = {runId.ToString("D")} AND state = {"running"}") > 0;
    }

    /// <summary>Makes the waiting run go on now: a failed advance's retry, a timeout or a delay.</summary>
    public static async Task MakeDueAsync(this JobTestHost host, Guid runId) {
        // The records of an advance are visible a moment before its message waits again.
        await Wait.UntilAsync(async () => await host.ExecuteAsync(
            $"""
             UPDATE elarion_queue_messages SET due_on_utc = {DateTimeOffset.UtcNow.AddMinutes(-1)}
             WHERE key = {runId.ToString("D")} AND state = {"waiting"}
             """) > 0, describe: () => $"no message of the run {runId} waits");
    }
}

/// <summary>
/// Does something just before the first lock of a run after its record <paramref name="record"/> was written: what another node
/// does between two transactions of an advance. It hears the commands of the whole process and acts on this run's only.
/// </summary>
internal sealed class BeforeTheNextLock(Guid runId, string record, Action action) : ISqlCommandListener {
    /// <summary>The text the lock's statement starts with.</summary>
    public const string Statement = "SELECT " + WorkflowRunHeadSqlMapper.Columns.All + " FROM elarion_workflow_runs";

    private int _written;
    private int _fired;

    public bool Fired => Volatile.Read(ref _fired) == 1;

    public void OnCommand(DbCommand command) {
        if (command.CommandText.StartsWith("INSERT INTO elarion_workflow_steps", StringComparison.Ordinal)) {
            if (Names(command, runId.ToString()) && Names(command, record)) Volatile.Write(ref _written, 1);
            return;
        }

        if (Volatile.Read(ref _written) == 0 || !command.CommandText.StartsWith(Statement, StringComparison.Ordinal)
                                             || !Names(command, runId.ToString()) || Interlocked.Exchange(ref _fired, 1) == 1) return;

        action();
    }

    private static bool Names(DbCommand command, string value) {
        foreach (DbParameter parameter in command.Parameters)
            if (string.Equals(parameter.Value?.ToString(), value, StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }
}
