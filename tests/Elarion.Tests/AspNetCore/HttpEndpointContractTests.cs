using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.AspNetCore;
using Elarion.Schema;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// The client contract of the <c>[HttpEndpoint]</c> handlers that are not operations (spec 0065, ADR-0219), from the
/// handler in a module assembly to the schema's <c>endpoints</c> block, through the real generators and a running host.
/// </summary>
public sealed class HttpEndpointContractTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Source =
        """
        using System;
        using System.Collections.Generic;
        using System.ComponentModel.DataAnnotations;
        using System.Text.Json.Serialization;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Idempotency;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Results;
        using Microsoft.AspNetCore.Http;
        using Microsoft.AspNetCore.Mvc;

        namespace Sample.Banking {
            [AppModule("Banking")]
            public static partial class BankingModule;

            [JsonConverter(typeof(JsonStringEnumConverter<StatementFormat>))]
            public enum StatementFormat { Pdf, Xlsx }

            // A number in JSON; a query carries its name.
            public enum StatementState { Open, Closed }

            public sealed record MissingStatements(IReadOnlyList<int> Ids);

            // The typical case: up to 1,000 ids and options in a POST body, answered by a download.
            [Operation(Transports = OperationTransports.None)]
            [AllowAnonymous]
            [HttpEndpoint(HttpVerb.Post, "statements/export")]
            [ProducesError("statements.missing", ErrorKind.NotFound, typeof(MissingStatements))]
            public sealed class ExportStatements : IHandler<ExportStatements.Query, Result<ElarionFile>> {
                public sealed record Query : IQuery {
                    [MinLength(1), MaxLength(1000)] public required IReadOnlyList<int> Ids { get; init; }
                    public required StatementFormat Format { get; init; }
                    [StringLength(80)] public string? Title { get; init; }
                }

                public ValueTask<Result<ElarionFile>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<ElarionFile>>(
                        new ElarionFile(new byte[] { 1, 2 }, "application/pdf") { FileName = "statements.pdf" });
            }

            // Declares no requirement, so it requires the permission named like it (ADR-0141).
            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("statements/{accountId:int}")]
            public sealed class FindStatements : IHandler<FindStatements.Query, Result<FindStatements.Response>> {
                public sealed record Query : IQuery {
                    public required int AccountId { get; init; }
                    public StatementFormat[]? Formats { get; init; }
                    public StatementState? State { get; init; }
                    [FromHeader(Name = "X-Tenant")] public string? Tenant { get; init; }
                }
                public sealed record Response(int Count);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(1));
            }

            [Operation(Transports = OperationTransports.None)]
            [AllowAnonymous]
            [Idempotent]
            [HttpEndpoint(HttpVerb.Post, "statements")]
            public sealed class ImportStatement : IHandler<ImportStatement.Command, Result<Unit>> {
                public sealed record Command : ICommand {
                    [FromForm] public required IFormFile File { get; init; }
                    [FromForm] public IFormFileCollection? Attachments { get; init; }
                }
                public ValueTask<Result<Unit>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Unit>>(Unit.Value);
            }

            // Both an operation and an endpoint: the client has it already, as banking.getBalance.
            [AllowAnonymous]
            [HttpEndpoint("balance")]
            [Operation]
            public sealed class GetBalance : IHandler<GetBalance.Query, Result<GetBalance.Response>> {
                public sealed record Query : IQuery;
                public sealed record Response(decimal Amount);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(1m));
            }
        }
        """;

    private static readonly Lazy<Func<Action<WebApplicationBuilder>, WebApplication>> Host =
        new(static () => CompiledWebApplication.Compile(
            "HttpEndpointContract", Source, """elarion.UseInMemory().UseMcp(mcp => mcp.Module("Banking"))"""));

    private static WebApplication Build() {
        return Host.Value(static builder => builder.WebHost.UseTestServer());
    }

    private static JsonNode Export(WebApplication app, string? module = null) {
        return JsonNode.Parse(OperationSchemaExporter.Generate(app.Services, new OperationSchemaExportOptions {
            Module = module,
            HttpEndpoints = HttpEndpointContracts.Read(app)
        }))!;
    }

    [Fact]
    public async Task Spec0065_FR001_AnEndpointOffTheOperationWire_IsInTheSchemasEndpoints_WithRequestLimitsAndRoute() {
        await using var app = Build();

        var schema = Export(app);

        var endpoint = schema["endpoints"]!["banking.exportStatements"]!;
        endpoint["verb"]!.GetValue<string>().Should().Be("POST");
        endpoint["route"]!.GetValue<string>().Should().Be("/api/statements/export", "the client calls the mapped path");
        endpoint["file"]!.GetValue<bool>().Should().BeTrue();
        endpoint["result"].Should().BeNull();
        endpoint["bindings"].Should().BeNull("the request is the JSON body");
        var properties = endpoint["params"]!["properties"]!;
        properties["ids"]!["maxItems"]!.GetValue<int>().Should().Be(1000);
        properties["format"]!["enum"]!.AsArray().Select(static v => v!.GetValue<string>()).Should().Equal("Pdf", "Xlsx");
        properties["title"]!["maxLength"]!.GetValue<int>().Should().Be(80);
        endpoint["errors"]!["statements.missing"]!["kind"]!.GetValue<string>().Should().Be("not_found");
        endpoint["errors"]!["statements.missing"]!["data"]!["properties"]!["ids"].Should().NotBeNull();
        endpoint["requires"]!["anonymous"]!.GetValue<bool>().Should().BeTrue();
        endpoint["readOnly"]!.GetValue<bool>().Should().BeTrue();
        endpoint["module"]!.GetValue<string>().Should().Be("Banking");
    }

    [Fact]
    public async Task Spec0065_FR002_EveryBoundMember_SaysWhereItTravels() {
        await using var app = Build();

        var endpoints = Export(app)["endpoints"]!;

        var find = endpoints["banking.findStatements"]!;
        find["route"]!.GetValue<string>().Should().Be("/api/statements/{accountId}", "a constraint is the server's");
        find["bindings"]!.ToJsonString().Should().Be(
            """{"accountId":{"in":"route","name":"AccountId"},"formats":{"in":"query","name":"Formats"},"state":{"in":"query","name":"State"},"tenant":{"in":"header","name":"X-Tenant"}}""");
        find["params"]!["properties"]!["formats"]!["items"]!["enum"]!.AsArray().Should().HaveCount(2);
        find["params"]!["properties"]!["state"]!["enum"]!.ToJsonString().Should().Be("""["Open","Closed",null]""");
        find["result"]!["properties"]!["count"].Should().NotBeNull();
        find["requires"]!["permissions"]!.AsArray().Single()!.GetValue<string>().Should().Be("banking.findStatements");

        var import = endpoints["banking.importStatement"]!;
        import["bindings"]!["file"]!["in"]!.GetValue<string>().Should().Be("form");
        import["params"]!["properties"]!["file"]!["x-elarion-file"]!.GetValue<bool>().Should().BeTrue();
        import["params"]!["properties"]!["attachments"]!["items"]!["x-elarion-file"]!.GetValue<bool>().Should().BeTrue();
        import["params"]!["required"]!.AsArray().Select(static v => v!.GetValue<string>()).Should().Equal("file");
        import["idempotent"]!.GetValue<bool>().Should().BeTrue();
        import["keyRequired"]!.GetValue<bool>().Should().BeTrue("a call without a key is refused");
        import["result"].Should().BeNull();
        import["file"].Should().BeNull("the answer has no body");
    }

    [Fact]
    public async Task Spec0065_FR003_AnEndpointOffTheOperationWire_IsOnNoTransportThatRoutesByName() {
        await using var app = Build();
        await app.StartAsync(Ct);

        // Spec 0086 (ADR-0245): such an endpoint is an operation on no transport that routes by name, so it keeps its
        // permission and OperationInvoker finds it; the dispatch by name does not.
        var routes = app.Services.GetRequiredService<OperationDispatcher>().AllRoutes.ToDictionary(static route => route.Name);
        routes["banking.exportStatements"].Transports.Should().Be(OperationTransports.None);
        routes.Should().ContainKey("banking.getBalance");
        var schema = Export(app);
        schema["methods"]!.AsObject().Should().NotContainKey("banking.exportStatements");
        schema["endpoints"]!.AsObject().Should().NotContainKey("banking.getBalance", "the operation serves the client");
        using var client = app.GetTestClient();
        using var asOperation = await client.PostAsync(
            "/api/rpc/banking.exportStatements", Json("""{"ids":[1],"format":"Pdf"}"""), Ct);
        asOperation.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Spec0065_TheExportedContract_IsTheOneTheServerServes() {
        await using var app = Build();
        await app.StartAsync(Ct);
        using var client = app.GetTestClient();
        var endpoint = Export(app)["endpoints"]!["banking.exportStatements"]!;

        using var answer = await client.PostAsync(
            endpoint["route"]!.GetValue<string>(), Json("""{"ids":[1],"format":"Pdf"}"""), Ct);

        answer.StatusCode.Should().Be(HttpStatusCode.OK);
        answer.Content.Headers.ContentType.Should().Be(new MediaTypeHeaderValue("application/pdf"));
        answer.Content.Headers.ContentDisposition!.FileNameStar.Should().Be("statements.pdf");
    }

    [Fact]
    public async Task Spec0065_FR005_AModulesExport_HoldsItsEndpointsOnly() {
        await using var app = Build();

        Export(app, "Banking")["endpoints"]!.AsObject().Should().HaveCount(3);
        var other = () => Export(app, "Companies");

        other.Should().Throw<InvalidOperationException>().WithMessage("*module 'Companies'*");
    }

    [Fact]
    public void Spec0065_FR006_WithoutEndpoints_TheSchemaHasNoBlock() {
        var dispatcher = new OperationDispatcher()
            .MapDelegate<string, string>("text.echo", static (text, _, _) => ValueTask.FromResult<Result<string>>(text), OperationTransports.Rpc)
            .Freeze();

        var without = OperationSchemaExporter.Generate(dispatcher);

        without.Should().NotContain("\"endpoints\"");
        OperationSchemaExporter.Generate(dispatcher, null, new OperationSchemaExportOptions { HttpEndpoints = [] }).Should().Be(without);
    }

    [Fact]
    public void Spec0065_FR007_TwoHandlersWithOneName_AreRefused_AndOneMappedTwice_KeepsItsFirstRoute() {
        var dispatcher = new OperationDispatcher().Freeze();
        var first = new HttpEndpointContract {
            Name = "banking.export", Verb = HttpVerb.Get, Route = "/a", RequestType = typeof(FirstRequest), AnswersFile = true
        };

        var twice = JsonNode.Parse(OperationSchemaExporter.Generate(dispatcher, null,
            new OperationSchemaExportOptions { HttpEndpoints = [first, first with { Route = "/b" }] }))!;
        var collision = () => OperationSchemaExporter.Generate(dispatcher, null,
            new OperationSchemaExportOptions { HttpEndpoints = [first, first with { RequestType = typeof(SecondRequest) }] });

        twice["endpoints"]!["banking.export"]!["route"]!.GetValue<string>().Should().Be("/a");
        collision.Should().Throw<InvalidOperationException>().WithMessage("*banking.export*ELHTTP009*");
    }

    private static StringContent Json(string body) {
        return new StringContent(body, Encoding.UTF8, "application/json");
    }

    private sealed record FirstRequest;

    private sealed record SecondRequest;
}
