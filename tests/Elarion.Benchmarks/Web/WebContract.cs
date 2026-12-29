using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elarion.Benchmarks.Web;

/// <summary>The application an arm of the end-to-end web benchmark runs.</summary>
public enum WebArm {
    /// <summary>
    /// ASP.NET Core alone: the same Kestrel, routing, authentication, authorization and telemetry, and the same JSON in
    /// and out, with no database and no application logic. The floor every arm stands on, the client included.
    /// </summary>
    AspNetCore,

    /// <summary>
    /// The same operations written by hand for speed: minimal API lambdas compiled by the Request Delegate Generator,
    /// checks written as <c>if</c>s, ADO.NET on Microsoft.Data.Sqlite with one statement where one is enough.
    /// </summary>
    HandWritten,

    /// <summary>The idiomatic Elarion application of <c>tests/Elarion.Benchmarks.WebApp</c>.</summary>
    Elarion,
}

/// <summary>An operation the benchmark calls; each is <c>POST /rpc/{name}</c> with a JSON body on every arm.</summary>
public enum WebOperation {
    Create,
    Get,
    Update,
    List,

    /// <summary>A create followed by the delete of the created row: two requests, so the delete has a row.</summary>
    CreateDelete,

    /// <summary>A get whose answer is cached: every call but the first is answered from memory.</summary>
    GetCached,

    /// <summary>The same update as <see cref="Update"/>, of a row whose get is cached, so its commit evicts.</summary>
    UpdateCached,
}

public sealed record CreateRequest(string Name, decimal Price, int Stock);

public sealed record IdRequest(long Id);

public sealed record UpdateRequest(long Id, int Version, string Name, decimal Price, int Stock);

public sealed record ListRequest(int Page = 1, int Size = 20, string? Sort = null);

public sealed record ProductDto(long Id, string Name, decimal Price, int Stock, int Version);

public sealed record ProductPageDto(IReadOnlyList<ProductDto> Items, int Total, bool HasNext, bool HasPrevious);

/// <summary>The JSON of the client and of the two baseline hosts: web defaults (camelCase), source-generated.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CreateRequest))]
[JsonSerializable(typeof(IdRequest))]
[JsonSerializable(typeof(UpdateRequest))]
[JsonSerializable(typeof(ListRequest))]
[JsonSerializable(typeof(ProductDto))]
[JsonSerializable(typeof(ProductPageDto))]
public sealed partial class WebBenchJsonContext : JsonSerializerContext;
