using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Serialization;
using Elarion.JsonRpc;
using Elarion.Tests.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Elarion.Schema;

namespace Elarion.Tests.JsonRpc;

/// <summary>
/// The operation schema of the operation wire (ADR-0161, ADR-0162, spec 0034): the prefix the host mapped the
/// operations at, the module of each operation, and the export of one module's operations and vocabulary, also from a
/// built host's services (ADR-0202, spec 0051).
/// </summary>
public sealed class ModuleSchemaExportTests {
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record PingRequest(string Message);

    private sealed record PingResponse(string Message);

    private static OperationDispatcher Dispatcher() {
        return new OperationDispatcher()
            .MapDelegate<PingRequest, PingResponse>("invoices.create", Echo, OperationTransports.Rpc,
                client: new OperationClientMetadata { Module = "Billing" })
            .MapDelegate<PingRequest, PingResponse>("shipments.create", Echo, OperationTransports.Rpc,
                client: new OperationClientMetadata { Module = "Shipping" })
            .MapDelegate<PingRequest, PingResponse>("billing.mcpOnly", Echo, OperationTransports.Mcp,
                client: new OperationClientMetadata { Module = "Billing" })
            .MapDelegate<PingRequest, PingResponse>("hand.wired", Echo, OperationTransports.Rpc)
            .Freeze();
    }

    private static ValueTask<Result<PingResponse>> Echo(PingRequest request, IServiceProvider _, CancellationToken __) {
        return ValueTask.FromResult<Result<PingResponse>>(new PingResponse(request.Message));
    }

    private static OperationSchemaExportOptions Vocabulary(string? module = null, string? prefix = null) {
        return new OperationSchemaExportOptions {
            Module = module,
            Prefix = prefix,
            ClientCapabilities = new ClientCapabilityManifest {
                Modules = [
                    new ClientModuleManifest { Name = "Billing", Enabled = true },
                    new ClientModuleManifest { Name = "Shipping", Enabled = true }
                ]
            },
            FeatureFlags = new StubFeatureFlagCatalog(
                StubFeatureFlagCatalog.Flag("late-fees", "Billing"),
                StubFeatureFlagCatalog.Flag("tracking", "Shipping")),
            PermissionCatalog = new TwoModuleCatalog(),
            ClientConstants = [
                new ModuleClientConstants {
                    Module = "Billing",
                    Constants = [new ClientConstant { Name = "maxLines", Type = typeof(int), GetValue = static () => 10 }]
                },
                new ModuleClientConstants {
                    Module = "Shipping",
                    Constants = [new ClientConstant { Name = "maxParcels", Type = typeof(int), GetValue = static () => 3 }]
                }
            ]
        };
    }

    private static JsonNode Export(OperationSchemaExportOptions? exportOptions) {
        return JsonNode.Parse(OperationSchemaExporter.Generate(Dispatcher(), Options, exportOptions))!;
    }

    [Fact]
    public void TheSchema_ExportsTheOperationWiresOperations_UnderItsTitle() {
        var schema = Export(null);

        schema["title"]!.GetValue<string>().Should().Be("Elarion operation schema");
        schema["methods"]!.AsObject().Select(static m => m.Key)
            .Should().Equal("hand.wired", "invoices.create", "shipments.create");
    }

    [Fact]
    public void ThePrefix_IsWritten_WhereTheHostMappedTheOperations() {
        var schema = Export(new OperationSchemaExportOptions { Prefix = "/api/ops" });

        schema["prefix"]!.GetValue<string>().Should().Be("/api/ops");
        schema.AsObject().Select(static p => p.Key).Should().StartWith(["$schema", "title", "prefix", "methods"]);
    }

    [Fact]
    public void WithoutAPrefix_TheSchemaHasNone() {
        Export(null).AsObject().ContainsKey("prefix").Should().BeFalse();
    }

    [Fact]
    public void EachOperation_NamesItsModule() {
        var methods = Export(null)["methods"]!;

        methods["invoices.create"]!["module"]!.GetValue<string>().Should().Be("Billing");
        methods["shipments.create"]!["module"]!.GetValue<string>().Should().Be("Shipping");
        methods["hand.wired"]!.AsObject().ContainsKey("module").Should().BeFalse();
    }

    [Fact]
    public void OneModulesExport_HoldsItsOperationsOnly_AndNamesTheModule() {
        var schema = Export(Vocabulary(module: "Billing"));

        schema["module"]!.GetValue<string>().Should().Be("Billing");
        schema["methods"]!.AsObject().Select(static m => m.Key).Should().Equal("invoices.create");
    }

    [Fact]
    public void OneModulesExport_HoldsItsVocabularyOnly() {
        var schema = Export(Vocabulary(module: "Billing"));

        var capabilities = schema["capabilities"]!;
        capabilities["modules"]!.AsObject().Select(static m => m.Key).Should().Equal("Billing");
        capabilities["modules"]!["Billing"]!["features"]!.AsArray().Select(static f => f!.GetValue<string>())
            .Should().Equal("late-fees");
        capabilities["permissions"]!.AsArray().Select(static p => p!["permission"]!.GetValue<string>())
            .Should().Equal("invoices.create");
        capabilities["roles"]!.AsArray().Select(static r => r!.GetValue<string>()).Should().Equal("clerk");
        schema["constants"]!.AsObject().Select(static c => c.Key).Should().Equal("billing");
    }

    [Fact]
    public void TheWholeExport_HoldsEveryModulesVocabulary() {
        var schema = Export(Vocabulary());

        schema.AsObject().ContainsKey("module").Should().BeFalse();
        schema["capabilities"]!["modules"]!.AsObject().Select(static m => m.Key).Should().Equal("Billing", "Shipping");
        schema["capabilities"]!["roles"]!.AsArray().Select(static r => r!.GetValue<string>())
            .Should().Equal("clerk", "dispatcher");
        schema["constants"]!.AsObject().Select(static c => c.Key).Should().Equal("billing", "shipping");
    }

    [Fact]
    public void AModuleWithoutOperations_IsRefused() {
        var act = () => OperationSchemaExporter.Generate(Dispatcher(), Options, new OperationSchemaExportOptions {
            Module = "Archive"
        });

        act.Should().Throw<InvalidOperationException>().WithMessage("*module 'Archive'*");
    }

    // Spec 0051, P3: a built host's services export the schema the tool writes, without the prefix.
    private static ServiceProvider HostServices() {
        var vocabulary = Vocabulary();
        var services = new ServiceCollection()
            .AddSingleton(Dispatcher())
            .AddSingleton<IElarionJsonSerialization>(new CanonicalSerialization(Options))
            .AddSingleton(vocabulary.ClientCapabilities!)
            .AddSingleton(vocabulary.FeatureFlags!)
            .AddSingleton(vocabulary.PermissionCatalog!);
        foreach (var constants in vocabulary.ClientConstants!)
            services.AddSingleton(constants);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void AHostsServices_ExportItsOperationsAndVocabulary_AsTheToolDoes() {
        using var host = HostServices();

        var fromServices = OperationSchemaExporter.Generate(host, new OperationSchemaExportOptions { Module = "Billing" });

        fromServices.Should().Be(OperationSchemaExporter.Generate(Dispatcher(), Options, Vocabulary(module: "Billing")));
        JsonNode.Parse(fromServices)!["capabilities"]!["roles"]!.AsArray().Select(static r => r!.GetValue<string>())
            .Should().Equal("clerk");
    }

    [Fact]
    public void AHostsServices_GiveWay_ToTheVocabularyAndPrefixTheOptionsSet() {
        using var host = HostServices();

        var schema = JsonNode.Parse(OperationSchemaExporter.Generate(host, new OperationSchemaExportOptions {
            Prefix = "/api/ops",
            ClientCapabilities = new ClientCapabilityManifest { Modules = [] }
        }))!;

        schema["prefix"]!.GetValue<string>().Should().Be("/api/ops");
        schema["capabilities"]!.AsObject().ContainsKey("modules").Should().BeFalse();
        schema["capabilities"]!["roles"]!.AsArray().Should().HaveCount(2);
    }

    [Fact]
    public void AHostWithoutADispatcher_IsRefused_NamingAddElarion() {
        using var host = new ServiceCollection().BuildServiceProvider();

        var act = () => OperationSchemaExporter.Generate(host);

        act.Should().Throw<InvalidOperationException>().WithMessage("*builder.AddElarion()*");
    }

    private sealed class CanonicalSerialization(JsonSerializerOptions options) : IElarionJsonSerialization {
        public JsonSerializerOptions Options { get; } = options;

        public JsonTypeInfo<T> GetTypeInfo<T>() => (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));

        public JsonTypeInfo GetTypeInfo(Type type) => Options.GetTypeInfo(type);
    }

    private sealed class TwoModuleCatalog : IPermissionCatalog {
        private static readonly PermissionCatalogEntry Invoices =
            new() { Permission = "invoices.create", Resource = "invoices", Verb = "create" };

        private static readonly PermissionCatalogEntry Shipments =
            new() { Permission = "shipments.create", Resource = "shipments", Verb = "create" };

        public IReadOnlyList<string> Permissions { get; } = ["invoices.create", "shipments.create"];

        public IReadOnlyList<string> Roles { get; } = ["clerk", "dispatcher"];

        public IReadOnlyList<PermissionSetEntry> PermissionSets { get; init; } = [];

        public IReadOnlyList<string> Queries { get; } = [];

        public IReadOnlyList<string> Commands { get; } = [];

        public IReadOnlyDictionary<string, IReadOnlyList<string>> ByResource { get; } =
            new Dictionary<string, IReadOnlyList<string>>();

        public IReadOnlyDictionary<string, IReadOnlyList<string>> ByVerb { get; } =
            new Dictionary<string, IReadOnlyList<string>>();

        public IReadOnlyList<PermissionCatalogModule> Modules { get; } = [
            new() { Module = "Billing", Permissions = [Invoices], Roles = ["clerk"] },
            new() { Module = "Shipping", Permissions = [Shipments], Roles = ["dispatcher"] }
        ];
    }
}
