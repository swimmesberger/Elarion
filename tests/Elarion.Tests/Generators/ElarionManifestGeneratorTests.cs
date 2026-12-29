using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

public sealed class ElarionManifestGeneratorTests {
    [Fact]
    public void Manifest_EmitsAssemblyMetadataForDiscoveredEntries() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Manifest;

            [AppModule("Manifest")]
            public static class ManifestModule { }

            [HttpEndpoint("manifest")]
            [Operation("manifest.get")]
            public sealed class GetManifest : IHandler<GetManifest.Query, Result<GetManifest.Response>> {
                public sealed record Query : IQuery { public required System.Guid Id { get; init; } }
                public sealed record Response(string Name);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response("manifest"));
            }
            """;

        var generated = RunGenerator(source, out var diagnostics);

        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
        generated.Should().Contain("Elarion.Manifest.Schema")
            .And.Contain("Elarion.Manifest.Module.v3")
            .And.Contain("Elarion.Manifest.HttpEndpoint.v2")
            .And.Contain("Elarion.Manifest.RpcMethod.v2")
            .And.Contain("AssemblyMetadataAttribute");
    }

    [Fact]
    public void Manifest_PublishesTheOperationsOwnPermission_WithItsKind() {
        // ADR-0141: the implicit permission of an operation that declares none reaches consuming assemblies' catalogs,
        // marked q(uery) or c(ommand) so their Queries/Commands groups include it; an anonymous operation publishes none,
        // and so does a handler without [Operation] (ADR-0245).
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Authorization;
            using Elarion.Abstractions.Modules;

            namespace Sample.Manifest;

            [AppModule("Invoicing")]
            public static class InvoicingModule { }

            public sealed record ListInvoicesQuery : IQuery;
            public sealed record CreateInvoiceCommand : ICommand;
            public sealed record PingQuery : IQuery;
            public sealed record WritePageCommand : ICommand;

            public sealed class WritePage : IHandler<WritePageCommand, Result<int>> {
                public ValueTask<Result<int>> HandleAsync(WritePageCommand request, CancellationToken ct) => default;
            }

            [Operation]
            public sealed class ListInvoices : IHandler<ListInvoicesQuery, Result<int>> {
                public ValueTask<Result<int>> HandleAsync(ListInvoicesQuery request, CancellationToken ct) => default;
            }

            [Operation("invoices.create")]
            public sealed class CreateInvoice : IHandler<CreateInvoiceCommand, Result<int>> {
                public ValueTask<Result<int>> HandleAsync(CreateInvoiceCommand request, CancellationToken ct) => default;
            }

            [Operation]
            [AllowAnonymous]
            public sealed class Ping : IHandler<PingQuery, Result<int>> {
                public ValueTask<Result<int>> HandleAsync(PingQuery request, CancellationToken ct) => default;
            }
            """;

        var generated = RunGenerator(source, out _);

        generated.Should().Contain("\"Elarion.Manifest.Permission.v1\", \"15:Sample.Manifest8:invoices6:create1:c\"");
        generated.Should()
            .Contain("\"Elarion.Manifest.Permission.v1\", \"15:Sample.Manifest9:invoicing12:listInvoices1:q\"");
        generated.Split("\"Elarion.Manifest.Permission.v1\"").Length.Should().Be(3, "only the two operations take a permission");
        generated.Should().NotContain("writePage");
    }

    [Fact]
    public void Manifest_WarnsWhenMcpToolIsAppliedToJsonRpcOnlyHandler() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;

            namespace Sample.Manifest;

            [Operation("manifest.get", Transports = OperationTransports.Rpc)]
            [McpTool(ToolName = "manifest_get")]
            public sealed class GetManifest : IHandler<GetManifest.Query, Result<GetManifest.Response>> {
                public sealed record Query;
                public sealed record Response;
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response());
            }
            """;

        RunGenerator(source, out var diagnostics);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "ELMCP003" && diagnostic.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Manifest_WarnsWhenHttpEndpointShapeIsMissing() {
        const string source =
            """
            using Elarion.Abstractions;

            namespace Sample.Manifest;

            [HttpEndpoint("orphan")]
            public sealed class Orphan {
            }
            """;

        RunGenerator(source, out var diagnostics);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "ELHTTP001" && diagnostic.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Manifest_TopLevelRequestResponse_NotNested_IsDiscovered() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;

            namespace Sample.Manifest;

            public sealed record GetThingQuery(int Id) : IQuery;
            public sealed record GetThingResponse(string Name);

            [Operation("things.get")]
            [HttpEndpoint("things/{id}")]
            public sealed class GetThing : IHandler<GetThingQuery, Result<GetThingResponse>> {
                public ValueTask<Result<GetThingResponse>> HandleAsync(GetThingQuery request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<GetThingResponse>>(new GetThingResponse("x"));
            }
            """;

        var generated = RunGenerator(source, out var diagnostics);

        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        diagnostics.Any(diagnostic => diagnostic.Id is "ELHTTP001" or "ELHTTP004" or "ELRPC002").Should().BeFalse();
        generated.Should().Contain("things.get")
            .And.Contain("Sample.Manifest.GetThingQuery")
            .And.Contain("Sample.Manifest.GetThingResponse");
    }

    [Fact]
    public void Manifest_HttpEndpoint_RequestWithoutMarkerOrVerb_WarnsCannotInferVerb() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;

            namespace Sample.Manifest;

            public sealed record PlainRequest(int Id);
            public sealed record PlainResponse(string Name);

            [Operation]
            [HttpEndpoint("plain")]
            public sealed class Plain : IHandler<PlainRequest, Result<PlainResponse>> {
                public ValueTask<Result<PlainResponse>> HandleAsync(PlainRequest request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<PlainResponse>>(new PlainResponse("x"));
            }
            """;

        RunGenerator(source, out var diagnostics);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "ELHTTP004" && diagnostic.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Manifest_HttpEndpoint_ExplicitVerb_NeedsNoMarker() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;

            namespace Sample.Manifest;

            public sealed record PlainRequest(int Id);
            public sealed record PlainResponse(string Name);

            [Operation]
            [HttpEndpoint(HttpVerb.Put, "plain")]
            public sealed class Plain : IHandler<PlainRequest, Result<PlainResponse>> {
                public ValueTask<Result<PlainResponse>> HandleAsync(PlainRequest request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<PlainResponse>>(new PlainResponse("x"));
            }
            """;

        var generated = RunGenerator(source, out var diagnostics);

        diagnostics.Any(diagnostic => diagnostic.Id == "ELHTTP004").Should().BeFalse();
        generated.Should().Contain("Put");
    }

    [Fact]
    public void Manifest_HttpEndpoint_CustomizeEndpointHook_IsPublishedWithoutWarning() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Microsoft.AspNetCore.Builder;

            namespace Sample.Manifest;

            [Operation]
            [HttpEndpoint("hooked/{id}")]
            public sealed class GetHooked : IHandler<GetHooked.Query, Result<GetHooked.Response>> {
                public sealed record Query : IQuery { public required int Id { get; init; } }
                public sealed record Response(string Name);

                public static void CustomizeEndpoint(IEndpointConventionBuilder endpoint) { }

                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response("x"));
            }
            """;

        var generated = RunGenerator(source, out var diagnostics);

        // The hook type rides the manifest entry (count-gated appended field), so a referencing host emits the
        // CustomizeEndpoint call for this endpoint.
        diagnostics.Any(diagnostic => diagnostic.Id == "ELHTTP006").Should().BeFalse();
        generated.Should().Contain("Sample.Manifest.GetHooked");
    }

    [Fact]
    public void Manifest_HttpEndpoint_InvalidCustomizeEndpointHook_WarnsAndIgnores() {
        // Instance shape (not static) — one representative violation of the required
        // 'public static void CustomizeEndpoint(IEndpointConventionBuilder)' contract.
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Microsoft.AspNetCore.Builder;

            namespace Sample.Manifest;

            [Operation]
            [HttpEndpoint("hooked/{id}")]
            public sealed class GetHooked : IHandler<GetHooked.Query, Result<GetHooked.Response>> {
                public sealed record Query : IQuery { public required int Id { get; init; } }
                public sealed record Response(string Name);

                public void CustomizeEndpoint(IEndpointConventionBuilder endpoint) { }

                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response("x"));
            }
            """;

        RunGenerator(source, out var diagnostics);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "ELHTTP006" && diagnostic.Severity == DiagnosticSeverity.Warning);
    }

    // ELHTTP008: a route token whose value no request member receives. A body-bound endpoint binds no route value; a
    // member-wise one binds a token only into a member that binds from the route under its name.
    [Theory]
    [InlineData("[HttpEndpoint(\"pages/{slug}\")]", "public sealed record Request(string Slug, string Title) : ICommand;", "slug")]
    [InlineData("[HttpEndpoint(HttpVerb.Put, \"pages/{id:int}\")]", "public sealed record Request(int Id, string Title);", "id")]
    [InlineData("[HttpEndpoint(HttpVerb.Patch, \"files/{*path}\")]", "public sealed record Request(string Path);", "path")]
    [InlineData("[HttpEndpoint(HttpVerb.Post, \"pages/{slug?}\")]", "public sealed record Request(string? Slug);", "slug")]
    [InlineData("[HttpEndpoint(HttpVerb.Post, \"pages/{slug=home}\")]", "public sealed record Request(string Slug);", "slug")]
    [InlineData("[HttpEndpoint(\"pages/{slug}\")]", "public sealed record Request(string Title) : IQuery;", "slug")]
    [InlineData("[HttpEndpoint(HttpVerb.Delete, \"pages/{id:guid}\")]", "public sealed record Request(Guid PageId);", "id")]
    [InlineData("[HttpEndpoint(\"pages/{slug}\")]", "public sealed record Request : IQuery { [FromQuery] public required string Slug { get; init; } }", "slug")]
    [InlineData("[HttpEndpoint(HttpVerb.Put, \"pages/{id}\")]", "public sealed record Request { [FromRoute] public required Guid PageId { get; init; } [FromBody] public required Body Body { get; init; } }", "id")]
    public void Manifest_HttpEndpoint_RouteParameterTheRequestDoesNotReceive_Warns(
        string attribute, string request, string token) {
        RunGenerator(RouteSource(attribute, request), out var diagnostics);

        diagnostics.Where(diagnostic => diagnostic.Id == "ELHTTP008").Should().ContainSingle()
            .Which.Should().Match<Diagnostic>(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Warning
                && diagnostic.GetMessage(null).Contains($"route parameter '{token}'")
                && diagnostic.Location != Location.None);
    }

    [Theory]
    [InlineData("[HttpEndpoint(\"pages/{slug}\")]", "public sealed record Request(string Slug) : IQuery;")]
    [InlineData("[HttpEndpoint(\"pages/{id:int}\")]", "public sealed record Request : IQuery { public required int Id { get; init; } }")]
    [InlineData("[HttpEndpoint(\"files/{*path}\")]", "public sealed record Request(string Path) : IQuery;")]
    [InlineData("[HttpEndpoint(\"pages/{slug?}\")]", "public sealed record Request(string? Slug) : IQuery;")]
    [InlineData("[HttpEndpoint(HttpVerb.Delete, \"pages/{ID:guid}\")]", "public sealed record Request(Guid Id);")]
    [InlineData("[HttpEndpoint(\"pages/{key}\")]", "public sealed record Request : IQuery { [FromRoute(Name = \"key\")] public required string Slug { get; init; } }")]
    [InlineData("[HttpEndpoint(HttpVerb.Put, \"pages/{id}\")]", "public sealed record Request { [FromRoute] public required Guid Id { get; init; } [FromBody] public required Body Body { get; init; } }")]
    [InlineData("[HttpEndpoint(\"pages\")]", "public sealed record Request(string Slug, string Title) : ICommand;")]
    [InlineData("[HttpEndpoint(\"pages/{{draft}}\")]", "public sealed record Request(string Title) : ICommand;")]
    public void Manifest_HttpEndpoint_RouteParameterTheRequestReceives_DoesNotWarn(string attribute, string request) {
        RunGenerator(RouteSource(attribute, request), out var diagnostics);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "ELHTTP008");
    }

    [Fact]
    public void Manifest_HttpEndpoint_RouteParameterOfABodyBoundEndpoint_NamesTheFixes() {
        RunGenerator(RouteSource("[HttpEndpoint(\"pages/{slug}\")]",
            "public sealed record Request(string Slug, string Title) : ICommand;"), out var diagnostics);

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "ELHTTP008")
            .Which.GetMessage(null).Should().Contain("Sample.Manifest.Endpoint").And.Contain("'pages/{slug}'")
            .And.Contain("a POST endpoint binds its request from the JSON body only").And.Contain("drop the token")
            .And.Contain("GET or DELETE").And.Contain("[FromRoute]").And.Contain("[FromBody]");
    }

    private static string RouteSource(string attribute, string request) {
        return $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Microsoft.AspNetCore.Mvc;

            namespace Sample.Manifest;

            public sealed record Body(string Title);

            {{attribute}}
            public sealed class Endpoint : IHandler<Endpoint.Request, Result<Endpoint.Response>> {
                {{request}}
                public sealed record Response(string Name);

                public ValueTask<Result<Response>> HandleAsync(Request request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response("x"));
            }
            """;
    }

    [Fact]
    public void Manifest_FileResponseHandler_PublishesBothTransportEntries() {
        // A Result<ElarionFile> handler is a first-class citizen on every transport: HTTP streams the download,
        // the name-routed transports carry the canonical base64 envelope — so both entries are published and
        // the caller picks the efficient transport per payload.
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;

            namespace Sample.Manifest;

            public sealed record ExportQuery(string Liste) : IQuery;

            [Operation("exports.get")]
            [HttpEndpoint("exports/{liste}")]
            public sealed class GetExport : IHandler<ExportQuery, Result<ElarionFile>> {
                public ValueTask<Result<ElarionFile>> HandleAsync(ExportQuery request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<ElarionFile>>(
                        new ElarionFile(new byte[] { 1 }, "application/octet-stream"));
            }
            """;

        var generated = RunGenerator(source, out var diagnostics);

        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning).Should().BeEmpty();
        generated.Should().Contain("Elarion.Manifest.HttpEndpoint.v2");
        generated.Should().Contain("Elarion.Manifest.RpcMethod.v2");
        generated.Should().Contain("exports.get");
    }

    [Fact]
    public void Manifest_PublishesModuleEndpointsContributors() {
        const string source =
            """
            using Elarion.AspNetCore;
            using Microsoft.AspNetCore.Routing;

            namespace Sample.Manifest;

            [ModuleEndpoints("Billing")]
            public static class BillingWebEndpoints {
                public static void MapEndpoints(IEndpointRouteBuilder endpoints) { }
                public static IEndpointRouteBuilder ConfigureEndpointGroup(IEndpointRouteBuilder endpoints) => endpoints;
            }
            """;

        var generated = RunGenerator(source, out var diagnostics);

        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        generated.Should().Contain("Elarion.Manifest.ModuleEndpoints.v1")
            .And.Contain("Billing")
            .And.Contain("Sample.Manifest.BillingWebEndpoints");
    }

    [Fact]
    public void Manifest_PublishesRegisteredResourceFilters_AndLeavesOutBuildingBlocks() {
        const string source =
            """
            using System;
            using System.Linq.Expressions;
            using Elarion.Abstractions.Authorization;
            using Elarion.EntityFrameworkCore.Authorization;
            using Elarion.Abstractions.Identity;

            namespace Sample.Manifest;

            public sealed class Contact { public Guid Id { get; set; } public Guid OwnerId { get; set; } }

            [ResourceFilter<Contact>(OwnerProperty = "OwnerId", Register = false)]
            public sealed class ContactOwnerFilter : IQueryAuthorizer<Contact> {
                public Expression<Func<Contact, bool>>? GetFilter(ICurrentUser user, ResourceOperation operation) => null;
            }

            [ResourceFilter<Contact>(OwnerProperty = "OwnerId", Register = true)]
            public sealed class ContactAccess : IQueryAuthorizer<Contact> {
                public Expression<Func<Contact, bool>>? GetFilter(ICurrentUser user, ResourceOperation operation) => null;
            }
            """;

        var generated = RunGenerator(source, out var diagnostics);

        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        // A building block is composed by the application, so the host bootstrapper never learns of it.
        generated.Should().Contain("Elarion.Manifest.ResourceFilter.v1")
            .And.Contain("Sample.Manifest.ContactAccess")
            .And.NotContain("ContactOwnerFilter");
    }

    [Fact]
    public void Manifest_ANonPublicRegisteredResourceFilter_GetsAPublicRegistrar_ThatCompiles() {
        const string source =
            """
            using System;
            using System.Linq.Expressions;
            using Elarion.Abstractions.Authorization;
            using Elarion.EntityFrameworkCore.Authorization;
            using Elarion.Abstractions.Identity;

            namespace Sample.Manifest
            {
                internal sealed class Contact { public Guid Id { get; set; } public Guid OwnerId { get; set; } }

                [ResourceFilter<Contact>(OwnerProperty = "OwnerId")]
                internal sealed class ContactAccess : IQueryAuthorizer<Contact> {
                    public static ContactAccess Specification { get; } = new();
                    public Expression<Func<Contact, bool>>? GetFilter(ICurrentUser user, ResourceOperation operation) => null;
                }

                public sealed class Order { public Guid Id { get; set; } }

                [ResourceFilter<Order>(OwnerProperty = "Id")]
                public sealed class OrderAccess : IQueryAuthorizer<Order> {
                    public static OrderAccess Specification { get; } = new();
                    public Expression<Func<Order, bool>>? GetFilter(ICurrentUser user, ResourceOperation operation) => null;
                }
            }
            """;

        var generated = RunGenerator(source, out var diagnostics);

        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        generated.Should().Contain("public static class ContactAccessElarionRegistration")
            .And.Contain("global::Sample.Manifest.ContactAccessElarionRegistration")
            .And.Contain("TryAddSingleton<global::Elarion.EntityFrameworkCore.Authorization.IQueryAuthorizer<global::Sample.Manifest.Contact>>(services, global::Sample.Manifest.ContactAccess.Specification);")
            .And.NotContain("OrderAccessElarionRegistration", "a public filter is registered by name, as before");
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        CSharpCompilation.Create(
                "ManifestProducerWithRegistrar",
                [
                    CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: TestContext.Current.CancellationToken),
                    CSharpSyntaxTree.ParseText(generated, parseOptions, cancellationToken: TestContext.Current.CancellationToken)
                ],
                CreateMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Manifest_ModuleEndpointsWithoutHooks_WarnsElmod005AndPublishesNothing() {
        const string source =
            """
            using Elarion.AspNetCore;

            namespace Sample.Manifest;

            [ModuleEndpoints("Billing")]
            public static class BillingWebEndpoints {
                // Instance/arity mismatches are not hooks: nothing here is discoverable.
                public static void MapEndpoints(object first, object second) { }
            }
            """;

        var generated = RunGenerator(source, out var diagnostics);

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "ELMOD005" && diagnostic.Severity == DiagnosticSeverity.Warning);
        generated.Should().NotContain("Elarion.Manifest.ModuleEndpoints.v1");
    }

    [Fact]
    public void Spec0086_FR004_AnOperationThatDoesNotAnswerAResult_IsElrpc002_AnError() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;

            namespace Sample.Manifest;

            public sealed record AskQuery(int Id) : IQuery;

            [Operation("ask.now")]
            public sealed class Ask : IHandler<AskQuery, AskQuery> {
                public ValueTask<AskQuery> HandleAsync(AskQuery request, CancellationToken ct) =>
                    ValueTask.FromResult(request);
            }
            """;

        RunGenerator(source, out var diagnostics);

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "ELRPC002").Which.Should().Match<Diagnostic>(
            diagnostic => diagnostic.Severity == DiagnosticSeverity.Error
                          && diagnostic.GetMessage().Contains("answer a Result")
                          && diagnostic.GetMessage().Contains("remove [Operation]"));
    }

    // Spec 0086, FR-008 and FR-034: [McpTool] customizes what MCP carries; an operation MCP cannot carry is told so.
    [Fact]
    public void Spec0086_FR008_FR034_McpToolOnAStreamedFileOperation_IsElmcp003() {
        var source = StreamedFileOperation("").Replace(
            "[Operation(\"documents.download\")", "[McpTool(ToolName = \"download\")]\n[Operation(\"documents.download\")",
            StringComparison.Ordinal);

        RunGenerator(source, out var diagnostics);

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "ELMCP003").Which.GetMessage().Should()
            .Contain("documents.download").And.Contain("remove [McpTool]");
    }

    [Fact]
    public void Spec0086_FR008_FR034_McpToolOnAStreamOperation_IsElmcp003() {
        const string source =
            """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;

            namespace Sample.Manifest;

            public sealed record TailQuery(int Id) : IQuery;

            [Operation("history.tail"), McpTool(ToolName = "tail")]
            public sealed class Tail : IStreamHandler<TailQuery, int> {
                public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(TailQuery request, CancellationToken ct) =>
                    throw new System.NotSupportedException();
            }
            """;

        RunGenerator(source, out var diagnostics);

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "ELMCP003").Which.GetMessage().Should()
            .Contain("history.tail").And.Contain("remove [McpTool]");
    }

    // Spec 0086, FR-008: a transport carries what it can. An operation that answers a streamed file, and a stream
    // operation, are carried by no transport that routes by name, and need no Transports to say so.
    [Theory]
    [InlineData("")]
    [InlineData(", Transports = OperationTransports.None")]
    public void Spec0086_FR008_AStreamedFileOperation_BuildsWithoutTransports_AndIsOnNoNamedTransport(string transports) {
        var generated = RunGenerator(StreamedFileOperation(transports), out var diagnostics);

        diagnostics.Should().NotContain(diagnostic =>
            diagnostic.Severity == DiagnosticSeverity.Error || diagnostic.Id == "ELRPC002");
        generated.Should().NotContain("Elarion.Manifest.RpcMethod");
        generated.Should().Contain("Elarion.Manifest.HttpEndpoint").And.Contain("documents.download");
    }

    [Theory]
    [InlineData(", Transports = OperationTransports.Rpc")]
    [InlineData(", Transports = OperationTransports.Mcp | OperationTransports.Connection")]
    [InlineData(", Transports = OperationTransports.Agent")]
    [InlineData(", Transports = OperationTransports.All")]
    public void Spec0086_FR008_AStreamedFileOperation_NamingANamedTransport_IsElrpc005(string transports) {
        var generated = RunGenerator(StreamedFileOperation(transports), out var diagnostics);

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "ELRPC005").Which.Should().Match<Diagnostic>(
            diagnostic => diagnostic.Severity == DiagnosticSeverity.Error
                          && diagnostic.GetMessage().Contains("responds with ElarionStreamedFile")
                          && diagnostic.GetMessage().Contains("OperationTransports.None"));
        generated.Should().NotContain("Elarion.Manifest.RpcMethod");
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(", Transports = OperationTransports.None", null)]
    [InlineData(", Transports = OperationTransports.Rpc", "ELRPC005")]
    [InlineData(", Transports = OperationTransports.Connection | OperationTransports.Agent", "ELRPC005")]
    public void Spec0086_FR008_AStreamOperation_IsOnNoNamedTransport(string transports, string? expected) {
        var source =
            $$"""
              using System.Collections.Generic;
              using System.Threading;
              using System.Threading.Tasks;
              using Elarion.Abstractions;

              namespace Sample.Manifest;

              public sealed record TailQuery(int Id) : IQuery;

              [Operation("history.tail"{{transports}})]
              public sealed class Tail : IStreamHandler<TailQuery, int> {
                  public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(TailQuery request, CancellationToken ct) =>
                      throw new System.NotSupportedException();
              }
              """;

        var generated = RunGenerator(source, out var diagnostics);

        diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "ELRPC002", "a stream operation has its own shape");
        if (expected is null)
            diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        else
            diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == expected).Which.GetMessage().Should()
                .Contain("is a stream handler");
        generated.Should().NotContain("Elarion.Manifest.RpcMethod");
    }

    private static string StreamedFileOperation(string transports) {
        return $$"""
                 using System.IO;
                 using System.Threading;
                 using System.Threading.Tasks;
                 using Elarion.Abstractions;

                 namespace Sample.Manifest;

                 public sealed record DownloadQuery(int Id) : IQuery;

                 [Operation("documents.download"{{transports}}), HttpEndpoint("documents/{id:int}")]
                 public sealed class Download : IHandler<DownloadQuery, Result<ElarionStreamedFile>> {
                     public ValueTask<Result<ElarionStreamedFile>> HandleAsync(DownloadQuery request, CancellationToken ct) =>
                         ValueTask.FromResult<Result<ElarionStreamedFile>>(
                             ElarionStreamedFile.FromStream(new MemoryStream(), "application/pdf"));
                 }
                 """;
    }

    [Fact]
    public void Manifest_ReferencedAssemblyWithUnsupportedSchema_ReportsElmod003AndSkipsEntries() {
        // Regression (M18): a referenced assembly advertising an Elarion manifest whose schema version this
        // generator does not understand must be skipped LOUDLY (ELMOD003) rather than misparsed — silently
        // dropping its permission entries would weaken authorization.
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);

        // A hand-authored referenced manifest at an unknown schema version "999", carrying one permission entry
        // encoded in the manifest's length-prefixed field format (14:<ns>7:<resource>4:<verb>).
        const string producerSource =
            """
            [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.Schema", "999")]
            [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.Permission.v1", "14:Sample.Widgets7:widgets4:read")]
            """;
        var producer = CSharpCompilation.Create(
            "ReferencedManifestProducer",
            [CSharpSyntaxTree.ParseText(producerSource, parseOptions, cancellationToken: ct)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        producer.GetDiagnostics(ct)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        const string consumerSource =
            """

            """;
        var consumer = CSharpCompilation.Create(
            "ManifestConsumer",
            [CSharpSyntaxTree.ParseText(consumerSource, parseOptions, cancellationToken: ct)],
            [.. CreateMetadataReferences(), producer.ToMetadataReference()],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new AppModuleDiscoveryGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            optionsProvider: RootNamespaceOptions.Host);
        driver = driver.RunGenerators(consumer, ct);

        var diagnostics = driver.GetRunResult().Diagnostics;

        diagnostics.Should().Contain(diagnostic =>
            diagnostic.Id == "ELMOD003" && diagnostic.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Manifest_DuplicateModuleNames_ReportsElmod006AndPublishesOneWinner() {
        // Duplicate [AppModule] names either crash a module-keyed generator (duplicate AddSource hint) or emit
        // uncompilable bootstrapper code (CS0111/CS0152). The manifest generator — which always runs — reports
        // the duplicate and publishes only the deterministic winner (ordinal-first by type FQN).
        const string source =
            """
            using Elarion.Abstractions.Modules;

            namespace Alpha {
                [AppModule("Sales")]
                public static class AlphaSalesModule { }
            }

            namespace Beta {
                [AppModule("Sales")]
                public static class BetaSalesModule { }
            }
            """;

        var generated = RunGenerator(source, out var diagnostics);

        diagnostics.Should().ContainSingle(diagnostic =>
            diagnostic.Id == "ELMOD006" && diagnostic.Severity == DiagnosticSeverity.Error);
        generated.Should().Contain("Alpha.AlphaSalesModule");
        generated.Should().NotContain("Beta.BetaSalesModule");
    }

    [Fact]
    public void ReadsOrWritesThatDoNotMatchTheRequestKind_AreReported() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;

            namespace Sample.Misc;

            public sealed record R(string V);

            [Operation("misc.get"), Writes("misc")]
            public sealed class GetMisc : IHandler<GetMisc.Query, Result<R>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<R>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<R>>(new R("a"));
            }

            [Operation("misc.save"), Reads("misc")]
            public sealed class SaveMisc : IHandler<SaveMisc.Command, Result<R>> {
                public sealed record Command : ICommand;
                public ValueTask<Result<R>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<R>>(new R("a"));
            }
            """;

        RunGenerator(source, out var diagnostics);

        diagnostics.Where(d => d.Id == "ELRPC015").Should().HaveCount(2)
            .And.OnlyContain(d => d.Severity == DiagnosticSeverity.Warning);
    }

    private static string RunGenerator(string source, out IReadOnlyList<Diagnostic> diagnostics) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var compilation = CSharpCompilation.Create(
            "ManifestProducer",
            [tree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ElarionManifestGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);

        var result = driver.GetRunResult();
        diagnostics = result.Diagnostics;

        var generatedTree = result.GeneratedTrees.SingleOrDefault(tree =>
            string.Equals(Path.GetFileName(tree.FilePath), "ElarionManifest.g.cs", StringComparison.Ordinal));

        return generatedTree?.GetText().ToString() ?? string.Empty;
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
