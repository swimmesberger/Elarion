using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.JsonRpc;
using Xunit;
using Elarion.Schema;

namespace Elarion.Tests.JsonRpc;

/// <summary>
/// The schema exports what a handler declares with <see cref="ReadsAttribute"/>/<see cref="WritesAttribute"/>
/// (ADR-0124), resolved with the name's resource, and nothing for a handler that declares neither.
/// </summary>
public sealed class ResourceSchemaTests {
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public sealed record ListQuery : IQuery;

    public sealed record ShellQuery : IQuery;

    public sealed record FinaliseCommand : ICommand;

    public sealed record RenderCommand : ICommand;

    public sealed record Row(string Id);

    public sealed class ListInvoices;

    [Reads("invoices.approvals")]
    public sealed class GetShell;

    [Writes("notifications", "billing.accounts")]
    public sealed class FinaliseInvoice;

    [Writes(IncludeNameResource = false)]
    public sealed class RenderReport;

    // A query that declares [Writes] is reported at build time (ELRPC015); the export ignores it as well.
    [Writes("invoices")]
    public sealed class MisdeclaredQuery;

    private static JsonRpcDispatcher Dispatcher() {
        return new JsonRpcDispatcher(Options)
            .MapDelegate<ListQuery, Row>("invoices.list", (_, _, _) => ValueTask.FromResult<Result<Row>>(new Row("1")))
            .MapDelegate<ShellQuery, Row>("notifications.shell", (_, _, _) => ValueTask.FromResult<Result<Row>>(new Row("1")))
            .MapDelegate<FinaliseCommand, Row>("invoices.finalise", (_, _, _) => ValueTask.FromResult<Result<Row>>(new Row("1")))
            .MapDelegate<RenderCommand, Row>("reports.render", (_, _, _) => ValueTask.FromResult<Result<Row>>(new Row("1")))
            .Freeze();
    }

    private static JsonObject Methods(Dictionary<Type, Type> handlerTypes) {
        var schema = JsonNode.Parse(OperationSchemaExporter.Generate(Dispatcher().Registry, Options,
            new OperationSchemaExportOptions { HandlerTypes = handlerTypes }))!;
        return schema["methods"]!.AsObject();
    }

    [Fact]
    public void DeclaredResources_AreExportedSorted_WithTheNamesResource() {
        var methods = Methods(new Dictionary<Type, Type> {
            [typeof(ListQuery)] = typeof(ListInvoices),
            [typeof(ShellQuery)] = typeof(GetShell),
            [typeof(FinaliseCommand)] = typeof(FinaliseInvoice),
            [typeof(RenderCommand)] = typeof(RenderReport)
        });

        methods["notifications.shell"]!["resources"]!.ToJsonString()
            .Should().Be("""["invoices.approvals","notifications"]""");
        methods["invoices.finalise"]!["resources"]!.ToJsonString()
            .Should().Be("""["billing.accounts","invoices","notifications"]""");
        // Opted out of its name's resource and declares none: it writes nothing a client could invalidate.
        methods["reports.render"]!["resources"]!.ToJsonString().Should().Be("[]");
        // No declaration: the client applies the default itself, so nothing is written.
        methods["invoices.list"]!.AsObject().ContainsKey("resources").Should().BeFalse();
    }

    [Fact]
    public void AnAttributeThatDoesNotMatchTheRequestKind_IsNotExported() {
        var methods = Methods(new Dictionary<Type, Type> { [typeof(ListQuery)] = typeof(MisdeclaredQuery) });

        methods["invoices.list"]!.AsObject().ContainsKey("resources").Should().BeFalse();
    }

    [Fact]
    public void NoDeclarations_LeaveTheSchemaByteIdentical() {
        var without = OperationSchemaExporter.Generate(Dispatcher().Registry, Options);
        var withHandlers = OperationSchemaExporter.Generate(Dispatcher().Registry, Options, new OperationSchemaExportOptions {
            HandlerTypes = new Dictionary<Type, Type> { [typeof(ListQuery)] = typeof(ListInvoices) }
        });

        withHandlers.Should().Be(without);
        without.Should().NotContain("\"resources\"");
    }
}
