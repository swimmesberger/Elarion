using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Generators;
using Elarion.Generators.CodeFixes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// Covers the ELRPC016 code fix (<see cref="JsonContextCoverageCodeFixProvider"/>, ADR-0149): it adds the missing
/// <c>[JsonSerializable]</c> line to the module's context, or creates the context beside the module class.
/// </summary>
public sealed class JsonContextCoverageCodeFixTests {
    private const string Handler =
        """
        using System.Collections.Generic;
        using System.Text.Json.Serialization;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;

        namespace Sample.Clients.Handlers;

        // [JsonUnmappedMemberHandling] is a shape Elarion's generator does not describe, so these stay a context's to list.
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record Item(int Id);

        [Operation("clients.get")]
        public sealed class GetClient : IHandler<GetClient.Query, Result<GetClient.Response>> {
            [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record Query(int Id) : IQuery;
            [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record Response(int Id, string Name);
            public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
        }

        [Operation("clients.items")]
        public sealed class ListItems : IHandler<GetClient.Query, Result<List<Item>>> {
            public ValueTask<Result<List<Item>>> HandleAsync(GetClient.Query request, CancellationToken ct) => default;
        }
        """;

    private const string Module =
        """
        using Elarion.Abstractions.Modules;

        namespace Sample.Clients;

        [AppModule("Clients")]
        public static partial class ClientsModule;
        """;

    private const string Context =
        """
        using System.Text.Json.Serialization;
        using Sample.Clients.Handlers;

        namespace Sample.Clients;

        [JsonSerializable(typeof(GetClient.Query), TypeInfoPropertyName = "GetClientQuery")]
        internal sealed partial class ClientsJsonContext : JsonSerializerContext;
        """;

    [Fact]
    public async Task AddsTheLineToTheModulesContext_NamingANestedTypesMetadata() {
        var solution = CreateSolution(Context);

        solution = await FixAsync(solution, "response type 'GetClient.Response'");

        var context = await Text(solution, "ClientsJsonContext.cs");
        context.Should().Contain(
            """
            [JsonSerializable(typeof(GetClient.Query), TypeInfoPropertyName = "GetClientQuery")]
            [JsonSerializable(typeof(GetClient.Response), TypeInfoPropertyName = "GetClientResponse")]
            internal sealed partial class ClientsJsonContext : JsonSerializerContext;
            """);
    }

    [Fact]
    public async Task AddsACollectionResponseAsAWhole_WithoutAPropertyName() {
        var solution = CreateSolution(Context);

        solution = await FixAsync(solution, "response type 'List<Item>'");

        (await Text(solution, "ClientsJsonContext.cs")).Should().Contain("[JsonSerializable(typeof(List<Item>))]")
            .And.Contain("using System.Collections.Generic;");
    }

    [Fact]
    public async Task CreatesTheContextBesideTheModuleClass_WhenTheModuleHasNone() {
        var solution = CreateSolution(context: null);

        solution = await FixAsync(solution, "request type 'GetClient.Query'");

        var created = solution.Projects.Single().Documents.Single(d => d.Name == "ClientsJsonContext.cs");
        created.Folders.Should().Equal("Modules", "Clients");
        var text = (await created.GetTextAsync(TestContext.Current.CancellationToken)).ToString().ReplaceLineEndings("\n");
        text.Should().Be(
            """
            using System.Text.Json.Serialization;
            using Sample.Clients.Handlers;

            namespace Sample.Clients;

            [JsonSerializable(typeof(GetClient.Query), TypeInfoPropertyName = "GetClientQuery")]
            internal sealed partial class ClientsJsonContext : JsonSerializerContext;

            """);

        // The created context is the module's: the remaining diagnostics now name it as the context to add to.
        var remaining = await AnalyzeAsync(solution);
        remaining.Should().NotContain(d => d.GetMessage().Contains("request type 'GetClient.Query'"));
        remaining.Should().NotBeEmpty()
            .And.OnlyContain(d => d.Properties[JsonContextCoverageAnalyzer.ContextProperty] == "Sample.Clients.ClientsJsonContext");
    }

    [Fact]
    public async Task FixingEveryDiagnostic_LeavesNone() {
        var solution = CreateSolution(Context);

        for (var round = 0; round < 5; round++) {
            var diagnostics = await AnalyzeAsync(solution);
            if (diagnostics.IsEmpty)
                break;

            solution = await FixAsync(solution, diagnostics[0].GetMessage());
        }

        (await AnalyzeAsync(solution)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Invoicing", "InvoicingJsonContext")]
    [InlineData("time-tracking", "TimeTrackingJsonContext")]
    [InlineData("2fa", "_2faJsonContext")]
    public void AContextIsNamedAfterItsModule(string module, string expected) {
        JsonContextCoverageCodeFixProvider.ContextClassName(module).Should().Be(expected);
    }

    private static Solution CreateSolution(string? context) {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            projectId,
            VersionStamp.Create(),
            "Sample",
            "Sample",
            LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            parseOptions: new CSharpParseOptions(LanguageVersion.Preview),
            metadataReferences: CreateMetadataReferences()));

        solution = solution
            .AddDocument(DocumentId.CreateNewId(projectId), "ClientsModule.cs", SourceText.From(Module),
                ["Modules", "Clients"])
            .AddDocument(DocumentId.CreateNewId(projectId), "GetClient.cs", SourceText.From(Handler),
                ["Modules", "Clients", "Handlers"]);
        if (context is not null)
            solution = solution.AddDocument(DocumentId.CreateNewId(projectId), "ClientsJsonContext.cs",
                SourceText.From(context), ["Modules", "Clients"]);

        return solution;
    }

    private static async Task<Solution> FixAsync(Solution solution, string messagePart) {
        var ct = TestContext.Current.CancellationToken;
        var diagnostic = (await AnalyzeAsync(solution)).First(d => d.GetMessage().Contains(messagePart));
        var document = solution.GetDocument(diagnostic.Location.SourceTree)!;

        var actions = new List<CodeAction>();
        var context = new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), ct);
        await new JsonContextCoverageCodeFixProvider().RegisterCodeFixesAsync(context);
        actions.Should().ContainSingle();

        var operations = await actions[0].GetOperationsAsync(ct);
        return operations.OfType<ApplyChangesOperation>().Single().ChangedSolution;
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(Solution solution) {
        var ct = TestContext.Current.CancellationToken;
        var compilation = (await solution.Projects.Single().GetCompilationAsync(ct))!;

        // The context is incomplete until System.Text.Json's generator adds its other half (CS0534, CS7036); every
        // other error is a mistake in the source or in the fix.
        compilation.GetDiagnostics(ct)
            .Where(d => d.Severity == DiagnosticSeverity.Error && d.Id is not ("CS0534" or "CS7036"))
            .Should().BeEmpty();

        var diagnostics = await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new JsonContextCoverageAnalyzer()))
            .GetAnalyzerDiagnosticsAsync(ct);
        return diagnostics.Where(d => d.Id == JsonContextCoverageAnalyzer.DiagnosticId).ToImmutableArray();
    }

    private static async Task<string> Text(Solution solution, string name) {
        var text = await solution.Projects.Single().Documents.Single(d => d.Name == name)
            .GetTextAsync(TestContext.Current.CancellationToken);
        return text.ToString().ReplaceLineEndings("\n");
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
