using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Modules;
using Elarion.JsonRpc;
using Elarion.Tests.Features;
using Xunit;
using Elarion.Schema;

namespace Elarion.Tests.JsonRpc;

/// <summary>
/// The operation schema of the operation wire (ADR-0161, ADR-0162, spec 0034): the prefix the host mapped the
/// operations at, the module of each operation, and the export of one module's operations and vocabulary.
/// </summary>
public sealed class ModuleSchemaExportTests {
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record PingRequest(string Message);

    private sealed record PingResponse(string Message);

    private static HandlerDispatcher Dispatcher() {
        return new HandlerDispatcher()
            .MapDelegate<PingRequest, PingResponse>("invoices.create", Echo, HandlerTransports.Rpc,
                client: new HandlerClientMetadata { Module = "Billing" })
            .MapDelegate<PingRequest, PingResponse>("shipments.create", Echo, HandlerTransports.Rpc,
                client: new HandlerClientMetadata { Module = "Shipping" })
            .MapDelegate<PingRequest, PingResponse>("billing.mcpOnly", Echo, HandlerTransports.Mcp,
                client: new HandlerClientMetadata { Module = "Billing" })
            .MapDelegate<PingRequest, PingResponse>("hand.wired", Echo, HandlerTransports.Rpc)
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

    private sealed class TwoModuleCatalog : IPermissionCatalog {
        private static readonly PermissionCatalogEntry Invoices =
            new() { Permission = "invoices.create", Resource = "invoices", Verb = "create" };

        private static readonly PermissionCatalogEntry Shipments =
            new() { Permission = "shipments.create", Resource = "shipments", Verb = "create" };

        public IReadOnlyList<string> Permissions { get; } = ["invoices.create", "shipments.create"];

        public IReadOnlyList<string> Roles { get; } = ["clerk", "dispatcher"];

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
