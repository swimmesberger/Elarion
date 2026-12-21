using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Generators;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Spec 0088, FR-001 and FR-002: the generated registration of an operation registers the way in beside the handler,
/// with the handler's lifetime, for each shape of pipeline (a plain one, one that admits every caller, one with declared
/// errors, one that awaits a variant, a stream, a singleton), and registers none for a handler that is no operation. The
/// generated code compiles, and the registrations are read off the descriptors it adds.
/// </summary>
public sealed class WayInGeneratorTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Source =
        """
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Features;
        using Elarion.Abstractions.Modules;

        namespace Sample.App {
            [AppModule("App")] public static class AppModule { }

            public interface IAlgorithm { }
            [Service] [FeatureVariant("ForecastAlgorithm")] public sealed class LinearAlgo : IAlgorithm { }
            [Service] [FeatureVariant("ForecastAlgorithm", Variant = "neural")] public sealed class NeuralAlgo : IAlgorithm { }

            [DeclaredError("app.taken", ErrorKind.Conflict)] public sealed partial record Taken;

            [Operation("app.ping")]
            public sealed class Ping : IHandler<Ping.Command, Result<string>> {
                public sealed record Command : ICommand;
                public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) => new("pong");
            }

            [Operation("app.open")] [AllowAnonymous]
            public sealed class Open : IHandler<Open.Query, Result<string>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) => new("open");
            }

            [Operation("app.clock")] [AllowAnonymous] [HandlerScope(ServiceScope.Singleton)]
            public sealed class Clock : IHandler<Clock.Query, Result<string>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) => new("noon");
            }

            public sealed class Chore : IHandler<Chore.Command, Result<string>> {
                public sealed record Command : ICommand;
                public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) => new("done");
            }

            [Operation("app.book")]
            public sealed class Book : IHandler<Book.Command, Result<string, Taken>> {
                public sealed record Command : ICommand;
                public ValueTask<Result<string, Taken>> HandleAsync(Command request, CancellationToken ct) =>
                    new(Result<string, Taken>.Success("booked"));
            }

            [Operation("app.forecast")]
            public sealed class Forecast(IAlgorithm algorithm) : IHandler<Forecast.Command, Result<string>> {
                public sealed record Command : ICommand;
                public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) => new("sunny");
            }

            [Operation("app.forecastBooked")]
            public sealed class ForecastBooked(IAlgorithm algorithm) : IHandler<ForecastBooked.Command, Result<string, Taken>> {
                public sealed record Command : ICommand;
                public ValueTask<Result<string, Taken>> HandleAsync(Command request, CancellationToken ct) =>
                    new(Result<string, Taken>.Success("booked"));
            }

            [Operation("app.tail")]
            public sealed class Tail : IStreamHandler<Tail.Request, string> {
                public sealed record Request;
                public ValueTask<Result<IAsyncEnumerable<string>>> HandleAsync(Request request, CancellationToken ct) =>
                    new(Result<IAsyncEnumerable<string>>.Success(Items()));
                private static async IAsyncEnumerable<string> Items() { await Task.Yield(); yield return "x"; }
            }

            public sealed class TailChores : IStreamHandler<TailChores.Request, string> {
                public sealed record Request;
                public ValueTask<Result<IAsyncEnumerable<string>>> HandleAsync(Request request, CancellationToken ct) =>
                    new(Result<IAsyncEnumerable<string>>.Success(Items()));
                private static async IAsyncEnumerable<string> Items() { await Task.Yield(); yield return "x"; }
            }
        }
        """;

    [Fact]
    public void Spec0088_FR001_AnOperation_IsRegisteredAsTheWayIn_ThePipelineBuiltASecondTime() {
        var generated = Run(out _);
        var ping = generated["Sample_App_Ping.g.cs"];
        const string request = "global::Sample.App.Ping.Command";
        const string response = "global::Elarion.Abstractions.Result<string>";

        ping.Should().Contain($"typeof(global::Elarion.Abstractions.IHandler<{request}, {response}>),\n            sp => BuildPipeline(sp),")
            .And.Contain($"typeof(global::Elarion.Abstractions.IOperation<{request}, {response}>),\n            sp => new global::Elarion.Pipeline.Operation<{request}, {response}>(BuildPipeline(sp, wayIn: true)),")
            .And.Contain("BuildPipeline(global::System.IServiceProvider sp, bool wayIn = false)")
            .And.Contain("if (wayIn)")
            .And.NotContain("checksCaller", "without a resource rule, the stage is in the way in only (FR-007)");
        generated["Sample_App_Open.g.cs"].Should()
            .Contain("new global::Elarion.Pipeline.Operation<global::Sample.App.Open.Query, global::Elarion.Abstractions.Result<string>>(BuildPipeline(sp, wayIn: true))")
            .And.NotContain("checksCaller");
    }

    [Fact]
    public void Spec0088_FR001_TheWayIn_OfAnOperationWithDeclaredErrors_IsBehindTheEdgeAsTheHandlerIs() {
        var book = Run(out _)["Sample_App_Book.g.cs"];
        const string request = "global::Sample.App.Book.Command";
        const string union = "global::Elarion.Abstractions.Result<string, global::Sample.App.Taken>";

        book.Should().Contain(
            $"sp => new global::Elarion.Pipeline.Operation<{request}, global::Elarion.Abstractions.Result<string>>("
            + $"new global::Elarion.Pipeline.ErrorUnionHandler<{request}, string, {union}>(BuildPipeline(sp, wayIn: true))),");
    }

    [Fact]
    public void Spec0088_FR001_TheWayIn_OfAnOperationThatAwaitsAVariant_BuildsItsPipelineAsTheHandlerDoes() {
        var generated = Run(out _);
        const string forecast = "global::Sample.App.Forecast.Command";

        generated["Sample_App_Forecast.g.cs"].Should()
            .Contain($"new global::Elarion.Pipeline.Operation<{forecast}, global::Elarion.Abstractions.Result<string>>("
                     + $"new global::Elarion.Abstractions.Pipeline.AsyncResolvedHandler<{forecast}, global::Elarion.Abstractions.Result<string>>(sp, BuildWayInAsync))")
            .And.Contain("BuildWayInAsync(")
            .And.Contain("return BuildPipeline(sp, wayIn: true);");
        generated["Sample_App_ForecastBooked.g.cs"].Should()
            .Contain("new global::Elarion.Pipeline.ErrorUnionHandler<global::Sample.App.ForecastBooked.Command, string, "
                     + "global::Elarion.Abstractions.Result<string, global::Sample.App.Taken>>("
                     + "new global::Elarion.Abstractions.Pipeline.AsyncResolvedHandler<");
    }

    [Fact]
    public void Spec0088_FR001_AStreamOperation_IsRegisteredAsTheWayIn() {
        var tail = Run(out _)["Sample_App_Tail.stream.g.cs"];

        tail.Should().Contain(
                "typeof(global::Elarion.Abstractions.IStreamOperation<global::Sample.App.Tail.Request, string>), "
                + "sp => new global::Elarion.Pipeline.StreamOperation<global::Sample.App.Tail.Request, string>(Build(sp, wayIn: true))")
            .And.Contain("if (wayIn)")
            .And.NotContain("checksCaller", "without a resource rule, the stage is in the way in only (FR-007)");
    }

    [Fact]
    public void Spec0088_FR002_AHandlerThatIsNoOperation_GetsNoWayIn() {
        var generated = Run(out _);

        generated["Sample_App_Chore.g.cs"].Should().NotContain("IOperation<").And.NotContain("wayIn");
        generated["Sample_App_TailChores.stream.g.cs"].Should().NotContain("IStreamOperation<").And.NotContain("wayIn");
    }

    [Fact]
    public void Spec0088_FR001_TheGeneratedCode_RegistersBothWays_WithTheHandlersLifetime_AndNoWayInForAHandlerThatIsNoOperation() {
        Run(out var assembly);
        var services = new ServiceCollection();
        foreach (var registration in assembly.GetTypes().Where(static type => type.Name.EndsWith("Registration", StringComparison.Ordinal)))
        foreach (var method in registration.GetMethods(BindingFlags.Public | BindingFlags.Static)
                     .Where(static method => method.Name.StartsWith("Add", StringComparison.Ordinal)))
            method.Invoke(null, [services]);

        ShouldHaveBoth(services, assembly, "Ping", "Command", typeof(Result<string>), ServiceLifetime.Scoped);
        ShouldHaveBoth(services, assembly, "Open", "Query", typeof(Result<string>), ServiceLifetime.Scoped);
        ShouldHaveBoth(services, assembly, "Clock", "Query", typeof(Result<string>), ServiceLifetime.Singleton);
        ShouldHaveBoth(services, assembly, "Book", "Command", typeof(Result<string>), ServiceLifetime.Scoped);
        ShouldHaveBoth(services, assembly, "Forecast", "Command", typeof(Result<string>), ServiceLifetime.Scoped);
        var chore = assembly.GetType("Sample.App.Chore+Command", throwOnError: true)!;
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IHandler<,>).MakeGenericType(chore, typeof(Result<string>)));
        services.Should().NotContain(descriptor => descriptor.ServiceType.IsGenericType
                                                   && descriptor.ServiceType.GetGenericTypeDefinition() == typeof(IOperation<,>)
                                                   && descriptor.ServiceType.GetGenericArguments()[0] == chore);
        var tail = assembly.GetType("Sample.App.Tail+Request", throwOnError: true)!;
        Lifetime(services, typeof(IStreamOperation<,>).MakeGenericType(tail, typeof(string)))
            .Should().Be(Lifetime(services, typeof(IStreamHandler<,>).MakeGenericType(tail, typeof(string))));
        var tailChores = assembly.GetType("Sample.App.TailChores+Request", throwOnError: true)!;
        services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IStreamOperation<,>).MakeGenericType(tailChores, typeof(string)));
    }

    private static void ShouldHaveBoth(IServiceCollection services, Assembly assembly, string handler, string request,
        Type response, ServiceLifetime lifetime) {
        var requestType = assembly.GetType($"Sample.App.{handler}+{request}", throwOnError: true)!;
        Lifetime(services, typeof(IHandler<,>).MakeGenericType(requestType, response)).Should().Be(lifetime, handler);
        Lifetime(services, typeof(IOperation<,>).MakeGenericType(requestType, response)).Should().Be(lifetime, handler);
    }

    private static ServiceLifetime Lifetime(IServiceCollection services, Type serviceType) {
        return services.Should().ContainSingle(descriptor => descriptor.ServiceType == serviceType && !descriptor.IsKeyedService)
            .Which.Lifetime;
    }

    private static Dictionary<string, string> Run(out Assembly assembly) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "WayInGeneratorTests",
            [CSharpSyntaxTree.ParseText(Source, parseOptions, cancellationToken: Ct)],
            References(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
        [
            new DeclaredErrorGenerator().AsSourceGenerator(),
            new HandlerRegistrationGenerator().AsSourceGenerator(),
            new StreamHandlerRegistrationGenerator().AsSourceGenerator(),
            new ModuleDefaultServicesGenerator().AsSourceGenerator()
        ], parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, Ct);
        output.GetDiagnostics(Ct).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
        using var image = new MemoryStream();
        output.Emit(image, cancellationToken: Ct).Success.Should().BeTrue();
        assembly = Assembly.Load(image.ToArray());
        return driver.GetRunResult().Results.SelectMany(static result => result.GeneratedSources)
            .ToDictionary(static source => source.HintName, static source => source.SourceText.ToString());
    }

    private static IReadOnlyList<MetadataReference> References() {
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(static path => SharedMetadataReferences.FromFile(path));
        return tpa.Concat([
            SharedMetadataReferences.FromFile(typeof(IOperation<,>).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(OperationInvoker).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(ElarionValidationServiceCollectionExtensions).Assembly.Location)
        ]).ToArray();
    }
}
