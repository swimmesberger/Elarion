using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Abstractions.Generators;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// ELRPC034 (ADR-0210): naming <c>IHandler&lt;TRequest, X&gt;</c> with a result the request's handler does not answer
/// is an error. A handler that gains a declared error changes the type it is registered under, and a caller that
/// still names the old one would compile, switch exhaustively over the old cases, and fail when it is resolved.
/// </summary>
public sealed class HandlerResultAnalyzerTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    // A handler with two declared errors, its request nested in it as the idiom has it.
    private const string Handler =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;

        namespace Sample {
            public sealed record Order(int Id);

            [DeclaredError("orders.not_found", ErrorKind.NotFound)]
            public sealed partial record NotFound(int Id);

            [DeclaredError("orders.closed", ErrorKind.Conflict)]
            public sealed partial record Closed;

            public sealed class GetOrder : IHandler<GetOrder.Query, Result<Order, NotFound, Closed>> {
                public sealed record Query(int Id);

                public ValueTask<Result<Order, NotFound, Closed>> HandleAsync(Query query, CancellationToken ct) => default;
            }
        }

        """;

    private static string Caller(string handlerType) {
        return $$"""
                 namespace Sample.Callers {
                     using Elarion.Abstractions;

                     public sealed class Caller({{handlerType}} getOrder) {
                         public object Handler => getOrder;
                     }
                 }
                 """;
    }

    [Fact]
    public async Task TheResultTheHandlerUsedToAnswer_IsAnError_ThatNamesWhatIsRegistered() {
        // GetOrder gained Closed. The caller compiles and its switch over the two older cases is exhaustive.
        var diagnostics = await AnalyzeAsync(Handler + Caller("IHandler<GetOrder.Query, Result<Order, NotFound>>"));

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("ELRPC034");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Be(
            "'GetOrder' answers 'GetOrder.Query' with 'Result<Order, NotFound, Closed>', so 'IHandler<GetOrder.Query, "
            + "Result<Order, NotFound>>' is not registered and resolving it fails at run time; name "
            + "'IHandler<GetOrder.Query, Result<Order, NotFound, Closed>>', or 'IHandler<GetOrder.Query, Result<Order>>' "
            + "to read a failure as an AppError");
        diagnostic.Location.SourceTree!.GetText(Ct).ToString(diagnostic.Location.SourceSpan)
            .Should().Be("IHandler<GetOrder.Query, Result<Order, NotFound>>");
    }

    [Theory]
    // The handler's own result, and Result<T>, which the transports resolve.
    [InlineData("IHandler<GetOrder.Query, Result<Order, NotFound, Closed>>")]
    [InlineData("IHandler<GetOrder.Query, Result<Order>>")]
    [InlineData("Elarion.Abstractions.IHandler<Sample.GetOrder.Query, Elarion.Abstractions.Result<Sample.Order>>")]
    public async Task TheResultsTheHandlerIsRegisteredUnder_AreNotReported(string handlerType) {
        var diagnostics = await AnalyzeAsync(Handler + Caller(handlerType));

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    // The cases in another order are another type, and so is another value.
    [InlineData("IHandler<GetOrder.Query, Result<Order, Closed, NotFound>>")]
    [InlineData("IHandler<GetOrder.Query, Result<Order, Closed>>")]
    [InlineData("IHandler<GetOrder.Query, Result<int>>")]
    public async Task AnyOtherResult_IsReported(string handlerType) {
        var diagnostics = await AnalyzeAsync(Handler + Caller(handlerType));

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELRPC034");
    }

    [Fact]
    public async Task AHandlerThatLostItsDeclaredErrors_IsReportedToACallerThatStillNamesThem() {
        var diagnostics = await AnalyzeAsync(
            Handler.Replace("Result<Order, NotFound, Closed>", "Result<Order>")
            + Caller("IHandler<GetOrder.Query, Result<Order, NotFound>>"));

        diagnostics.Should().ContainSingle().Which.GetMessage().Should().EndWith(
            "resolving it fails at run time; name 'IHandler<GetOrder.Query, Result<Order>>'");
    }

    [Fact]
    public async Task ANameInsideAnExpression_IsReportedAsWell() {
        var diagnostics = await AnalyzeAsync(Handler +
            """
            namespace Sample.Callers {
                using System;
                using Elarion.Abstractions;

                public static class Resolves {
                    public static object? Get(IServiceProvider services) {
                        return services.GetService(typeof(IHandler<GetOrder.Query, Result<Order, NotFound>>));
                    }
                }
            }
            """);

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELRPC034");
    }

    [Fact]
    public async Task AnImplementation_IsNotACaller() {
        // A stand-in for the handler, as a test writes one: what it implements is its own business.
        var diagnostics = await AnalyzeAsync(Handler +
            """
            namespace Sample.Callers {
                using System.Threading;
                using System.Threading.Tasks;
                using Elarion.Abstractions;

                public abstract class StandIn : IHandler<GetOrder.Query, Result<Order, NotFound>> {
                    public abstract ValueTask<Result<Order, NotFound>> HandleAsync(GetOrder.Query query, CancellationToken ct);
                }
            }
            """);

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task AResultWithoutDeclaredErrorsOnEitherSide_IsNotThisRules() {
        var diagnostics = await AnalyzeAsync(
            Handler.Replace("Result<Order, NotFound, Closed>", "Result<Order>")
            + Caller("IHandler<GetOrder.Query, Result<int>>"));

        diagnostics.Should().BeEmpty();
    }

    // A request that is declared beside its handler, not in it.
    private const string HandlerBesideItsRequest =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;

        namespace Sample {
            public sealed record Order(int Id);
            public sealed record CloseOrder(int Id);

            [DeclaredError("orders.closed", ErrorKind.Conflict)]
            public sealed partial record Closed;

            public sealed class CloseOrderHandler : IHandler<CloseOrder, Result<Order, Closed>> {
                public ValueTask<Result<Order, Closed>> HandleAsync(CloseOrder command, CancellationToken ct) => default;
            }
        }

        """;

    [Fact]
    public async Task ARequestBesideItsHandler_IsFoundInItsOwnAssembly() {
        var diagnostics = await AnalyzeAsync(
            HandlerBesideItsRequest + Caller("IHandler<CloseOrder, Result<Order, Closed, AppliedTwice>>")
            + """

              namespace Sample.Callers {
                  [Elarion.Abstractions.DeclaredError("orders.applied_twice", Elarion.Abstractions.ErrorKind.Conflict)]
                  public sealed partial record AppliedTwice;
              }
              """);

        diagnostics.Should().ContainSingle().Which.GetMessage().Should().StartWith(
            "'CloseOrderHandler' answers 'CloseOrder' with 'Result<Order, Closed>'");
    }

    [Fact]
    public async Task ARequestWithSeveralHandlers_IsNotChecked() {
        // An event with its consumers: each is registered under a key, and none is a caller's to name by type.
        var diagnostics = await AnalyzeAsync(
            HandlerBesideItsRequest
            + """
              namespace Sample {
                  public sealed class AnotherConsumer : IHandler<CloseOrder, Result<Order>> {
                      public ValueTask<Result<Order>> HandleAsync(CloseOrder command, CancellationToken ct) => default;
                  }
              }

              """
            + Caller("IHandler<CloseOrder, Result<int, Closed>>"));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task AHandlerInAReferencedAssembly_IsFoundThroughItsNestedRequest() {
        // A test project, or a host, that resolves a module's handler directly.
        var module = Compile("Sample.Module", Handler, []);
        using var image = new MemoryStream();
        module.Emit(image, cancellationToken: Ct).Success.Should().BeTrue();

        var diagnostics = await AnalyzeAsync(
            "using Sample;\n" + Caller("IHandler<GetOrder.Query, Result<Order, NotFound>>"),
            MetadataReference.CreateFromImage(image.ToArray()));

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELRPC034");
    }

    [Fact]
    public async Task ARequestOfAReferencedAssembly_WithAStandInHere_IsNotChecked() {
        // The request is not nested in its handler, so the handler in the other assembly is not known here, and the
        // stand-in this assembly declares for it is not taken for the handler.
        var module = Compile("Sample.Module", HandlerBesideItsRequest, []);
        using var image = new MemoryStream();
        module.Emit(image, cancellationToken: Ct).Success.Should().BeTrue();

        var diagnostics = await AnalyzeAsync(
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Sample;

            namespace Sample.Tests {
                public sealed class StandIn : IHandler<CloseOrder, Result<Order>> {
                    public ValueTask<Result<Order>> HandleAsync(CloseOrder command, CancellationToken ct) => default;
                }

                public sealed class Caller(IHandler<CloseOrder, Result<Order, Closed>> closeOrder) {
                    public object Handler => closeOrder;
                }
            }
            """,
            MetadataReference.CreateFromImage(image.ToArray()));

        diagnostics.Should().BeEmpty();
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, params MetadataReference[] references) {
        var compilation = Compile("HandlerResultAnalyzerTests", source, references);
        compilation.GetDiagnostics(Ct).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty("the rule reports what compiles");

        var withAnalyzers = compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new HandlerResultAnalyzer()));
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync(Ct);
    }

    // The declared errors get their members as in an application, so the results over them are valid types.
    private static Compilation Compile(string assemblyName, string source, MetadataReference[] references) {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, ParseOptions, cancellationToken: Ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path))
                .Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CSharpGeneratorDriver.Create(new DeclaredErrorGenerator())
            .WithUpdatedParseOptions(ParseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, Ct);
        return output;
    }
}
