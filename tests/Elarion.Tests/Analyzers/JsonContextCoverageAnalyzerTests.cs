using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// Covers ELRPC016 (<see cref="JsonContextCoverageAnalyzer"/>, ADR-0149): a module's <c>[Operation]</c> whose request or
/// response type no JSON context of the module lists or reaches is a build error.
/// </summary>
public sealed class JsonContextCoverageAnalyzerTests {
    private const string Usings =
        """
        using System.Collections.Generic;
        using System.Text.Json.Serialization;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Results;

        """;

    private const string Module =
        """
            [AppModule("Clients")]
            public static class ClientsModule;

        """;

    private const string GetClient =
        """
            [Operation("clients.get")]
            public sealed class GetClient : IHandler<GetClient.Query, Result<GetClient.Response>> {
                // A shape Elarion's generator does not describe, so the types are a context's to list.
                [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record Query(int Id) : IQuery;
                [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record Response(int Id, Address Address);
                public sealed record Address(string City);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
            }

        """;

    [Fact]
    public async Task ARequestAndAResponseNoContextLists_AreEachReportedAsErrors() {
        var diagnostics = await AnalyzeAsync(Usings + "namespace Sample {\n" + Module + GetClient +
            """
                public sealed record Other(int Id);

                [JsonSerializable(typeof(Other))]
                public sealed partial class ClientsJsonContext : JsonSerializerContext;
            }
            """);

        var reported = diagnostics.Where(d => d.Id == "ELRPC016").ToList();
        reported.Should().HaveCount(2);
        reported.Should().OnlyContain(d => d.Severity == DiagnosticSeverity.Error);
        reported.Select(d => d.GetMessage()).Should().Contain(m =>
                m.Contains("'GetClient' has the request type 'GetClient.Query'")
                && m.Contains("module 'Clients'")
                && m.Contains("[JsonSerializable(typeof(GetClient.Query))]")
                && m.Contains("does not describe ('GetClient.Query' has [JsonUnmappedMemberHandling])"))
            .And.Contain(m => m.Contains("response type 'GetClient.Response'"));

        // What the code fix needs: the type, the property name a nested type gets, and the context to add it to.
        var request = reported.Single(d => d.GetMessage().Contains("request type"));
        request.Properties[JsonContextCoverageAnalyzer.ContractTypeProperty].Should().Be("Sample.GetClient+Query");
        request.Properties[JsonContextCoverageAnalyzer.ContractTypeDisplayProperty]
            .Should().Be("global::Sample.GetClient.Query");
        request.Properties[JsonContextCoverageAnalyzer.TypeInfoPropertyNameProperty].Should().Be("GetClientQuery");
        request.Properties[JsonContextCoverageAnalyzer.ContextProperty].Should().Be("Sample.ClientsJsonContext");
        request.Properties[JsonContextCoverageAnalyzer.ModuleNameProperty].Should().Be("Clients");
        request.Properties[JsonContextCoverageAnalyzer.NamespaceProperty].Should().Be("Sample");
        request.Properties[JsonContextCoverageAnalyzer.ModuleTypeProperty].Should().Be("Sample.ClientsModule");
    }

    [Fact]
    public async Task ASettingsValueTypeTheGeneratorDoesNotDescribe_IsNotReported() {
        // The module's metadata takes its settings' value types when it can describe them; one it cannot may come from
        // the host's context, as before, so it is no build error.
        var diagnostics = await AnalyzeAsync(Usings + "namespace Sample {\n" + Module +
            """
                [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record Window(int From, int To);

                [Elarion.Abstractions.Settings.SettingDefinitions]
                internal static class ClientsSettings {
                    public static Elarion.Abstractions.Settings.SettingDefinition<Window> Quiet { get; } = null!;
                }
            }
            """);

        diagnostics.Should().NotContain(d => d.Id == "ELRPC016");
    }

    [Fact]
    public async Task AModuleWithoutAContext_IsReported_WithNoContextToAddTo() {
        var diagnostics = await AnalyzeAsync(Usings + "namespace Sample {\n" + Module + GetClient + "}");

        var reported = diagnostics.Where(d => d.Id == "ELRPC016").ToList();
        reported.Should().HaveCount(2);
        reported.Should().OnlyContain(d => !d.Properties.ContainsKey(JsonContextCoverageAnalyzer.ContextProperty));
    }

    [Fact]
    public async Task ListedTypes_AreNotReported() {
        var diagnostics = await AnalyzeAsync(Usings + "namespace Sample {\n" + Module + GetClient +
            """
                [JsonSerializable(typeof(GetClient.Query), TypeInfoPropertyName = "GetClientQuery")]
                [JsonSerializable(typeof(GetClient.Response), TypeInfoPropertyName = "GetClientResponse")]
                public sealed partial class ClientsJsonContext : JsonSerializerContext;
            }
            """);

        diagnostics.Should().NotContain(d => d.Id == "ELRPC016");
    }

    [Fact]
    public async Task AContextInASubNamespaceOfTheModule_Covers() {
        var diagnostics = await AnalyzeAsync(Usings + "namespace Sample {\n" + Module + GetClient + "}\n" +
            """
            namespace Sample.Serialization {
                [JsonSerializable(typeof(Sample.GetClient.Query))]
                [JsonSerializable(typeof(Sample.GetClient.Response))]
                internal sealed partial class ClientsJsonContext : JsonSerializerContext;
            }
            """);

        diagnostics.Should().NotContain(d => d.Id == "ELRPC016");
    }

    [Fact]
    public async Task AContextUnderNoModule_CoversNothing() {
        // Nothing the generator writes registers a context outside every module, so it cannot vouch for the types.
        var diagnostics = await AnalyzeAsync(Usings + "namespace Sample {\n" + Module + GetClient + "}\n" +
            """
            namespace Elsewhere {
                [JsonSerializable(typeof(Sample.GetClient.Query))]
                [JsonSerializable(typeof(Sample.GetClient.Response))]
                public sealed partial class HostJsonContext : JsonSerializerContext;
            }
            """);

        diagnostics.Where(d => d.Id == "ELRPC016").Should().HaveCount(2);
    }

    [Theory]
    [InlineData("List<GetClient.Response>")]
    [InlineData("GetClient.Response[]")]
    [InlineData("Envelope")]
    [InlineData("Base")]
    public async Task AResponseAListedTypeReaches_IsNotReported(string listed) {
        var diagnostics = await AnalyzeAsync(Usings + "namespace Sample {\n" + Module + GetClient +
            $$"""
                public sealed record Envelope(GetClient.Response? Item);

                [JsonDerivedType(typeof(Derived), "derived")]
                public abstract record Base;
                public sealed record Derived(IReadOnlyList<GetClient.Response> Items) : Base;

                [JsonSerializable(typeof(GetClient.Query))]
                [JsonSerializable(typeof({{listed}}))]
                public sealed partial class ClientsJsonContext : JsonSerializerContext;
            }
            """);

        diagnostics.Should().NotContain(d => d.Id == "ELRPC016");
    }

    [Fact]
    public async Task ACollectionOfAModuleType_IsCheckedAsAWhole() {
        // System.Text.Json needs metadata for List<Item> itself; listing Item alone does not give it.
        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Sample {
                [AppModule("Clients")]
                public static class ClientsModule;

                [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record Item(int Id);
                public sealed record Ping : IQuery;

                [Operation("clients.items")]
                public sealed class Items : IHandler<Ping, Result<List<Item>>> {
                    public ValueTask<Result<List<Item>>> HandleAsync(Ping request, CancellationToken ct) => default;
                }

                [JsonSerializable(typeof(Ping))]
                [JsonSerializable(typeof(Item))]
                public sealed partial class ClientsJsonContext : JsonSerializerContext;
            }
            """);

        var reported = diagnostics.Should().ContainSingle(d => d.Id == "ELRPC016").Subject;
        reported.GetMessage().Should().Contain("response type 'List<Item>'");
        reported.Properties[JsonContextCoverageAnalyzer.ContractTypeDisplayProperty]
            .Should().Be("global::System.Collections.Generic.List<global::Sample.Item>");
        reported.Properties.ContainsKey(JsonContextCoverageAnalyzer.ContractTypeProperty).Should().BeFalse();
    }

    [Fact]
    public async Task FrameworkTypes_AHandlerOnNoTransport_AndAHandlerOutsideEveryModule_AreNotReported() {
        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Sample {
                [AppModule("Sample")]
                public static class SampleModule;

                public sealed record Ping : ICommand;
                public sealed record Local(int Id) : IQuery;

                [Operation("ping")]
                public sealed class PingHandler : IHandler<Ping, Result<Unit>> {
                    public ValueTask<Result<Unit>> HandleAsync(Ping request, CancellationToken ct) => default;
                }

                [Operation("ids")]
                public sealed class IdsHandler : IHandler<Ping, Result<IReadOnlyList<int>>> {
                    public ValueTask<Result<IReadOnlyList<int>>> HandleAsync(Ping request, CancellationToken ct) => default;
                }

                [Operation("local", Transports = OperationTransports.None)]
                public sealed class InProcessOnly : IHandler<Local, Result<Unit>> {
                    public ValueTask<Result<Unit>> HandleAsync(Local request, CancellationToken ct) => default;
                }

                public sealed class NotExposed : IHandler<Local, Result<Unit>> {
                    public ValueTask<Result<Unit>> HandleAsync(Local request, CancellationToken ct) => default;
                }

                [JsonSerializable(typeof(Ping))]
                public sealed partial class SampleJsonContext : JsonSerializerContext;
            }

            namespace Host {
                public sealed record Status(int Code) : IQuery;

                // A handler under no module is the host's: its host contributes the context it needs.
                [Operation("status")]
                public sealed class GetStatus : IHandler<Status, Result<Status>> {
                    public ValueTask<Result<Status>> HandleAsync(Status request, CancellationToken ct) => default;
                }
            }
            """);

        diagnostics.Should().NotContain(d => d.Id == "ELRPC016");
    }

    [Fact]
    public async Task AModulePart_IsCheckedAgainstItsOwnContexts() {
        var diagnostics = await AnalyzeAsync(Usings +
            """
            [assembly: ModulePart("Clients")]

            namespace Clients.Export {
                [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record Export(string Csv);
                public sealed record ExportQuery(int Id) : IQuery;

                [Operation("clients.export")]
                public sealed class ExportClients : IHandler<ExportQuery, Result<Export>> {
                    public ValueTask<Result<Export>> HandleAsync(ExportQuery request, CancellationToken ct) => default;
                }

                [JsonSerializable(typeof(ExportQuery))]
                internal sealed partial class ExportJsonContext : JsonSerializerContext;
            }
            """);

        var reported = diagnostics.Should().ContainSingle(d => d.Id == "ELRPC016").Subject;
        reported.GetMessage().Should().Contain("response type 'Export'").And.Contain("module 'Clients'");
        reported.Properties[JsonContextCoverageAnalyzer.ContextProperty].Should().Be("Clients.Export.ExportJsonContext");
        reported.Properties[JsonContextCoverageAnalyzer.NamespaceProperty].Should().Be("Clients.Export");
        reported.Properties.ContainsKey(JsonContextCoverageAnalyzer.ModuleTypeProperty).Should().BeFalse();
    }

    [Fact]
    public async Task ATypeOfTheModulesContractAssembly_IsChecked_AndOneOfAnotherModuleIsNot() {
        var contract = CompileToImage(
            """
            [assembly: Elarion.Abstractions.Modules.ModuleContracts("Clients")]

            namespace Clients.Contract {
                [System.Text.Json.Serialization.JsonUnmappedMemberHandling(
                    System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
                public sealed record ClientRef(int Id) : Elarion.Abstractions.IQuery;
            }
            """,
            "Clients.Contract");
        var foreign = CompileToImage(
            """
            [assembly: Elarion.Abstractions.Modules.ModuleContracts("Billing")]

            namespace Billing.Contract {
                public sealed record Invoice(int Id);
            }
            """,
            "Billing.Contract");

        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Clients {
                [AppModule("Clients")]
                public static class ClientsModule;

                [Operation("clients.invoice")]
                public sealed class GetInvoice : IHandler<Clients.Contract.ClientRef, Result<Billing.Contract.Invoice>> {
                    public ValueTask<Result<Billing.Contract.Invoice>> HandleAsync(
                        Clients.Contract.ClientRef request, CancellationToken ct) => default;
                }
            }
            """,
            contract,
            foreign);

        var reported = diagnostics.Should().ContainSingle(d => d.Id == "ELRPC016").Subject;
        reported.GetMessage().Should().Contain("request type 'ClientRef'");
    }

    [Fact]
    public async Task Spec0127_FR014_AnEventOfTheContractAssembly_IsReportedAtItsModule_WhenTheGeneratorCannotDescribeIt() {
        var contract = CompileToImage(
            """
            [assembly: Elarion.Abstractions.Modules.ModuleContracts("Clients")]

            namespace Clients.Contract {
                public sealed record ClientAdded(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                public readonly record struct ClientSeen(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;
            }
            """,
            "Clients.Contract");

        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Clients {
                [AppModule("Clients")]
                public static class ClientsModule;
            }
            """,
            contract);

        diagnostics.Should().ContainSingle(d => d.Id == "ELRPC016").Which.GetMessage().Should().Contain("event type 'ClientSeen'");
    }

    [Fact]
    public async Task ATypeTheGeneratorDescribes_NeedsNoContext() {
        // Elarion's generator writes the metadata of these shapes into the module's registration (ADR-0149, stage two).
        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Sample {
                [AppModule("Clients")]
                public static class ClientsModule;

                public enum Tier { Free, Paid }

                [Operation("clients.get")]
                public sealed class GetClient : IHandler<GetClient.Query, Result<GetClient.Response>> {
                    public sealed record Query : IQuery { public required int Id { get; init; } }
                    public sealed record Response(int Id, string? Name, Tier Tier, IReadOnlyList<Line> Lines,
                        Dictionary<string, decimal> Totals);
                    public sealed record Line(string Sku, int? Count);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
                }
            }
            """);

        diagnostics.Should().NotContain(d => d.Id == "ELRPC016");
    }

    [Fact]
    public async Task ADictionaryKeyedByAnEnumWithSystemTextJsonsEnumConverter_IsDescribed_AnotherConverterIsNot() {
        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Sample {
                [AppModule("Clients")]
                public static class ClientsModule;

                [JsonConverter(typeof(JsonStringEnumConverter<Tier>))]
                public enum Tier { Basic, Gold }

                [JsonConverter(typeof(JsonNumberEnumConverter<Rank>))]
                public enum Rank { Low, High }

                [JsonConverter(typeof(JsonStringEnumConverter))]
                public enum Region { North, South }

                [JsonConverter(typeof(SizeConverter))]
                public enum Size { Small, Large }

                public sealed class SizeConverter : JsonConverter<Size> {
                    public override Size Read(ref System.Text.Json.Utf8JsonReader reader, System.Type type,
                        System.Text.Json.JsonSerializerOptions options) => default;

                    public override void Write(System.Text.Json.Utf8JsonWriter writer, Size value,
                        System.Text.Json.JsonSerializerOptions options) { }
                }

                [Operation("clients.tiers")]
                public sealed class CountTiers : IHandler<CountTiers.Query, Result<CountTiers.Response>> {
                    public sealed record Query(int Year) : IQuery;
                    public sealed record Response(
                        IReadOnlyDictionary<Tier, int> Tiers, Dictionary<Rank, int> Ranks, IDictionary<Region, int> Regions);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
                }

                [Operation("clients.sizes")]
                public sealed class CountSizes : IHandler<CountSizes.Query, Result<CountSizes.Response>> {
                    public sealed record Query(int Year) : IQuery;
                    public sealed record Response(Dictionary<Size, int> Sizes);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
                }
            }
            """);

        // A custom converter need not write a property name, so a dictionary keyed by its enum stays a context's to list.
        diagnostics.Where(d => d.Id == "ELRPC016").Should().ContainSingle()
            .Which.GetMessage().Should().Contain("'CountSizes' has the response type 'CountSizes.Response'")
            .And.Contain("'Dictionary<Size, int>' has a key that is not a primitive or an enum");
    }

    [Theory]
    [InlineData("Elarion.Abstractions.Paging.OffsetPage<Item>")]
    [InlineData("Elarion.Abstractions.Paging.Page<Item>")]
    [InlineData("Batch<Item>")]
    public async Task AGenericResponseTheGeneratorDescribes_NeedsNoContext(string response) {
        var diagnostics = await AnalyzeAsync(Usings + PagedModule(response, "public sealed record Item(int Id);"));

        diagnostics.Should().NotContain(d => d.Id == "ELRPC016");
    }

    [Theory]
    [InlineData("Elarion.Abstractions.Paging.OffsetPage<Item>", "public readonly record struct Item(int Id);", "'Item' is a struct")]
    [InlineData("Endless<Item>", "public sealed record Item(int Id);", "reaches itself with ever deeper type arguments")]
    [InlineData("Doubling<Item>", "public sealed record Item(int Id);", "reaches itself with ever deeper type arguments")]
    public async Task AGenericResponseThatReachesSomethingElse_IsReportedWithTheReason(
        string response, string item, string reason) {
        var diagnostics = await AnalyzeAsync(Usings + PagedModule(response, item));

        diagnostics.Should().ContainSingle(d => d.Id == "ELRPC016").Subject.GetMessage().Should().Contain(reason);
    }

    private static string PagedModule(string response, string item) {
        return $$"""
            namespace Sample {
                [AppModule("Clients")]
                public static class ClientsModule;

                {{item}}
                public sealed record Batch<T> { public required IReadOnlyList<T> Items { get; init; } }
                public sealed record Endless<T> { public Endless<List<T>>? Next { get; init; } }
                public sealed record Doubling<T> {
                    public Doubling<List<T>>? Left { get; init; }
                    public Doubling<HashSet<T>>? Right { get; init; }
                }
                public sealed record Ping : IQuery;

                [Operation("clients.items")]
                public sealed class Items : IHandler<Ping, Result<{{response}}>> {
                    public ValueTask<Result<{{response}}>> HandleAsync(Ping request, CancellationToken ct) => default;
                }
            }
            """;
    }

    [Fact]
    public async Task AnEventAndADurableObjectsStateTheGeneratorCannotDescribe_AreReportedWhereTheyAreDeclared() {
        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Sample {
                [AppModule("Clients")]
                public static class ClientsModule;

                public readonly record struct ClientMoved(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                public sealed class Standing {
                    [JsonExtensionData] public Dictionary<string, object>? Rest { get; set; }
                }

                [Elarion.Abstractions.DurableObjects.DurableObject("standing")]
                public sealed class CustomerStanding(Elarion.Abstractions.DurableObjects.IDurableObjectContext<string, Standing> self);
            }
            """);

        var reported = diagnostics.Where(d => d.Id == "ELRPC016").ToList();
        reported.Should().HaveCount(2);
        reported.Should().Contain(d =>
            d.GetMessage().Contains("'ClientMoved' has the event type 'ClientMoved'")
            && d.GetMessage().Contains("'ClientMoved' is a struct"));
        reported.Should().Contain(d =>
            d.GetMessage().Contains("'CustomerStanding' has the durable object state type 'Standing'")
            && d.GetMessage().Contains("[JsonExtensionData]"));
    }

    [Fact]
    public async Task Spec0068_FR001_AJobsCommand_IsChecked_AsItIsStored_EvenOnNoTransport() {
        // A job's command is stored as JSON (ADR-0221): a shape the generator does not describe needs a context, though
        // the handler is on no transport; its response is not stored, so it is not checked.
        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Sample {
                [AppModule("Sample")]
                public static class SampleModule;

                [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record Deploy(int Id) : ICommand;
                [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record Outcome(int Id);

                [Elarion.Abstractions.Jobs.Job("stacks.deploy")]
                public sealed class DeployHandler : IHandler<Deploy, Result<Outcome>> {
                    public ValueTask<Result<Outcome>> HandleAsync(Deploy request, CancellationToken ct) => default;
                }

                public sealed record Other(int Id);

                [JsonSerializable(typeof(Other))]
                public sealed partial class SampleJsonContext : JsonSerializerContext;
            }
            """);

        diagnostics.Where(d => d.Id == "ELRPC016").Should().ContainSingle()
            .Which.GetMessage().Should().Contain("request type 'Deploy'");
    }

    [Fact]
    public async Task Spec0082_AJobsSavedState_IsChecked_AtTheCall_WhereTheGeneratorCannotDescribeIt() {
        // A job's state is stored as JSON at SaveAsync<T> (spec 0082): the generator describes the state of the module's
        // calls, so a describable type needs no context, and one it cannot describe is reported at the call that names it.
        var diagnostics = await AnalyzeAsync(Usings +
            """
            namespace Sample {
                [AppModule("Exports")]
                public static class ExportsModule;

                public sealed record Cursor(int Page);
                [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record Strict(int Page);
                [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] public sealed record Listed(int Page);

                public sealed record Export(int Id) : ICommand;

                [Elarion.Abstractions.Jobs.Job("exports.run")]
                public sealed class ExportHandler(Elarion.Abstractions.Jobs.IJobContext job) : IHandler<Export> {
                    public async ValueTask<Result> HandleAsync(Export request, CancellationToken ct) {
                        await job.SaveAsync(new Cursor(1), ct);
                        await job.LoadAsync<Strict>(ct);
                        await job.SaveAsync(new Listed(1), ct);
                        return Result.Success();
                    }
                }

                [JsonSerializable(typeof(Listed))]
                public sealed partial class ExportsJsonContext : JsonSerializerContext;
            }
            """);

        var reported = diagnostics.Where(d => d.Id == "ELRPC016").Should().ContainSingle().Subject;
        reported.GetMessage().Should().Contain("'ExportHandler' has the job state type 'Strict'")
            .And.Contain("[JsonUnmappedMemberHandling]");
        reported.Location.SourceTree!.GetText(TestContext.Current.CancellationToken).ToString(reported.Location.SourceSpan)
            .Should().Be("job.LoadAsync<Strict>(ct)");
        reported.Properties[JsonContextCoverageAnalyzer.ContextProperty].Should().Be("Sample.ExportsJsonContext");
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source, params MetadataReference[] references) {
        var compilation = CSharpCompilation.Create(
            "JsonContextCoverageAnalyzerTests",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))],
            CreateMetadataReferences().Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        // The context is incomplete until System.Text.Json's generator adds its other half, which does not run here
        // (CS0534, CS7036); every other error is a mistake in the test source.
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.Id is not ("CS0534" or "CS7036"))
            .Should().BeEmpty();

        return await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new JsonContextCoverageAnalyzer()))
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }

    private static MetadataReference CompileToImage(string source, string assemblyName) {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var image = new MemoryStream();
        var result = compilation.Emit(image, cancellationToken: TestContext.Current.CancellationToken);
        result.Success.Should().BeTrue(string.Join("\n", result.Diagnostics));
        return MetadataReference.CreateFromImage(image.ToArray());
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
