using System.Text.Json.Serialization;
using Elarion.Abstractions.Paging;

namespace Elarion.Benchmarks.WebApp.Catalog;

/// <summary>The module's JSON context, for the generic page the list answers (ELRPC016).</summary>
[JsonSerializable(typeof(OffsetPage<Product>), TypeInfoPropertyName = "ProductPage")]
public sealed partial class CatalogJsonContext : JsonSerializerContext;
