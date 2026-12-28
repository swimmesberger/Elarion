using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Modules;
using Elarion.JsonRpc;
using Elarion.Schema;
using Xunit;

namespace Elarion.Tests.Schema;

/// <summary>
/// What the operation schema says for the comparison with the last release (ADR-0315) and for nobody else: whether a key is
/// required, what a topic asks for, the package of a module, the size of a whole number, and what the reader fills in.
/// </summary>
public sealed class ComparableSchemaTests {
    private static readonly JsonSerializerOptions Options = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public sealed record Pay(int Id);

    public sealed record Book(int Id);

    public sealed record Look(int Id) : IQuery;

    public sealed record Answer(int Small, long? Large, byte[] Bytes, decimal Amount);

    [Idempotent(KeyRequired = true)]
    public sealed class PayHandler;

    [Idempotent(KeyRequired = false)]
    public sealed class BookHandler;

    public sealed record Changed(int Id) : IClientEvent;

    public sealed record Filled {
        public required string Name { get; init; }
        public int Count { get; init; }
        public string? Note { get; init; }
        public int Page { get; init; } = 1;
        public Inner Part { get; init; } = new();

        public sealed record Inner {
            public bool Open { get; init; }
        }
    }

    [Fact]
    public void KeyRequired_IsWrittenOnlyWhereACallWithoutAKeyIsRefused() {
        var methods = Export(new OperationSchemaExportOptions {
            HandlerTypes = new Dictionary<Type, Type> { [typeof(Pay)] = typeof(PayHandler), [typeof(Book)] = typeof(BookHandler) }
        })["methods"]!;

        methods["a.pay"]!["keyRequired"]!.GetValue<bool>().Should().BeTrue();
        methods["a.book"]!["idempotent"]!.GetValue<bool>().Should().BeTrue();
        methods["a.book"]!.AsObject().ContainsKey("keyRequired").Should().BeFalse();
        methods["a.look"]!.AsObject().ContainsKey("keyRequired").Should().BeFalse();
    }

    [Fact]
    public void ATopic_NamesItsModuleAndWhatItAsksFor() {
        var events = Export(new OperationSchemaExportOptions {
            ClientEventTopics = new ClientEventTopicManifest {
                Topics = [
                    Topic("a.open", new AuthorizationRequirements(true, false, [], [], [], [], [])),
                    Topic("b.guarded", new AuthorizationRequirements(false, true,
                        [new PermissionRequirement("stock.read"), new PermissionRequirement("stock.write") { AnyOf = ["stock.all"] }],
                        ["clerk"], [], ["Office"], [])),
                    Topic("c.unsaid", null)
                ]
            }
        })["events"]!;

        events["a.open"]!["module"]!.GetValue<string>().Should().Be("Stock");
        events["a.open"]!["requires"]!.ToJsonString().Should().Be("""{"anonymous":true}""");
        events["b.guarded"]!["requires"]!.ToJsonString().Should().Be(
            """{"authenticated":true,"permissions":["stock.read"],"anyOfPermissions":[["stock.write","stock.all"]],"roles":["clerk"],"serverChecks":true}""");
        events["c.unsaid"]!.AsObject().ContainsKey("requires").Should().BeFalse();
    }

    [Fact]
    public void Packages_AreInTheSchemaOfTheHost_AndNotInOneModules() {
        var packages = new Dictionary<string, string> { ["Jobs"] = "Elarion.Jobs", ["Devices"] = "Elarion.Devices" };

        Export(new OperationSchemaExportOptions { ModulePackages = packages })["packages"]!.ToJsonString()
            .Should().Be("""{"Devices":"Elarion.Devices","Jobs":"Elarion.Jobs"}""");
        Export(new OperationSchemaExportOptions { ModulePackages = packages, Module = "Stock" }).ContainsKey("packages").Should().BeFalse();
        Export(new OperationSchemaExportOptions()).ContainsKey("packages").Should().BeFalse();
    }

    [Fact]
    public void AWholeNumber_SaysItsSize() {
        var members = Export(new OperationSchemaExportOptions())["methods"]!["a.look"]!["result"]!["properties"]!;

        members["small"]!["format"]!.GetValue<string>().Should().Be("int32");
        members["large"]!["format"]!.GetValue<string>().Should().Be("int64");
        members["amount"]!.AsObject().ContainsKey("format").Should().BeFalse();
        members["bytes"]!.AsObject().ContainsKey("format").Should().BeFalse();
    }

    // Beside `required`, which tells a client to send them: a request of the last release that does not is read all the same.
    [Fact]
    public void WhatTheReaderFillsIn_IsNamedInARequest_AtEachLevel() {
        var request = OperationSchemaExporter.BuildPayloadSchema(typeof(Filled), Options, SchemaDirection.Request);

        Names(request, "required").Should().BeEquivalentTo("name", "count");
        Names(request, OperationSchemaExporter.ReaderFillsKeyword).Should().Equal("count");
        Names(request["properties"]!["part"]!, OperationSchemaExporter.ReaderFillsKeyword).Should().Equal("open");
        OperationSchemaExporter.BuildPayloadSchema(typeof(Filled), Options, SchemaDirection.Response).ToJsonString()
            .Should().NotContain(OperationSchemaExporter.ReaderFillsKeyword);
        JsonSerializer.Deserialize<Filled>("""{"name":"a","part":{}}""", Options)!.Count.Should().Be(0);
    }

    private static IEnumerable<string> Names(JsonNode schema, string keyword) {
        return schema[keyword]!.AsArray().Select(static name => name!.GetValue<string>());
    }

    private static ClientEventTopicManifestEntry Topic(string name, AuthorizationRequirements? requirements) {
        return new ClientEventTopicManifestEntry {
            Name = name, EventType = typeof(Changed), Module = "Stock", Requirements = requirements
        };
    }

    private static JsonObject Export(OperationSchemaExportOptions export) {
        var client = new OperationClientMetadata { Module = "Stock" };
        var dispatcher = new JsonRpcDispatcher(Options)
            .MapDelegate<Pay, Answer>("a.pay", static (_, _, _) => default, idempotent: true, client: client)
            .MapDelegate<Book, Answer>("a.book", static (_, _, _) => default, idempotent: true, client: client)
            .MapDelegate<Look, Answer>("a.look", static (_, _, _) => default, client: client)
            .Freeze();
        return JsonNode.Parse(OperationSchemaExporter.Generate(dispatcher.Registry, Options, export))!.AsObject();
    }
}
