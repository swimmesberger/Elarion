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
/// and run through its generated pipeline: the pipeline and the transports get a <see cref="Result{T}"/> whose declared
/// error is an <see cref="AppError"/> with the case's code, kind and message and the case as its data, and a caller in
/// process that resolves the handler's own result gets the case back.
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
        using Elarion.Abstractions.Modules;
        using R = Elarion.Abstractions.Result<string, Sample.App.ThingNotFound, Sample.App.ThingArchived, Sample.App.ThingLocked>;

        namespace Sample.App {
            [AppModule("App")]
            public static class AppModule { }

            [DeclaredError("things.not_found", ErrorKind.NotFound, Message = "No such thing.")]
            public sealed record ThingNotFound(int Id);

            [DeclaredError("things.archived", ErrorKind.Conflict)]
            public sealed record ThingArchived(string Reason) {
                public string Message => "Archived: " + Reason;
            }

            [DeclaredError("things.locked", ErrorKind.BusinessRule)]
            public sealed record ThingLocked;

            public sealed record GetThing(int Mode) : IQuery;

            [AllowAnonymous]
            [Handler("things.get")]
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

    private static async Task<object> InvokeAsync(IServiceScope scope, Assembly assembly, Type resultType, int mode) {
        var requestType = assembly.GetType("Sample.App.GetThing")!;
        var handlerType = typeof(IHandler<,>).MakeGenericType(requestType, resultType);
        var handler = scope.ServiceProvider.GetRequiredService(handlerType);
        var request = Activator.CreateInstance(requestType, mode)!;

        var valueTask = handlerType.GetMethod("HandleAsync")!.Invoke(handler, [request, Ct])!;
        var task = (Task)valueTask.GetType().GetMethod("AsTask")!.Invoke(valueTask, null)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static (Assembly Assembly, ServiceProvider Provider) Compose() {
        var assembly = CompileAndLoad();
        var services = new ServiceCollection();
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
