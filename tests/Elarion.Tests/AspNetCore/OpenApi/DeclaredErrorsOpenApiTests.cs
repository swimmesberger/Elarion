using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore;
using Elarion.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Xunit;

namespace Elarion.Tests.AspNetCore.OpenApi;

/// <summary>
/// Spec 0079 (ADR-0235): each operation in the OpenAPI document lists the problem statuses its handler's error contract
/// maps to, and each status is described by the codes declared for it, with each code's payload. Reflection stays off:
/// the payload schemas come from the source-generated context, as in a NativeAOT host (FR-012).
/// </summary>
public sealed partial class DeclaredErrorsOpenApiTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed record BookSeat(string Seat);

    public sealed record Booked(string Seat);

    public sealed record SeatTaken(string By);

    public sealed record CloseOrder(int Order);

    public sealed record OrderClosed(string ClosedBy);

    public sealed record FindThings(string? Name = null) : IQuery;

    public sealed record Duplicate(string Existing);

    [JsonSerializable(typeof(BookSeat))]
    [JsonSerializable(typeof(Booked))]
    [JsonSerializable(typeof(SeatTaken))]
    [JsonSerializable(typeof(CloseOrder))]
    [JsonSerializable(typeof(OrderClosed))]
    [JsonSerializable(typeof(FindThings))]
    [JsonSerializable(typeof(Duplicate))]
    private sealed partial class DeclaredErrorsJsonContext : JsonSerializerContext;

    private static readonly ErrorContract[] SeatErrors = [
        new() { Code = "seat.taken", Kind = ErrorKind.Conflict, DataType = typeof(SeatTaken) },
        new() { Code = "seat.unknown", Kind = ErrorKind.NotFound }
    ];

    private static readonly ErrorContract[] OrderErrors = [
        new() { Code = "order.empty", Kind = ErrorKind.BusinessRule },
        new() { Code = "order.closed", Kind = ErrorKind.BusinessRule, DataType = typeof(OrderClosed) }
    ];

    private static readonly ErrorContract[] GuardedErrors = [
        new() { Code = ErrorCodes.Unauthorized, Kind = ErrorKind.Unauthorized },
        new() { Code = ErrorCodes.Forbidden, Kind = ErrorKind.Forbidden }
    ];

    private static readonly ErrorContract[] DecisionErrors = [
        new() {
            Code = "booking.duplicate",
            Kind = ErrorKind.DecisionRequired,
            DataType = typeof(Duplicate),
            Decision = new DecisionContract { Options = ["keep", "replace"], PerItem = true }
        }
    ];

    [Fact]
    public async Task Spec0079_AGeneratedClientBranchesOnADeclaredCode() {
        var document = await DocumentAsync();

        var responses = Operation(document, "/rpc/seats.book").GetProperty("responses");
        var taken = Narrowing(ProblemSchema(responses, "409"));
        taken.GetProperty("properties").GetProperty("code").GetProperty("const").GetString().Should().Be("seat.taken");
        Required(taken).Should().BeEquivalentTo("code", "data");
        Resolve(document, taken.GetProperty("properties").GetProperty("data"))
            .GetProperty("properties").TryGetProperty("by", out _).Should().BeTrue();

        var unknown = Narrowing(ProblemSchema(responses, "404"));
        unknown.GetProperty("properties").GetProperty("code").GetProperty("const").GetString().Should().Be("seat.unknown");
        unknown.GetProperty("properties").TryGetProperty("data", out _).Should().BeFalse();
        Required(unknown).Should().Equal("code");
    }

    [Fact]
    public async Task Spec0079_SeveralCodesShareAStatus() {
        var document = await DocumentAsync();

        var members = ProblemSchema(Operation(document, "/rpc/orders.close").GetProperty("responses"), "422")
            .GetProperty("oneOf").EnumerateArray().Select(Narrowing).ToList();

        members.Select(static member => member.GetProperty("properties").GetProperty("code").GetProperty("const").GetString())
            .Should().Equal("order.closed", "order.empty");
        Resolve(document, members[0].GetProperty("properties").GetProperty("data"))
            .GetProperty("properties").TryGetProperty("closedBy", out _).Should().BeTrue();
        members[1].GetProperty("properties").TryGetProperty("data", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Spec0079_ARouteListsOnlyTheStatusesItCanAnswer() {
        var document = await DocumentAsync();

        var find = Operation(document, "/rpc/things.find").GetProperty("responses");
        find.EnumerateObject().Select(static response => response.Name).Should().BeEquivalentTo("200", "400", "500");
        Narrowing(ProblemSchema(find, "400")).GetProperty("properties").GetProperty("code").GetProperty("const")
            .GetString().Should().Be(ErrorCodes.Validation);
        Narrowing(ProblemSchema(find, "500")).GetProperty("properties").GetProperty("code").GetProperty("const")
            .GetString().Should().Be(ErrorCodes.Internal);

        var guarded = Operation(document, "/rpc/things.guarded").GetProperty("responses");
        guarded.EnumerateObject().Select(static response => response.Name)
            .Should().BeEquivalentTo("200", "400", "401", "403", "500");
        Narrowing(ProblemSchema(guarded, "401")).GetProperty("properties").GetProperty("code").GetProperty("const")
            .GetString().Should().Be(ErrorCodes.Unauthorized);
    }

    [Fact]
    public async Task Spec0079_AnEndpointThatIsAlsoAnOperation_DescribesTheSameCodesOnBothRoutes() {
        var document = await DocumentAsync();

        var operation = Operation(document, "/rpc/seats.book").GetProperty("responses");
        var route = Operation(document, "/seats").GetProperty("responses");
        route.EnumerateObject().Select(static response => response.Name)
            .Should().BeEquivalentTo(operation.EnumerateObject().Select(static response => response.Name));
        foreach (var status in new[] { "400", "404", "409", "500" })
            ProblemSchema(route, status).GetRawText().Should().Be(ProblemSchema(operation, status).GetRawText());
    }

    [Fact]
    public async Task Spec0079_FR007_ADecisionKeepsItsOptions() {
        var document = await DocumentAsync();

        var duplicate = ProblemSchema(Operation(document, "/rpc/bookings.create").GetProperty("responses"), "409");
        var decision = duplicate.GetProperty(ElarionOpenApiExtensionNames.Decision);
        decision.GetProperty("options").EnumerateArray().Select(static option => option.GetString())
            .Should().Equal("keep", "replace");
        decision.GetProperty("perItem").GetBoolean().Should().BeTrue();
        Narrowing(duplicate).GetProperty("properties").GetProperty("code").GetProperty("const").GetString()
            .Should().Be("booking.duplicate");
    }

    [Fact]
    public async Task Spec0079_FR009_TheSharedProblemComponentStaysLoose() {
        var document = await DocumentAsync();

        var properties = document.GetProperty("components").GetProperty("schemas").GetProperty("ProblemDetails")
            .GetProperty("properties");
        properties.GetProperty("code").GetProperty("type").GetString().Should().Be("string");
        properties.GetProperty("code").TryGetProperty("const", out _).Should().BeFalse();
        properties.GetProperty("data").TryGetProperty("type", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Spec0079_TheDocumentsVersionIsSetBelow31() {
        var document = await DocumentAsync(static options => options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_0);

        document.GetProperty("openapi").GetString().Should().StartWith("3.0");
        var orders = Narrowing(ProblemSchema(Operation(document, "/rpc/orders.close").GetProperty("responses"), "422"));
        orders.GetProperty("properties").GetProperty("code").GetProperty("enum").EnumerateArray()
            .Select(static code => code.GetString()).Should().Equal("order.closed", "order.empty");
        orders.GetProperty("properties").TryGetProperty("data", out _).Should().BeFalse();
    }

    // The post of a path: the operation wire describes a query under `query` too, and both carry the responses.
    private static JsonElement Operation(JsonElement document, string path) {
        return document.GetProperty("paths").GetProperty(path).GetProperty("post");
    }

    private static JsonElement ProblemSchema(JsonElement responses, string status) {
        return responses.GetProperty(status).GetProperty("content").GetProperty("application/problem+json")
            .GetProperty("schema");
    }

    // The member's narrowing of the problem schema: the second schema of its allOf, after the problem schema itself.
    private static JsonElement Narrowing(JsonElement member) {
        var allOf = member.GetProperty("allOf");
        allOf.GetArrayLength().Should().Be(2);
        allOf[0].TryGetProperty("$ref", out _).Should().BeTrue("the member narrows the response's own problem schema");
        return allOf[1];
    }

    private static IEnumerable<string?> Required(JsonElement schema) {
        return schema.GetProperty("required").EnumerateArray().Select(static name => name.GetString());
    }

    private static JsonElement Resolve(JsonElement document, JsonElement schema) {
        if (!schema.TryGetProperty("$ref", out var reference))
            return schema;

        var name = reference.GetString()!["#/components/schemas/".Length..];
        return document.GetProperty("components").GetProperty("schemas").GetProperty(name);
    }

    private static async Task<JsonElement> DocumentAsync(Action<OpenApiOptions>? configure = null) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.ConfigureElarionJson(static o => o.TypeInfoResolvers.Add(DeclaredErrorsJsonContext.Default));
        builder.Services.AddProblemDetails();
        builder.Services.AddSingleton(new OperationDispatcher()
            .MapDelegate<BookSeat, Booked>("seats.book",
                static (request, _, _) => ValueTask.FromResult(Result<Booked>.Success(new Booked(request.Seat))),
                OperationTransports.Rpc, errors: SeatErrors)
            .MapDelegate<CloseOrder, Booked>("orders.close",
                static (_, _, _) => ValueTask.FromResult(Result<Booked>.Success(new Booked("closed"))),
                OperationTransports.Rpc, errors: OrderErrors)
            .MapDelegate<FindThings, Booked>("things.find",
                static (_, _, _) => ValueTask.FromResult(Result<Booked>.Success(new Booked("found"))),
                OperationTransports.Rpc, errors: [])
            .MapDelegate<BookSeat, Booked>("things.guarded",
                static (request, _, _) => ValueTask.FromResult(Result<Booked>.Success(new Booked(request.Seat))),
                OperationTransports.Rpc, errors: GuardedErrors)
            .MapDelegate<BookSeat, Booked>("bookings.create",
                static (request, _, _) => ValueTask.FromResult(Result<Booked>.Success(new Booked(request.Seat))),
                OperationTransports.Rpc, errors: DecisionErrors)
            .Freeze());
        builder.Services.AddElarionOperations();
        builder.Services.AddElarionOpenApi(configure);

        await using var app = builder.Build();
        app.MapElarionOperations();
        // The same handler at a route of its own, as the generated [HttpEndpoint] mapping attaches its contract.
        app.MapPost("/seats", (RequestDelegate)(static _ => Task.CompletedTask))
            .WithMetadata(
                ((Action)RouteShape).Method,
                new AcceptsMetadata(["application/json"], typeof(BookSeat)),
                new ProducesResponseTypeMetadata(StatusCodes.Status200OK, typeof(Booked), ["application/json"]))
            .ProducesElarionErrors(SeatErrors);
        app.MapOpenApi();
        await app.StartAsync(Ct);
        try {
            using var client = new HttpClient {
                BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses.First())
            };
            var json = await client.GetStringAsync("/openapi/v1.json", Ct);
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        finally {
            await app.StopAsync(Ct);
        }
    }

    private static void RouteShape() {
    }
}
