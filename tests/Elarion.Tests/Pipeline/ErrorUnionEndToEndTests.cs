using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// A handler that declares its errors as a union (ADR-0170, spec 0038 FR-003, FR-004), compiled by the real generators
/// and run through its generated pipeline: the transports get a <see cref="Result{T}"/> whose declared error is an
/// <see cref="AppError"/> with the case's code, kind and message and the case as its data, and a caller in process
/// that resolves the handler's own result gets the case the handler returned. The pipeline carries that result
/// (ADR-0210, FR-006, FR-007): a stage that rebuilds a response, and a failure read back from the idempotency store,
/// keep the case.
/// </summary>
public sealed class ErrorUnionEndToEndTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Source =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Idempotency;
        using Elarion.Abstractions.Modules;
        using A = Elarion.Abstractions.Result<Sample.App.Account, Sample.App.ThingNotFound>;
        using R = Elarion.Abstractions.Result<string, Sample.App.ThingNotFound, Sample.App.ThingArchived, Sample.App.ThingLocked>;

        namespace Sample.App {
            [AppModule("App")]
            public static class AppModule { }

            [DeclaredError("things.not_found", ErrorKind.NotFound, Message = "No such thing.")]
            public sealed partial record ThingNotFound(int Id);

            [DeclaredError("things.archived", ErrorKind.Conflict)]
            public sealed partial record ThingArchived(string Reason) {
                public string Message => "Archived: " + Reason;
            }

            [DeclaredError("things.locked", ErrorKind.BusinessRule)]
            public sealed partial record ThingLocked;

            public sealed record GetThing(int Mode) : IQuery;

            [AllowAnonymous]
            [Operation("things.get")]
            public sealed class GetThingHandler : IHandler<GetThing, Result<string, ThingNotFound, ThingArchived, ThingLocked>> {
                public ValueTask<Result<string, ThingNotFound, ThingArchived, ThingLocked>> HandleAsync(
                    GetThing request, CancellationToken ct) {
                    // Through the union's members: the test compiles with the generators' Roslyn floor, which predates
                    // the union conversions of C# 15. A handler built by the SDK returns each case directly.
                    var result = request.Mode switch {
                        0 => R.IUnionMembers.Create("thing"),
                        1 => R.IUnionMembers.Create(new ThingNotFound(7)),
                        2 => R.IUnionMembers.Create(new ThingArchived("old")),
                        3 => R.IUnionMembers.Create(new ThingLocked()),
                        _ => R.IUnionMembers.Create(AppError.Forbidden("Forwarded.", "things.forwarded"))
                    };
                    return ValueTask.FromResult(result);
                }
            }

            public sealed record Account(string Owner, [property: VisibleWith("things", "secret")] decimal? Balance);

            public sealed record ShowAccount(int Mode) : IQuery;

            // The visibility stage rebuilds the response: it runs over the handler's own result.
            [AllowAnonymous]
            [DeclarePermission("things", "secret")]
            [Operation("things.account")]
            public sealed class ShowAccountHandler : IHandler<ShowAccount, Result<Account, ThingNotFound>> {
                public ValueTask<Result<Account, ThingNotFound>> HandleAsync(ShowAccount request, CancellationToken ct) =>
                    ValueTask.FromResult(request.Mode == 0
                        ? A.IUnionMembers.Create(new Account("Ada", 12.5m))
                        : A.IUnionMembers.Create(new ThingNotFound(request.Mode)));
            }

            public sealed record RenameThing(int Mode) : ICommand;

            // A command whose failures are stored: the generated payload policy writes and reads the handler's result.
            [AllowAnonymous]
            [Idempotent(StoreFailures = IdempotencyFailureStorage.Definitive)]
            [Operation("things.rename")]
            public sealed class RenameThingHandler : IHandler<RenameThing, Result<string, ThingNotFound, ThingArchived, ThingLocked>> {
                public static int Runs;

                public ValueTask<Result<string, ThingNotFound, ThingArchived, ThingLocked>> HandleAsync(
                    RenameThing request, CancellationToken ct) {
                    Runs++;
                    return ValueTask.FromResult(request.Mode switch {
                        1 => R.IUnionMembers.Create(new ThingNotFound(7)),
                        2 => R.IUnionMembers.Create(new ThingArchived("old")),
                        3 => R.IUnionMembers.Create(new ThingLocked()),
                        _ => R.IUnionMembers.Create("renamed")
                    });
                }
            }
        }
        """;

    [Theory]
    [InlineData(1, "things.not_found", ErrorKind.NotFound, "No such thing.", "ThingNotFound")]
    [InlineData(2, "things.archived", ErrorKind.Conflict, "Archived: old", "ThingArchived")]
    [InlineData(3, "things.locked", ErrorKind.BusinessRule, "A business rule refused the request.", "ThingLocked")]
    public async Task ThePipeline_SeesADeclaredError_AsAnAppErrorCarryingTheCase(
        int mode, string code, ErrorKind kind, string message, string caseName) {
        var (assembly, provider) = Compose();
        await using var _ = provider;
        using var scope = provider.CreateScope();

        var result = await InvokeAsync(scope, assembly, typeof(Result<string>), mode);

        var pipelineResult = (Result<string>)result;
        pipelineResult.IsSuccess.Should().BeFalse();
        pipelineResult.Error.Code.Should().Be(code);
        pipelineResult.Error.Kind.Should().Be(kind);
        pipelineResult.Error.Message.Should().Be(message);
        pipelineResult.Error.Data!.GetType().Name.Should().Be(caseName);
    }

    [Fact]
    public async Task ThePipeline_PassesTheValueAndAForwardedAppError_Unchanged() {
        var (assembly, provider) = Compose();
        await using var _ = provider;
        using var scope = provider.CreateScope();

        var success = (Result<string>)await InvokeAsync(scope, assembly, typeof(Result<string>), 0);
        success.IsSuccess.Should().BeTrue();
        success.Value.Should().Be("thing");

        var forwarded = (Result<string>)await InvokeAsync(scope, assembly, typeof(Result<string>), 9);
        forwarded.Error.Code.Should().Be("things.forwarded");
        forwarded.Error.Data.Should().BeNull();
    }

    [Theory]
    [InlineData(0, "String")]
    [InlineData(1, "ThingNotFound")]
    [InlineData(2, "ThingArchived")]
    [InlineData(3, "ThingLocked")]
    [InlineData(9, "AppError")]
    public async Task ACallerInProcess_ResolvesTheHandlersOwnResult_AndGetsTheCaseBack(int mode, string caseName) {
        var (assembly, provider) = Compose();
        await using var _ = provider;
        using var scope = provider.CreateScope();
        var resultType = typeof(Result<,,,>).MakeGenericType(
            typeof(string),
            assembly.GetType("Sample.App.ThingNotFound")!,
            assembly.GetType("Sample.App.ThingArchived")!,
            assembly.GetType("Sample.App.ThingLocked")!);

        var result = await InvokeAsync(scope, assembly, resultType, mode);

        // The union's Value is the case it holds, the way a switch reads it.
        var members = resultType.GetNestedType("IUnionMembers")!.MakeGenericType(resultType.GetGenericArguments());
        var value = members.GetProperty("Value")!.GetValue(result)!;
        value.GetType().Name.Should().Be(caseName);
    }

    [Fact]
    public async Task AStageThatRebuildsTheResponse_HidesTheValue_AndHandsTheCallerTheCase() {
        var (assembly, provider) = Compose();
        await using var _ = provider;
        using var scope = provider.CreateScope();
        var account = assembly.GetType("Sample.App.Account")!;
        var notFound = assembly.GetType("Sample.App.ThingNotFound")!;
        var resultType = typeof(Result<,>).MakeGenericType(account, notFound);

        // No permission check is registered, so the marked member is hidden for every caller.
        var shown = CaseOf(await InvokeAsync(scope, assembly, resultType, 0, "ShowAccount"));
        account.GetProperty("Owner")!.GetValue(shown).Should().Be("Ada");
        account.GetProperty("Balance")!.GetValue(shown).Should().BeNull();

        var missing = CaseOf(await InvokeAsync(scope, assembly, resultType, 4, "ShowAccount"));
        missing.Should().BeOfType(notFound);
        notFound.GetProperty("Id")!.GetValue(missing).Should().Be(4);
    }

    [Theory]
    // The kinds an idempotent command stores: the second call does not reach the handler.
    [InlineData(1, "ThingNotFound", "things.not_found")]
    [InlineData(3, "ThingLocked", "things.locked")]
    public async Task AStoredFailure_IsReplayedThroughThePipeline_AsItsCase(int mode, string caseName, string code) {
        var store = new MemoryStore();
        var (assembly, provider) = Compose(services => AddIdempotency(services, store));
        await using var _ = provider;
        using var scope = provider.CreateScope();
        var resultType = RenameResult(assembly);
        var runs = RenameRuns(assembly);

        var first = CaseOf(await InvokeAsync(scope, assembly, resultType, mode, "RenameThing"));
        var replayed = CaseOf(await InvokeAsync(scope, assembly, resultType, mode, "RenameThing"));
        var onTheWire = (Result<string>)await InvokeAsync(scope, assembly, typeof(Result<string>), mode, "RenameThing");

        (RenameRuns(assembly) - runs).Should().Be(1, "the second and the third call are answered from the store");
        first.GetType().Name.Should().Be(caseName);
        // The record came back as its own type with its members, so a caller in process switches over it again.
        replayed.Should().Be(first).And.NotBeSameAs(first);
        store.Payload.Should().Contain(code);
        store.IsFailure.Should().BeTrue();
        onTheWire.Error.Code.Should().Be(code);
        onTheWire.Error.Data.Should().Be(first);
    }

    [Fact]
    public async Task AFailureOfAKindThatIsNotStored_RunsTheHandlerAgain() {
        // A conflict may be gone on the next attempt, so the key stays free.
        var store = new MemoryStore();
        var (assembly, provider) = Compose(services => AddIdempotency(services, store));
        await using var _ = provider;
        using var scope = provider.CreateScope();
        var resultType = RenameResult(assembly);
        var runs = RenameRuns(assembly);

        var first = CaseOf(await InvokeAsync(scope, assembly, resultType, 2, "RenameThing"));
        var second = CaseOf(await InvokeAsync(scope, assembly, resultType, 2, "RenameThing"));

        (RenameRuns(assembly) - runs).Should().Be(2);
        first.GetType().Name.Should().Be("ThingArchived");
        second.Should().Be(first);
        store.Payload.Should().BeNull();
    }

    [Fact]
    public void AStoredValueAndAStoredAppError_AreReadBackAsTheyWere() {
        var assembly = CompileAndLoad();
        var (policy, resultType) = RenamePolicy(assembly);
        var serialize = policy.GetType().GetMethod("Serialize")!;
        var deserialize = policy.GetType().GetMethod("Deserialize")!;

        var value = resultType.GetMethod("Success")!.Invoke(null, ["renamed"])!;
        CaseOf(deserialize.Invoke(policy, [serialize.Invoke(policy, [value, CanonicalOptions]), CanonicalOptions])!)
            .Should().Be("renamed");

        var forwarded = resultType.GetMethod("Failure")!.Invoke(null, [AppError.Forbidden("Forwarded.", "things.forwarded")])!;
        var replayed = CaseOf(deserialize.Invoke(policy, [serialize.Invoke(policy, [forwarded, CanonicalOptions]), CanonicalOptions])!);
        replayed.Should().BeOfType<AppError>().Which.Code.Should().Be("things.forwarded");
    }

    // The canonical options of a host hold the framework's context and the modules' contexts; the dynamically compiled
    // sample has no generated context, so its types are resolved by reflection here.
    private static readonly System.Text.Json.JsonSerializerOptions CanonicalOptions = new(System.Text.Json.JsonSerializerDefaults.Web) {
        TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(
            Elarion.Abstractions.Serialization.ElarionFrameworkJsonContext.Default,
            new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver())
    };

    private static (object Policy, Type ResultType) RenamePolicy(Assembly assembly) {
        var policyType = assembly.GetType("Sample.App.RenameThingHandlerRegistration")!
            .GetNestedType("RenameThingHandlerIdempotencyPolicy", BindingFlags.NonPublic)!;
        return (Activator.CreateInstance(policyType, true)!, RenameResult(assembly));
    }

    private static Type RenameResult(Assembly assembly) {
        return typeof(Result<,,,>).MakeGenericType(
            typeof(string),
            assembly.GetType("Sample.App.ThingNotFound")!,
            assembly.GetType("Sample.App.ThingArchived")!,
            assembly.GetType("Sample.App.ThingLocked")!);
    }

    private static int RenameRuns(Assembly assembly) {
        return (int)assembly.GetType("Sample.App.RenameThingHandler")!.GetField("Runs")!.GetValue(null)!;
    }

    // What an idempotent command's pipeline resolves: the store, the key of the request, the unit of work that the
    // claim and the handler share, the caller the key is scoped to, and the host's canonical JSON options.
    private static void AddIdempotency(IServiceCollection services, MemoryStore store) {
        services.AddSingleton<Elarion.Abstractions.Idempotency.IIdempotencyStore>(store);
        services.AddSingleton<Elarion.Abstractions.Idempotency.IIdempotencyKeyAccessor>(new FixedKey());
        services.AddSingleton<Elarion.Abstractions.Pipeline.IUnitOfWork>(new NoUnitOfWork());
        services.AddSingleton<Elarion.Abstractions.Identity.ICurrentUser>(new Caller());
        services.AddSingleton<Elarion.Abstractions.Serialization.IElarionJsonSerialization>(new CanonicalSerialization());
    }

    // One key: the first completed payload is replayed to every later call.
    private sealed class MemoryStore : Elarion.Abstractions.Idempotency.IIdempotencyStore {
        public string? Payload { get; private set; }
        public bool IsFailure { get; private set; }

        public ValueTask<Elarion.Abstractions.Idempotency.IdempotencyBeginResult> TryBeginAsync(
            Elarion.Abstractions.Idempotency.IdempotencyStoreKey key, string fingerprint,
            Elarion.Abstractions.Idempotency.IdempotencyConflictBehavior conflictBehavior, CancellationToken ct) {
            return new(Payload is null
                ? Elarion.Abstractions.Idempotency.IdempotencyBeginResult.Began()
                : Elarion.Abstractions.Idempotency.IdempotencyBeginResult.Replay(Payload, IsFailure));
        }

        public ValueTask CompleteAsync(
            Elarion.Abstractions.Idempotency.IdempotencyStoreKey key, string payload, bool isFailure, TimeSpan retention,
            CancellationToken ct) {
            Payload = payload;
            IsFailure = isFailure;
            return default;
        }

        public ValueTask AbandonAsync(Elarion.Abstractions.Idempotency.IdempotencyStoreKey key, CancellationToken ct) => default;

        public ValueTask<int> PurgeCompletedAsync(DateTimeOffset olderThanUtc, CancellationToken ct) => new(0);
    }

    private sealed class FixedKey : Elarion.Abstractions.Idempotency.IIdempotencyKeyAccessor {
        public bool TryGetKey([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? key) {
            key = "request-1";
            return true;
        }
    }

    private sealed class NoUnitOfWork : Elarion.Abstractions.Pipeline.IUnitOfWork {
        public ValueTask<Elarion.Abstractions.Pipeline.IUnitOfWorkScope> BeginAsync(
            Elarion.Abstractions.Pipeline.UnitOfWorkOptions options, CancellationToken ct) => new(new Scope());

        private sealed class Scope : Elarion.Abstractions.Pipeline.IUnitOfWorkScope {
            public ValueTask CommitAsync(CancellationToken ct) => default;
            public ValueTask RollbackAsync(CancellationToken ct) => default;
            public ValueTask CreateSavepointAsync(string name, CancellationToken ct) => default;
            public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) => default;
            public ValueTask DisposeAsync() => default;
        }
    }

    private sealed class Caller : Elarion.Abstractions.Identity.ICurrentUser {
        public string UserId => "user-1";
        public string? Email => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => true;
        public bool IsInRole(string role) => false;
    }

    private sealed class CanonicalSerialization : Elarion.Abstractions.Serialization.IElarionJsonSerialization {
        public System.Text.Json.JsonSerializerOptions Options => CanonicalOptions;

        public System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> GetTypeInfo<T>() {
            return (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)CanonicalOptions.GetTypeInfo(typeof(T));
        }

        public System.Text.Json.Serialization.Metadata.JsonTypeInfo GetTypeInfo(Type type) => CanonicalOptions.GetTypeInfo(type);
    }

    // The case a result with declared errors holds, the way a switch reads it.
    private static object CaseOf(object result) {
        var resultType = result.GetType();
        var members = resultType.GetNestedType("IUnionMembers")!.MakeGenericType(resultType.GetGenericArguments());
        return members.GetProperty("Value")!.GetValue(result)!;
    }

    private static async Task<object> InvokeAsync(
        IServiceScope scope, Assembly assembly, Type resultType, int mode, string requestName = "GetThing") {
        var requestType = assembly.GetType("Sample.App." + requestName)!;
        var handlerType = typeof(IHandler<,>).MakeGenericType(requestType, resultType);
        var handler = scope.ServiceProvider.GetRequiredService(handlerType);
        var request = Activator.CreateInstance(requestType, mode)!;

        var valueTask = handlerType.GetMethod("HandleAsync")!.Invoke(handler, [request, Ct])!;
        var task = (Task)valueTask.GetType().GetMethod("AsTask")!.Invoke(valueTask, null)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static (Assembly Assembly, ServiceProvider Provider) Compose(Action<IServiceCollection>? configure = null) {
        var assembly = CompileAndLoad();
        var services = new ServiceCollection();
        configure?.Invoke(services);
        var moduleServices = assembly.GetType("Sample.App.AppModuleElarionModuleServices")!;
        moduleServices.GetMethod("ConfigureDefaultServices", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);
        return (assembly, services.BuildServiceProvider());
    }

    private static Assembly? _compiled;

    private static Assembly CompileAndLoad() {
        if (_compiled is not null) return _compiled;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "Elarion.Tests.ErrorUnionEndToEnd.Sample",
            [CSharpSyntaxTree.ParseText(Source, parseOptions, cancellationToken: Ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(
                new Elarion.Abstractions.Generators.DeclaredErrorGenerator(),
                new HandlerRegistrationGenerator(),
                new ModuleDefaultServicesGenerator())
            .WithUpdatedParseOptions(parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, Ct);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        using var stream = new MemoryStream();
        var emit = output.Emit(stream, cancellationToken: Ct);
        emit.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();
        emit.Success.Should().BeTrue();

        return _compiled = Assembly.Load(stream.ToArray());
    }
}
