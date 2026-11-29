using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// Covers ELSG020 (<see cref="ServiceSelfRegistrationAnalyzer"/>): a class the container creates injects a
/// <c>[Service]</c> class that is registered only under its interfaces.
/// </summary>
public sealed class ServiceSelfRegistrationAnalyzerTests {
    private const string Usings =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Results;

        """;

    [Fact]
    public async Task AServiceInjectingAClassRegisteredOnlyAsItsInterface_IsWarned() {
        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Sample {
                public interface IApprovalWorkflow { }

                [Service]
                public sealed class ApprovalWorkflow : IApprovalWorkflow { }

                [Service]
                public sealed class Approvals(ApprovalWorkflow workflow) { }
            }
            """);

        var warning = diagnostics.Should().ContainSingle(d => d.Id == "ELSG020").Which;
        warning.Severity.Should().Be(DiagnosticSeverity.Warning);
        warning.GetMessage().Should().Contain("'Approvals' injects 'ApprovalWorkflow'")
            .And.Contain("'IApprovalWorkflow'").And.Contain("AsSelf = true");
    }

    [Fact]
    public async Task AHandlerInjectingIt_IsWarned() {
        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Sample {
                public interface IApprovalWorkflow { }

                [Service]
                public sealed class ApprovalWorkflow : IApprovalWorkflow { }

                public sealed record Approve : ICommand;

                public sealed class ApproveHandler(ApprovalWorkflow workflow) : IHandler<Approve, Result<Unit>> {
                    public ValueTask<Result<Unit>> HandleAsync(Approve request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<Unit>.Success(Unit.Value));
                }
            }
            """);

        diagnostics.Should().ContainSingle(d => d.Id == "ELSG020");
    }

    [Theory]
    [InlineData("[Service(AsSelf = true)]", ": IApprovalWorkflow", "ApprovalWorkflow")]
    [InlineData("[Service(typeof(ApprovalWorkflow))]", ": IApprovalWorkflow", "ApprovalWorkflow")]
    [InlineData("[Service]", "", "ApprovalWorkflow")]
    [InlineData("[Service]", ": IApprovalWorkflow", "IApprovalWorkflow")]
    public async Task ResolvableInjections_AreNotWarned(string attribute, string interfaces, string injected) {
        var diagnostics = await AnalyzeAsync(Usings +
            $$"""
            namespace Sample {
                public interface IApprovalWorkflow { }

                {{attribute}}
                public sealed class ApprovalWorkflow {{interfaces}} { }

                [Service]
                public sealed class Approvals({{injected}} workflow) { }
            }
            """);

        diagnostics.Should().NotContain(d => d.Id == "ELSG020");
    }

    [Fact]
    public async Task AClassTheContainerDoesNotCreate_IsNotWarned() {
        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Sample {
                public interface IApprovalWorkflow { }

                [Service]
                public sealed class ApprovalWorkflow : IApprovalWorkflow { }

                public sealed class CreatedByHand(ApprovalWorkflow workflow) { }
            }
            """);

        diagnostics.Should().NotContain(d => d.Id == "ELSG020");
    }

    [Fact]
    public async Task AServiceFromAReferencedAssembly_IsChecked() {
        var library = CSharpCompilation.Create(
            "ServiceLibrary",
            [CSharpSyntaxTree.ParseText(Usings +
                """
                namespace Library {
                    public interface IApprovalWorkflow { }

                    [Service]
                    public sealed class ApprovalWorkflow : IApprovalWorkflow { }
                }
                """, cancellationToken: TestContext.Current.CancellationToken)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        library.Emit(image, cancellationToken: TestContext.Current.CancellationToken).Success.Should().BeTrue();

        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Sample {
                [Service]
                public sealed class Approvals(Library.ApprovalWorkflow workflow) { }
            }
            """, MetadataReference.CreateFromImage(image.ToArray()));

        diagnostics.Should().ContainSingle(d => d.Id == "ELSG020");
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, params MetadataReference[] extra) {
        var compilation = CSharpCompilation.Create(
            "ServiceSelfRegistrationAnalyzerTests",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))],
            CreateMetadataReferences().Concat(extra),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        return await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new ServiceSelfRegistrationAnalyzer()))
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();

        return trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
