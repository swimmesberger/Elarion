using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Paging;
using Elarion.JsonRpc;
using Elarion.Paging;
using Elarion.Sql;
using Elarion.Tests.SqlMapping;
using Xunit;
using Elarion.Schema;

namespace Elarion.Tests.JsonRpc;

/// <summary>
/// A handler on the SQL session declares its sort as a <see cref="SqlSortMap{T}"/>, and the schema exports its keys
/// and presets exactly as it does for a handler on EF (spec 0031), so a generated client does not tell the tiers apart.
/// </summary>
public sealed class SqlSortMapSchemaTests {
    private static readonly JsonSerializerOptions Options = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public sealed record ListOrdersQuery : IOffsetPageRequest {
        public string? Customer { get; init; }
        public int Page { get; init; } = 1;
        public int Size { get; init; } = 20;
        public string? Sort { get; init; }
    }

    public sealed record OrderRow(string Customer);

    public sealed class ListOrders {
        [RequestPreset("acme")]
        public static readonly ListOrdersQuery Acme = new() { Customer = "acme" };

        private static readonly SqlSortMap<PagingOrder> Sort = SqlSortMap<PagingOrder>
            .CreateBuilder("createdAt", PagingOrder.SortBy.CreatedAt, SortDirection.Descending)
            .ThenBy(PagingOrder.SortBy.Id, SortDirection.Descending)
            .Add("customer", PagingOrder.SortBy.Customer).ThenBy(PagingOrder.SortBy.Id)
            .MaxLevels(2)
            .Build();
    }

    [Fact]
    public void SqlSortMap_ExportsItsKeysAndLevels_AndTheHandlersPresets() {
        var dispatcher = new JsonRpcDispatcher(Options)
            .MapDelegate<ListOrdersQuery, OrderRow>(
                "orders.list", (_, _, _) => ValueTask.FromResult<Result<OrderRow>>(new OrderRow("acme")))
            .Freeze();
        var exportOptions = new OperationSchemaExportOptions {
            HandlerTypes = new Dictionary<Type, Type> { [typeof(ListOrdersQuery)] = typeof(ListOrders) }
        };

        var method = JsonNode.Parse(OperationSchemaExporter.Generate(dispatcher.Registry, Options, exportOptions))!["methods"]!["orders.list"]!;

        JsonNode.DeepEquals(
                method["sortKeys"],
                JsonNode.Parse("""
                               [{"key":"createdAt","direction":"descending","default":true},
                                {"key":"customer","direction":"ascending"}]
                               """))
            .Should().BeTrue();
        method["maxSortLevels"]!.GetValue<int>().Should().Be(2);
        JsonNode.DeepEquals(method["presets"]!["acme"], JsonNode.Parse("""{"customer":"acme"}""")).Should().BeTrue();
    }

    public sealed class ListOrdersWithFields {
        private static readonly SqlSortMap<PagingOrder> Sort = SqlSortMap<PagingOrder>
            .CreateBuilder("createdAt", PagingOrder.SortBy.CreatedAt, SortDirection.Descending)
            .ThenBy(PagingOrder.SortBy.Id, SortDirection.Descending)
            .AddFamily("field:", SortDirection.Descending).ThenBy(PagingOrder.SortBy.Id)
            .Build();
    }

    [Fact]
    public void SqlSortMap_ExportsItsKeyFamilies_AsTheEfCoreTierDoes() {
        var dispatcher = new JsonRpcDispatcher(Options)
            .MapDelegate<ListOrdersQuery, OrderRow>(
                "orders.list", (_, _, _) => ValueTask.FromResult<Result<OrderRow>>(new OrderRow("acme")))
            .Freeze();
        var exportOptions = new OperationSchemaExportOptions {
            HandlerTypes = new Dictionary<Type, Type> { [typeof(ListOrdersQuery)] = typeof(ListOrdersWithFields) }
        };

        var method = JsonNode.Parse(OperationSchemaExporter.Generate(dispatcher.Registry, Options, exportOptions))!["methods"]!["orders.list"]!;

        JsonNode.DeepEquals(method["sortKeyFamilies"], JsonNode.Parse("""[{"prefix":"field:","direction":"descending"}]"""))
            .Should().BeTrue();
        method["maxSortLevels"]!.GetValue<int>().Should().Be(3);
    }

    [Fact]
    public void SqlSortMap_WithoutAFamily_ExportsNoKeyFamilies() {
        var dispatcher = new JsonRpcDispatcher(Options)
            .MapDelegate<ListOrdersQuery, OrderRow>(
                "orders.list", (_, _, _) => ValueTask.FromResult<Result<OrderRow>>(new OrderRow("acme")))
            .Freeze();
        var exportOptions = new OperationSchemaExportOptions {
            HandlerTypes = new Dictionary<Type, Type> { [typeof(ListOrdersQuery)] = typeof(ListOrders) }
        };

        var method = JsonNode.Parse(OperationSchemaExporter.Generate(dispatcher.Registry, Options, exportOptions))!["methods"]!["orders.list"]!;

        method.AsObject().ContainsKey("sortKeyFamilies").Should().BeFalse();
    }
}
