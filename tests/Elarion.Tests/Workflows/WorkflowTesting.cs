using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Pipeline;
using Elarion.Sql;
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

/// <summary>The input of every test workflow: the tag that picks the test's method.</summary>
public sealed record ScriptInput(string Tag);

[JsonSerializable(typeof(StepValue))]
[JsonSerializable(typeof(ScriptInput))]
internal sealed partial class WorkflowTestsJsonContext : JsonSerializerContext;

/// <summary>A call of a step's handler, as the handler saw it.</summary>
public sealed record StepCall(object Request, string Tag, int Number, Guid? JobId, bool IsJob, string? TenantId);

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

/// <summary>The workflow whose method each test scripts.</summary>
public sealed class ScriptedWorkflow : IWorkflow<ScriptInput> {
    public ValueTask<Result> RunAsync(ScriptInput input, IWorkflowRun run) => WorkflowScripts.RunAsync(input, run);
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
    public const string Scripted = "test.scripted";
    public const string Renamed = "test.renamed";
    public const string RenamedFormer = "test.renamed-former";

    /// <summary>
    /// The workflow store, the step handlers and the test workflows. <paramref name="drain"/> leaves out the host's own
    /// job worker, so the test support's drain advances the runs, with the test host's replay check.
    /// <paramref name="formerNode"/> knows the renamed workflow by its former name only.
    /// </summary>
    public static void Add(IServiceCollection services, StepScript script, bool drain = true, bool formerNode = false) {
        services.AddElarionWorkflows();
        if (drain) services.RemoveAll<JobWorker>();
        services.AddSingleton(script);
        services.ConfigureElarionJson(static options => options.TypeInfoResolvers.Add(WorkflowTestsJsonContext.Default));

        AddStep<WriteStep, WriteStepHandler>(services, transactional: true);
        AddStep<OnceStep, OnceStepHandler>(services, transactional: false);
        AddStep<ReadStep, ReadStepHandler>(services, transactional: false);

        services.AddSingleton(Describe<ScriptedWorkflow>(Scripted, []));
        services.AddSingleton(formerNode
            ? Describe<RenamedWorkflow>(RenamedFormer, [])
            : Describe<RenamedWorkflow>(Renamed, [RenamedFormer]));
        services.AddSingleton(Describe<CanaryWorkflow>("test.canary", []));
        services.AddSingleton(Describe<ClassicCanaryWorkflow>("test.classic-canary", []));
    }

    private static WorkflowDescriptor Describe<TWorkflow>(string name, string[] aliases)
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

    private static JsonTypeInfo<T> TypeInfo<T>() {
        return (JsonTypeInfo<T>)WorkflowTestsJsonContext.Default.GetTypeInfo(typeof(T))!;
    }
}

internal static class StepCalls {
    public static StepCall Of(object request, string tag, int number, IServiceProvider services) {
        var context = services.GetRequiredService<IJobContext>();
        return new StepCall(request, tag, number, context.JobId, context.IsJob,
            (services.GetService(typeof(ITenantContext)) as ITenantContext)?.TenantId);
    }
}

/// <summary>Writes a business row of its tag in the command transaction, then does what the script says.</summary>
internal sealed class WriteStepHandler(StepScript script, ISqlSession session, IServiceProvider services)
    : IHandler<WriteStep, Result<StepValue>> {
    public async ValueTask<Result<StepValue>> HandleAsync(WriteStep request, CancellationToken ct) {
        var id = Guid.NewGuid().ToString("N");
        await session.ExecuteAsync($"INSERT INTO store_demo_rows (id, tag) VALUES ({id}, {request.Tag})", ct);
        return await script.RunAsync(StepCalls.Of(request, request.Tag, request.Number, services));
    }
}

/// <summary>A handler outside the command transaction, such as one that calls another system.</summary>
[NoTransaction]
internal sealed class OnceStepHandler(StepScript script, IServiceProvider services) : IHandler<OnceStep, Result<StepValue>> {
    public async ValueTask<Result<StepValue>> HandleAsync(OnceStep request, CancellationToken ct) {
        return await script.RunAsync(StepCalls.Of(request, request.Tag, request.Number, services));
    }
}

/// <summary>A query's handler.</summary>
internal sealed class ReadStepHandler(StepScript script, IServiceProvider services) : IHandler<ReadStep, Result<StepValue>> {
    public async ValueTask<Result<StepValue>> HandleAsync(ReadStep request, CancellationToken ct) {
        return await script.RunAsync(StepCalls.Of(request, request.Tag, request.Number, services));
    }
}
