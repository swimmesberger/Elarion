using System.Globalization;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Tests the module-aware, feature-flag-gated transport mapping emitted by <see cref="AppModuleDiscoveryGenerator"/>:
/// per-module <c>Map{Module}Http</c> / <c>Add{Module}Handlers</c> / <c>Get{Module}McpMetadata</c> methods, gated
/// aggregates (<c>MapElarionEndpoints</c> / <c>RegisterHandlers</c> / <c>GetMcpMetadata</c>), per-handler transport
/// flags on the single shared registry, and modules the host does not name switchable always mapped. Handlers and modules live in referenced
/// images and are consumed from generated Elarion manifest metadata.
/// </summary>
public sealed class ModuleBootstrapperTransportTests {
    private const string ModulesSource =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;

        namespace Sample.Billing {
            [AppModule("Billing")]
            public static class BillingModule { }

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("invoices/{id}")]
            public sealed class GetInvoice : IHandler<GetInvoice.Query, Result<GetInvoice.Response>> {
                public sealed record Query : IQuery { public required System.Guid Id { get; init; } }
                public sealed record Response(string Number);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response("INV"));
            }

            [Operation("invoices.get")]
            public sealed class GetInvoiceRpc : IHandler<GetInvoiceRpc.Query, Result<GetInvoiceRpc.Response>> {
                public sealed record Query { public required System.Guid Id { get; init; } }
                public sealed record Response(string Number);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response("INV"));
            }

            [Operation("invoices.archive", Transports = OperationTransports.Rpc)]
            public sealed class ArchiveInvoiceRpc : IHandler<ArchiveInvoiceRpc.Command, Result<ArchiveInvoiceRpc.Response>> {
                public sealed record Command { public required System.Guid Id { get; init; } }
                public sealed record Response(bool Ok);
                public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(true));
            }

            [Operation("invoices.summarize", Transports = OperationTransports.Mcp)]
            public sealed class SummarizeInvoiceRpc : IHandler<SummarizeInvoiceRpc.Query, Result<SummarizeInvoiceRpc.Response>> {
                public sealed record Query { public required System.Guid Id { get; init; } }
                public sealed record Response(string Summary);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response("S"));
            }

            [Operation("invoices.watch", Transports = OperationTransports.Connection)]
            public sealed class WatchInvoiceRpc : IHandler<WatchInvoiceRpc.Query, Result<WatchInvoiceRpc.Response>> {
                public sealed record Query { public required System.Guid Id { get; init; } }
                public sealed record Response(string State);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response("open"));
            }

            [Operation("invoices.explain", Transports = OperationTransports.Agent)]
            public sealed class ExplainInvoiceRpc : IHandler<ExplainInvoiceRpc.Query, Result<ExplainInvoiceRpc.Response>> {
                public sealed record Query { public required System.Guid Id { get; init; } }
                public sealed record Response(string Text);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response("T"));
            }

            [Operation("invoices.void", Transports = OperationTransports.All & ~OperationTransports.Agent)]
            public sealed class VoidInvoiceRpc : IHandler<VoidInvoiceRpc.Command, Result<VoidInvoiceRpc.Response>> {
                public sealed record Command { public required System.Guid Id { get; init; } }
                public sealed record Response(bool Ok);
                public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(true));
            }

            [Operation("invoices.annotate", Transports = OperationTransports.Rpc | OperationTransports.Connection)]
            public sealed class AnnotateInvoiceRpc : IHandler<AnnotateInvoiceRpc.Command, Result<AnnotateInvoiceRpc.Response>> {
                public sealed record Command { public required System.Guid Id { get; init; } }
                public sealed record Response(bool Ok);
                public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(true));
            }
        }

        namespace Sample.Shipping {
            [AppModule("Shipping")]
            public static class ShippingModule { }

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("shipments")]
            public sealed class CreateShipment : IHandler<CreateShipment.Command, Result<CreateShipment.Response>> {
                public sealed record Command : ICommand { public required string Address { get; init; } }
                public sealed record Response(System.Guid Id);
                public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(System.Guid.Empty));
            }

            [Operation("shipments.create")]
            public sealed class CreateShipmentRpc : IHandler<CreateShipmentRpc.Command, Result<CreateShipmentRpc.Response>> {
                public sealed record Command { public required string Address { get; init; } }
                public sealed record Response(System.Guid Id);
                public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(System.Guid.Empty));
            }
        }
        """;

    // The client metadata of an operation that requires its own permission (ADR-0141).
    // The errors an operation that takes its own permission declares (ADR-0141).
    private const string ImplicitErrors =
        "new global::Elarion.Abstractions.ErrorContract[] { "
        + "new global::Elarion.Abstractions.ErrorContract { Code = \"forbidden\", Kind = global::Elarion.Abstractions.ErrorKind.Forbidden }, "
        + "new global::Elarion.Abstractions.ErrorContract { Code = \"unauthorized\", Kind = global::Elarion.Abstractions.ErrorKind.Unauthorized } }";

    private static string Implicit(string operation, string module) {
        return $"new global::Elarion.Abstractions.Dispatch.OperationClientMetadata {{ Module = \"{module}\", RequiresAuthentication = true, "
               + $"Permissions = new string[] {{ \"{operation}\" }} }}";
    }

    private const string HostSource =
        """
        using Elarion.AspNetCore;

        """;

    [Fact]
    public void Bootstrapper_EmitsPerModuleTransportMethods() {
        var generated = RunGenerator(out _);

        // HTTP per-module methods plus one handler-registry method per module (the named bus).
        generated.Should().Contain(
            "public static global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder MapBillingHttp(");
        generated.Should().Contain(
            "public static global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder MapShippingHttp(");
        generated.Should().Contain(
            "public static global::Elarion.Abstractions.Dispatch.OperationDispatcher AddBillingHandlers(");
        generated.Should().Contain(
            "public static global::Elarion.Abstractions.Dispatch.OperationDispatcher AddShippingHandlers(");
        generated.Should().Contain(
            "global::Elarion.JsonRpc.Mcp.RpcMcpMethodMetadata[] GetBillingMcpMetadata()");

        // The per-module methods are extension methods on their receiver, so they read fluently at the
        // call site (e.g. app.MapGroup("/billing").MapBillingHttp(), dispatcher.AddBillingHandlers()).
        generated.Should().Contain("        this global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app)");
        generated.Should().Contain("        this global::Elarion.Abstractions.Dispatch.OperationDispatcher dispatcher)");

        // The per-module HTTP method maps that module's [HttpEndpoint] handler; the verb comes from the
        // request's CQRS marker (IQuery -> GET, ICommand -> POST). Binding is generator-owned (ADR-0071): the
        // GET binds its route token through the binder, and the POST reads the JSON body; ApiExplorer sees the
        // route parameter through the shape method's attributed parameter and the body through AcceptsMetadata.
        generated.Should().Contain("app.MapGet(\"invoices/{id}\",");
        generated.Should().Contain("app.MapPost(\"shipments\",");
        generated.Should().Contain(
            "global::Elarion.AspNetCore.ElarionHttpEndpointBinder.RouteValue<global::System.Guid>(__context, \"Id\", required: true, ref __errors)");
        generated.Should().Contain(
            ".ResolveBodyTypeInfo<global::Sample.Shipping.CreateShipment.Command>(app);");
        generated.Should().Contain(
            "[global::Microsoft.AspNetCore.Mvc.FromRoute(Name = \"Id\")] global::System.Guid @id");
        generated.Should().Contain(
            "new global::Microsoft.AspNetCore.Http.Metadata.AcceptsMetadata(new[] { \"application/json\" }, typeof(global::Sample.Shipping.CreateShipment.Command), false)");
        // Every binding-failure branch first asks the handler's admission gate, so a caller who may not call the
        // endpoint gets 401/403 rather than a 400 that discloses the parameter requirements.
        generated.Should().Contain(
            "if (!await global::Elarion.AspNetCore.ElarionHttpEndpointBinder.TryAdmitAsync<global::Sample.Shipping.CreateShipment.Command>(__context)) return;");
        generated.Should().Contain(
            "if (!await global::Elarion.AspNetCore.ElarionHttpEndpointBinder.TryAdmitAsync<global::Sample.Billing.GetInvoice.Query>(__context)) return;");
        // The per-module handler method maps that module's [Operation] operation onto the registry with its flags.
        generated.Should().Contain(
            "dispatcher.Map<global::Sample.Billing.GetInvoiceRpc.Query, global::Sample.Billing.GetInvoiceRpc.Response>(\"invoices.get\", global::Elarion.Abstractions.OperationTransports.All, errors: " + ImplicitErrors + ", client: new global::Elarion.Abstractions.Dispatch.OperationClientMetadata { Module = \"Billing\", RequiresAuthentication = true, Permissions = new string[] { \"invoices.get\" } });");

        // Each generated endpoint is tagged with its owning module so OpenAPI groups operations by module.
        generated.Should().Contain(".WithTags(\"Billing\")");
        generated.Should().Contain(".WithTags(\"Shipping\")");
        // No handler here is [Idempotent], so no idempotency marker is emitted.
        generated.Should().NotContain("ElarionIdempotentEndpointMetadata");

        // Each delegate's outermost catch wraps handler resolution and the whole pipeline, answering an unexpected
        // exception with the configured UnexpectedErrorOptions problem (an aborted request is not caught).
        generated.Should().Contain(
            "catch (global::System.Exception __exception) when (global::Elarion.AspNetCore.ElarionHttpResults.IsUnexpected(__context, __exception)) {");
        generated.Should().Contain(
            "__result = global::Elarion.AspNetCore.ElarionHttpResults.ToUnexpectedProblem(__context, __exception, \"Sample.Billing.GetInvoice\");");
        // Spec 0088, FR-010: a route is a caller's entry wherever it is called from, so it resolves the operation's way
        // in, and nothing else says who calls.
        generated.Should().NotContain("ApplicationCall");
        generated.Should().NotContain(".GetRequiredService<global::Elarion.Abstractions.IHandler<");
        System.Text.RegularExpressions.Regex.Count(generated,
                System.Text.RegularExpressions.Regex.Escape(".GetRequiredService<global::Elarion.Abstractions.IOperation<"))
            .Should().Be(System.Text.RegularExpressions.Regex.Count(generated, "var __handler = "));
    }

    // Spec 0065 (ADR-0219): an [HttpEndpoint] off the operation wire carries its client contract as inert metadata, under
    // its operation's name; a handler the client calls as an operation carries none. Since ADR-0245 such an endpoint is an
    // operation on no transport that routes by name (OperationTransports.None).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Spec0065_FR003_AnEndpointOffTheOperationWire_CarriesItsClientContract(bool referenced) {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Billing {
                [AppModule("Billing")]
                public static class BillingModule { }

                public sealed record Response(int Count);

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("invoices/{id:int}")]
                public sealed class CountInvoices : IHandler<CountInvoices.Query, Result<Response>> {
                    public sealed record Query(int Id) : IQuery;
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
                }

                [HttpEndpoint("drafts")]
                [Operation("drafts.create", Transports = OperationTransports.Connection)]
                public sealed class CreateDraft : IHandler<CreateDraft.Command, Result<Response>> {
                    public sealed record Command(string Title) : ICommand;
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) => default;
                }

                [HttpEndpoint("operations")]
                [Operation("operations.create")]
                public sealed class CreateOperation : IHandler<CreateOperation.Command, Result<Response>> {
                    public sealed record Command(string Title) : ICommand;
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) => default;
                }
            }
            """;

        var generated = referenced
            ? RunGenerator([CompileToImage(source, "Sample.Contracts")], out _)
            : RunGenerator(source, [], out _);
        const string ns = "global::Elarion.Abstractions.Dispatch";

        generated.Should().Contain(
            $".WithMetadata(new {ns}.HttpEndpointContract {{ Name = \"billing.countInvoices\", "
            + "Verb = global::Elarion.Abstractions.HttpVerb.Get, Route = \"invoices/{id:int}\", "
            + "RequestType = typeof(global::Sample.Billing.CountInvoices.Query), "
            + "ResponseType = typeof(global::Sample.Billing.Response), "
            + $"Members = new {ns}.HttpEndpointMember[] {{ new {ns}.HttpEndpointMember {{ Member = \"Id\", "
            + $"Source = {ns}.HttpMemberSource.Route, Name = \"Id\" }} }}, Errors = {ImplicitErrors}, "
            + $"Client = {Implicit("billing.countInvoices", "Billing")} }})");
        generated.Should().Contain("HttpEndpointContract { Name = \"drafts.create\"")
            .And.Contain("RequestIsBody = true");
        generated.Should().NotContain("HttpEndpointContract { Name = \"operations.create\"");
        generated.Should().Contain("(\"billing.countInvoices\", global::Elarion.Abstractions.OperationTransports.None,",
            "no transport that routes by name carries it");
    }

    [Fact]
    public void Spec0065_AManifestWrittenBeforeTheContract_StillMapsItsEndpoints() {
        var ct = TestContext.Current.CancellationToken;
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Billing {
                [AppModule("Billing")]
                public static class BillingModule { }
                public sealed record Response(int Count);

                [HttpEndpoint("invoices"), Operation]
                public sealed class ListInvoices : IHandler<ListInvoices.Query, Result<Response>> {
                    public sealed record Query : IQuery;
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
                }
            }
            """;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create("Sample.Old", [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            CreateMetadataReferences(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var manifest = CSharpGeneratorDriver.Create([new ElarionManifestGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGenerators(compilation, ct).GetRunResult().GeneratedTrees
            .Select(tree => tree.GetText(ct).ToString())
            .Single(static text => text.Contains("Elarion.Manifest.HttpEndpoint.v2"));
        // The last field is the contract; a manifest of an earlier version ends before it.
        var old = string.Join('\n', manifest.Split('\n').Select(static line =>
            line.Contains("Elarion.Manifest.HttpEndpoint.v2") ? WithoutLastField(line) : line));
        old.Should().NotBe(manifest);
        using var image = new MemoryStream();
        compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(old, parseOptions, cancellationToken: ct))
            .Emit(image, cancellationToken: ct).Success.Should().BeTrue();

        var generated = RunGenerator([MetadataReference.CreateFromImage(image.ToArray())], out _);

        generated.Should().Contain(".MapGet(\"invoices\",");
    }

    // Spec 0079 (ADR-0235): every generated route attaches its handler's error contract, so OpenAPI lists the statuses it
    // maps to; a handler the operation wire serves declares the same codes on its REST route as on the operation, and its
    // route carries no client contract, since the client calls the operation.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Spec0079_FR008_ARouteOfAnOperation_DeclaresTheOperationsErrors(bool referenced) {

        var generated = GenerateSeats(referenced);
        const string contract = "global::Elarion.Abstractions.ErrorContract";
        // The operation's registration states its contract; the REST route states the same one.
        const string registration = "(\"seats.book\", global::Elarion.Abstractions.OperationTransports.All, errors: ";
        var registered = generated[(generated.IndexOf(registration, StringComparison.Ordinal) + registration.Length)..];
        var errors = registered[..registered.IndexOf(", client: ", StringComparison.Ordinal)];
        errors.Should().Contain(
            $"new {contract} {{ Code = \"seat.taken\", Kind = global::Elarion.Abstractions.ErrorKind.Conflict, "
            + "DataType = typeof(global::Sample.Seats.SeatTaken) }");
        errors.Should().Contain($"new {contract} {{ Code = \"seat.unknown\", Kind = global::Elarion.Abstractions.ErrorKind.NotFound }}");

        generated.Should().Contain($".ProducesElarionErrors({errors})");
        generated.Should().NotContain("HttpEndpointContract { Name = \"seats.book\"");
        // A handler that declares nothing still documents the statuses every route can answer, and no fixed list.
        generated.Should().Contain($".ProducesElarionErrors(global::System.Array.Empty<{contract}>())");
        generated.Should().NotContain(".ProducesElarionErrors()");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Spec0075_ARouteCarriesItsHandlersRequirement(bool referenced) {
        var generated = GenerateSeats(referenced);

        // The operation's registration states the handler's requirement; its REST route carries the same one.
        var client = Argument(generated, "(\"seats.book\", global::Elarion.Abstractions.OperationTransports.All, ", "client: ");
        client.Should().Contain("RequiresAuthentication = true");
        generated.Should().Contain($".WithMetadata({client})");
        // An endpoint off the operation wire carries its handler's requirement too.
        generated.Should().Contain(
            ".WithMetadata(new global::Elarion.Abstractions.Dispatch.OperationClientMetadata { Module = \"Seats\", AllowAnonymous = true })");
    }

    [Theory]
    [InlineData("System.Collections.Generic.IReadOnlyList<string>")]
    [InlineData("System.Collections.Generic.IEnumerable<string>")]
    [InlineData("System.Collections.Generic.List<string>")]
    [InlineData("System.Collections.Generic.IReadOnlyDictionary<string, int>")]
    [InlineData("string[]")]
    [InlineData("int")]
    [InlineData("bool")]
    [InlineData("string")]
    [InlineData("System.Guid")]
    [InlineData("System.DateTimeOffset")]
    [InlineData("System.Text.Json.JsonElement")]
    [InlineData("Color")]
    [InlineData("IDerived")]
    [InlineData("InvoiceId")]
    [InlineData("Payload")]
    public void AnEndpoint_WhoseResponseHoldsAValue_AnswersWithIt(string response) {
        var generated = GenerateEndpointAnswering(response);

        generated.Should().Contain("ElarionHttpResults.ToResult").And.NotContain("ToNoContentResult");
        generated.Should().Contain("ProducesResponseTypeMetadata(200").And.NotContain("ProducesResponseTypeMetadata(204");
    }

    [Theory]
    [InlineData("Elarion.Abstractions.Results.Unit")]
    [InlineData("Nothing")]
    public void AnEndpoint_WhoseResponseHoldsNothing_AnswersNoContent(string response) {
        var generated = GenerateEndpointAnswering(response);

        generated.Should().Contain("ToNoContentResult").And.Contain("ProducesResponseTypeMetadata(204");
    }

    private static string GenerateEndpointAnswering(string response) {
        var source =
            $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Answers {
                [AppModule("Answers")]
                public static class AnswersModule { }

                public enum Color { Red }
                public interface IBase { string Name { get; } }
                public interface IDerived : IBase;
                [System.Text.Json.Serialization.JsonConverter(typeof(InvoiceIdConverter))]
                public readonly struct InvoiceId;
                public abstract class InvoiceIdConverter : System.Text.Json.Serialization.JsonConverter<InvoiceId>;
                public sealed record Payload(string Name);
                public sealed record Nothing;

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("answer")]
                public sealed class GetAnswer : IHandler<GetAnswer.Query, Result<{{response}}>> {
                    public sealed record Query : IQuery;
                    public ValueTask<Result<{{response}}>> HandleAsync(Query request, CancellationToken ct) => default;
                }
            }
            """;
        return RunGenerator([CompileToImage(source, "Sample.Contracts")], out _);
    }

    private const string HttpApiSource =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Routing;

        namespace Sample.Billing {
            [AppModule("Billing")]
            [HttpApi("public")]
            public static class BillingModule {
                public static IEndpointRouteBuilder ConfigureEndpointGroup(IEndpointRouteBuilder root) => root.MapGroup("/billing");
            }

            public sealed record Response(int Count);

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("invoices/{id}")]
            public sealed class GetInvoice : IHandler<GetInvoice.Query, Result<Response>> {
                public sealed record Query(int Id) : IQuery;
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
            }

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("invoices")]
            [HttpApi("partner")]
            public sealed class ListInvoices : IHandler<ListInvoices.Query, Result<Response>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
            }

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("invoices/import")]
            [HttpApi("partner")]
            [RequestLimits(MaxBytes = 1024)]
            public sealed class ImportInvoices : IHandler<ImportInvoices.Command, Result<Response>> {
                public sealed record Command(string Csv) : ICommand;
                public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) => default;
            }
        }

        namespace Sample.Shipping {
            [AppModule("Shipping")]
            public static class ShippingModule { }

            public sealed record Response(int Count);

            // The route template of ListInvoices, in no HTTP API: no duplicate, since the two are mapped apart.
            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("invoices")]
            public sealed class ListShipments : IHandler<ListShipments.Query, Result<Response>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
            }

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("parcels")]
            [HttpApi("public")]
            public sealed class ListParcels : IHandler<ListParcels.Query, Result<Response>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
            }
        }
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Spec0076_TheRoutesOfAnHttpApi_AreMappedByTheHostAndNotByMapElarion(bool referenced) {
        var generated = referenced
            ? RunGenerator([CompileToImage(HttpApiSource, "Sample.Contracts")], out var compilation)
            : RunGenerator(HttpApiSource, [], out compilation);
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        // FR-006: MapElarion maps the routes of no HTTP API only; Billing's routes are all in one.
        var mapElarion = Method(generated, "RouteGroupBuilder MapElarionEndpoints(");
        mapElarion.Should().Contain("MapShippingHttp(__elarionEndpoints);");
        mapElarion.Should().NotContain("Billing");
        generated.Should().NotContain("MapBillingHttp(");

        // FR-001, FR-002: the module's HTTP API, and the handler's own over it.
        var billing = Method(generated, "internal static void MapBillingHttpApi(");
        billing.Should().Contain("if (api == \"partner\")").And.Contain("if (api == \"public\")");
        billing[billing.IndexOf("\"partner\"", StringComparison.Ordinal)..billing.IndexOf("\"public\"", StringComparison.Ordinal)]
            .Should().Contain("\"invoices\"").And.Contain("\"invoices/import\"").And.Contain(".LimitElarionRequestBody(1024L)");
        billing[billing.IndexOf("\"public\"", StringComparison.Ordinal)..].Should().Contain("\"invoices/{id}\"");

        // FR-007: the module's group hook receives the HTTP API's group, inside the module.
        var mapApi = Method(generated, "internal static void MapElarionHttpApi(");
        mapApi.Should().Contain("if (api == \"partner\" || api == \"public\")")
            .And.Contain("var BillingEndpoints = global::Sample.Billing.BillingModule.ConfigureEndpointGroup(endpoints);")
            .And.Contain("MapBillingHttpApi(BillingEndpoints, api);")
            .And.Contain("MapShippingHttpApi(endpoints, api);");

        generated.Should().Contain(
            "new global::Elarion.AspNetCore.ElarionHttpApiMap(new string[] { \"partner\", \"public\" }, MapElarionHttpApi)");
    }

    // The client calls it as an operation; the contract is on the route because outsiders call that one.
    [Fact]
    public void Spec0161_AnOperationThatIsARouteOfAnHttpApi_CarriesItsContractOnTheRoute() {
        const string route = "[HttpEndpoint(\"parcels\")]";
        var source = HttpApiSource.Replace(
            $"[Operation(Transports = OperationTransports.None)]\n    {route}", $"[Operation(\"shipping.listParcels\")]\n    {route}",
            StringComparison.Ordinal);
        source.Should().NotBe(HttpApiSource);

        var generated = RunGenerator(source, [], out _);

        const string contract = "HttpEndpointContract { Name = \"shipping.listParcels\"";
        generated.Should().Contain(contract);
        var emitted = generated[generated.IndexOf(contract, StringComparison.Ordinal)..];
        emitted[..emitted.IndexOf('\n')].Should().Contain("OnOperationWire = true");
        RunGenerator(HttpApiSource, [], out _).Should().NotContain("OnOperationWire");
    }

    [Fact]
    public void Spec0076_OneRouteTemplateInTwoHttpApis_IsNoDuplicate() {
        RunGeneratorDiagnostics(HttpApiSource).Should().NotContain(static diagnostic => diagnostic.Id == "ELHTTP002");
    }

    [Fact]
    public void Spec0076_FR014_AHostWithoutAnHttpApi_RegistersNoMap() {
        var generated = RunGenerator(out _);

        generated.Should().NotContain("ElarionHttpApiMap").And.NotContain("HttpApi(");
    }

    // The text of the generated method whose signature contains `signature`, up to its closing brace.
    private static string Method(string generated, string signature) {
        var start = generated.IndexOf(signature, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"the bootstrapper declares {signature}");
        return generated[start..generated.IndexOf("\n    }\n", start, StringComparison.Ordinal)];
    }

    private const string SeatsSource =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;

        namespace Sample.Seats {
            [AppModule("Seats")]
            public static class SeatsModule { }

            public sealed record Response(int Count);
            public sealed record SeatTaken(string By);

            [HttpEndpoint("seats")]
            [Operation("seats.book")]
            [ProducesError("seat.taken", ErrorKind.Conflict, typeof(SeatTaken))]
            [ProducesError("seat.unknown", ErrorKind.NotFound)]
            public sealed class BookSeat : IHandler<BookSeat.Command, Result<Response>> {
                public sealed record Command(string Seat) : ICommand;
                public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) => default;
            }

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("seats/count")]
            [AllowAnonymous]
            public sealed class CountSeats : IHandler<CountSeats.Query, Result<Response>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
            }
        }
        """;

    private static string GenerateSeats(bool referenced) {
        return referenced
            ? RunGenerator([CompileToImage(SeatsSource, "Sample.Contracts")], out _)
            : RunGenerator(SeatsSource, [], out _);
    }

    // The argument named `name` of the call that follows `call` in the generated source: up to the comma or the
    // parenthesis that ends it at its own depth.
    private static string Argument(string generated, string call, string name) {
        var rest = generated[(generated.IndexOf(call, StringComparison.Ordinal) + call.Length)..];
        rest = rest[(rest.IndexOf(name, StringComparison.Ordinal) + name.Length)..];
        var depth = 0;
        for (var index = 0; index < rest.Length; index++) {
            switch (rest[index]) {
                case '(' or '{' or '[':
                    depth++;
                    break;
                case ')' or '}' or ']' when depth == 0:
                    return rest[..index];
                case ')' or '}' or ']':
                    depth--;
                    break;
                case ',' when depth == 0:
                    return rest[..index];
            }
        }

        return rest;
    }

    // A manifest line whose encoded value ends before its last length-prefixed field, as a generator before that field
    // wrote it. The value holds type names and codes only, so its literal has no escapes to account for.
    private static string WithoutLastField(string line) {
        var start = line.LastIndexOf(", \"", StringComparison.Ordinal) + 3;
        var end = line.LastIndexOf('"');
        var value = line[start..end];
        var index = 0;
        var lastField = 0;
        while (index < value.Length) {
            lastField = index;
            var colon = value.IndexOf(':', index);
            index = colon + 1 + Math.Max(int.Parse(value[index..colon], CultureInfo.InvariantCulture), 0);
        }

        return line[..start] + value[..lastField] + line[end..];
    }

    [Fact]
    public void Spec0065_FR007_TwoEndpointsWithOneClientName_Warn() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Billing {
                [AppModule("Billing")]
                public static class BillingModule { }
                public sealed record Response(int Count);
            }
            namespace Sample.Billing.Invoices {
                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("invoices/export")]
                public sealed class Export : IHandler<Export.Query, Result<Response>> {
                    public sealed record Query : IQuery;
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
                }
            }
            namespace Sample.Billing.Offers {
                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("offers/export")]
                public sealed class Export : IHandler<Export.Query, Result<Response>> {
                    public sealed record Query : IQuery;
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
                }
            }
            """;

        var diagnostics = RunGeneratorDiagnostics(source);

        diagnostics.Should().ContainSingle(static d => d.Id == "ELHTTP009")
            .Which.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Should().Contain("Sample.Billing.Invoices.Export").And.Contain("Sample.Billing.Offers.Export")
            .And.Contain("billing.export");
    }

    [Fact]
    public void Bootstrapper_MarksIdempotentHttpEndpoints() {
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Idempotency;
            using Elarion.Abstractions.Modules;

            namespace Sample.Payments {
                [AppModule("Payments")]
                public static class PaymentsModule { }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("payments")]
                [Idempotent]
                public sealed class CreatePayment : IHandler<CreatePayment.Command, Result<CreatePayment.Response>> {
                    public sealed record Command : ICommand { public required string Amount { get; init; } }
                    public sealed record Response(System.Guid Id);
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(System.Guid.Empty));
                }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("payments/{id}")]
                public sealed class GetPayment : IHandler<GetPayment.Query, Result<GetPayment.Response>> {
                    public sealed record Query : IQuery { public required System.Guid Id { get; init; } }
                    public sealed record Response(System.Guid Id);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(request.Id));
                }
            }
            """;

        var generated = RunGenerator(modulesSource, out _);

        // The [Idempotent] POST endpoint carries the inert marker the OpenAPI package reads; the plain GET does not,
        // so the marker appears exactly once across both mapped endpoints.
        generated.Should().Contain("app.MapPost(\"payments\",");
        generated.Should().Contain("app.MapGet(\"payments/{id}\",");
        generated.Should()
            .Contain(".WithMetadata(global::Elarion.AspNetCore.ElarionIdempotentEndpointMetadata.Instance)");
        generated.Should().Contain(".WithTags(\"Payments\")");
        generated.Split("ElarionIdempotentEndpointMetadata").Length.Should().Be(2);
    }

    [Fact]
    public void Bootstrapper_MarksAllowAnonymousHttpEndpoints() {
        // [AllowAnonymous] (declared on the handler or inherited from a base handler) must survive the manifest
        // round-trip and reach the route as ASP.NET's IAllowAnonymous, so a host FallbackPolicy or a group-wide
        // RequireAuthorization leaves the public endpoint open. Nothing else is inferred from handler attributes:
        // a guarded handler's route gets no authorization metadata (that policy stays the host's).
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Authorization;
            using Elarion.Abstractions.Modules;

            namespace Sample.Portal {
                [AppModule("Portal")]
                public static class PortalModule { }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("public/status")]
                [AllowAnonymous]
                public sealed class GetStatus : IHandler<GetStatus.Query, Result<GetStatus.Response>> {
                    public sealed record Query : IQuery;
                    public sealed record Response(string State);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("ok"));
                }

                [AllowAnonymous]
                public abstract class PublicHandler<TRequest, TResponse> : IHandler<TRequest, Result<TResponse>> {
                    public abstract ValueTask<Result<TResponse>> HandleAsync(TRequest request, CancellationToken ct);
                }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("public/terms")]
                public sealed class GetTerms : PublicHandler<GetTerms.Query, GetTerms.Response> {
                    public sealed record Query : IQuery;
                    public sealed record Response(string Text);
                    public override ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("terms"));
                }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("accounts/me")]
                [RequirePermission("accounts", "read")]
                public sealed class GetAccount : IHandler<GetAccount.Query, Result<GetAccount.Response>> {
                    public sealed record Query : IQuery;
                    public sealed record Response(string Name);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("me"));
                }
            }
            """;

        var generated = RunGenerator(modulesSource, out var compilationWithGenerated);

        generated.Split(".AllowAnonymous()").Length.Should().Be(3, "exactly the two anonymous routes are opened");
        RouteChain(generated, "public/status").Should().Contain(".AllowAnonymous()");
        RouteChain(generated, "public/terms").Should().Contain(".AllowAnonymous()");
        RouteChain(generated, "accounts/me").Should().NotContain(".AllowAnonymous()")
            .And.NotContain("RequireAuthorization");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_RegistersClientMetadataThroughTheManifest() {
        // What a client may know before calling — evaluable requirements, a server-only flag and [ClientTag] hints —
        // is read off the handler (base types included), with the permission an operation requires by default
        // (its name, ADR-0141) merged in, and survives the manifest round-trip.
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Authorization;
            using Elarion.Abstractions.Modules;

            namespace Sample.Ledger {
                [AppModule("Ledger")]
                public static class LedgerModule { }

                public sealed record Command;
                public sealed record Response(bool Ok);

                [ClientTag("timeout", "30s")]
                public abstract class SlowHandler : IHandler<Command, Result<Response>> {
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(true));
                }

                [Operation("ledger.import")]
                [RequirePermission("ledger", "write")]
                [RequirePermission("ledger", "import")]
                [RequirePolicy("BusinessHours")]
                [ClientTag("timeout", "180s")]
                [ClientTag("viewAs", "refused")]
                public sealed class ImportLedger : SlowHandler;

                [Operation("ledger.status")]
                [AllowAnonymous]
                [ClientTag("cache", "short")]
                public sealed class LedgerStatus : IHandler<LedgerStatus.Query, Result<Response>> {
                    public sealed record Query;
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(true));
                }

                [Operation("ledger.summary")]
                public sealed class LedgerSummary : IHandler<LedgerSummary.Query, Result<Response>> {
                    public sealed record Query;
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(true));
                }
            }

            namespace Sample.Open {
                [AppModule("Open")]
                public static class OpenModule { }

                [Operation("open.ping")]
                public sealed class Ping : IHandler<Ping.Query, Result<Ping.Response>> {
                    public sealed record Query;
                    public sealed record Response(bool Ok);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(true));
                }
            }
            """;

        var generated = RunGenerator(modulesSource, out var compilationWithGenerated);

        const string metadata = "new global::Elarion.Abstractions.Dispatch.OperationClientMetadata";
        // Permissions and roles sorted; the derived handler's tag overrides the base's; a policy is server-only.
        generated.Should().Contain(
            $"\"ledger.import\", global::Elarion.Abstractions.OperationTransports.All, errors: ");
        generated.Should().Contain(
            $"client: {metadata} {{ Module = \"Ledger\", RequiresAuthentication = true, Permissions = new string[] {{ \"ledger.import\", \"ledger.write\" }}, HasServerChecks = true, Tags = new global::System.Collections.Generic.Dictionary<string, string> {{ [\"timeout\"] = \"180s\", [\"viewAs\"] = \"refused\" }} }});");
        // [AllowAnonymous] drops every requirement, the operation's own included; tags stay.
        generated.Should().Contain(
            $"client: {metadata} {{ Module = \"Ledger\", AllowAnonymous = true, Tags = new global::System.Collections.Generic.Dictionary<string, string> {{ [\"cache\"] = \"short\" }} }});");
        // No declaration of its own: the operation requires a signed-in caller holding its own permission.
        generated.Should().Contain(
            $"(\"ledger.summary\", global::Elarion.Abstractions.OperationTransports.All, errors: {ImplicitErrors}, client: {Implicit("ledger.summary", "Ledger")});");
        generated.Should().Contain(
            $"(\"open.ping\", global::Elarion.Abstractions.OperationTransports.All, errors: {ImplicitErrors}, client: {Implicit("open.ping", "Open")});");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_RegistersClientMetadataForHostCompilationHandlers() {
        // The single-project layout resolves the operation's own permission from the current compilation, the same
        // way the registration generator passes it to the authorization decorator.
        const string hostSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Authorization;
            using Elarion.Abstractions.Modules;
            using Elarion.AspNetCore;


            namespace Host.App {
                [AppModule("App")]
                public static class AppModule { }

                [Operation("things.list")]
                [RequireRole("Clerk")]
                public sealed class ListThings : IHandler<ListThings.Query, Result<ListThings.Response>> {
                    public sealed record Query : IQuery;
                    public sealed record Response(int Count);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(0));
                }

                [Operation("things.count")]
                public sealed class CountThings : IHandler<CountThings.Query, Result<CountThings.Response>> {
                    public sealed record Query : IQuery;
                    public sealed record Response(int Count);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(0));
                }
            }
            """;

        var generated = RunGenerator(hostSource, [], out var compilationWithGenerated);

        const string metadata = "new global::Elarion.Abstractions.Dispatch.OperationClientMetadata";
        generated.Should().Contain("(\"things.list\", global::Elarion.Abstractions.OperationTransports.All, errors: ");
        generated.Should().Contain(
            $"client: {metadata} {{ Module = \"App\", RequiresAuthentication = true, Roles = new string[] {{ \"Clerk\" }} }});");
        generated.Should().Contain(
            $"(\"things.count\", global::Elarion.Abstractions.OperationTransports.All, errors: {ImplicitErrors}, client: {Implicit("things.count", "App")});");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_MapElarionEndpointsReturnsOneRouteGroupForEveryMappedEndpoint() {
        var generated = RunGenerator(out _);

        // Everything maps into one prefix-less group the host can attach conventions to.
        generated.Should().Contain(
            "internal static global::Microsoft.AspNetCore.Routing.RouteGroupBuilder MapElarionEndpoints(");
        generated.Should().Contain(
            "var __elarionEndpoints = global::Microsoft.AspNetCore.Builder.EndpointRouteBuilderExtensions.MapGroup(endpoints, string.Empty);");
        generated.Should().Contain("        return __elarionEndpoints;");
    }

    // The registration statement of one generated route: from its Map* call to the end of its metadata chain.
    private static string RouteChain(string generated, string route) {
        var start = generated.IndexOf($"(\"{route}\",", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, "the route {0} should be mapped", route);
        var end = generated.IndexOf(".WithMetadata(__shape", start, StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);
        return generated[start..end];
    }

    [Fact]
    public void Bootstrapper_CopiesDataAnnotationsOntoShapeParameters() {
        // The DTO's constant-argument DataAnnotations must survive the manifest round-trip (the handler lives
        // in a referenced image) and re-appear as attribute applications on the shape-method parameters, so
        // route/query constraints keep flowing into the OpenAPI document (issue #131 / ADR-0071).
        const string modulesSource =
            """
            using System.ComponentModel.DataAnnotations;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Catalog {
                [AppModule("Catalog")]
                public static class CatalogModule { }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("products")]
                public sealed class SearchProducts : IHandler<SearchProducts.Query, Result<SearchProducts.Response>> {
                    public sealed record Query : IQuery {
                        [Range(1, 120)] public required int Page { get; init; }
                        [StringLength(100, MinimumLength = 3)] public string? Term { get; init; }
                    }
                    public sealed record Response(int Count);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(0));
                }
            }
            """;

        var generated = RunGenerator(modulesSource, out var compilationWithGenerated);

        generated.Should().Contain(
            "[global::Microsoft.AspNetCore.Mvc.FromQuery(Name = \"Page\")] [global::System.ComponentModel.DataAnnotations.RangeAttribute(1, 120)] int @page");
        generated.Should().Contain(
            "[global::Microsoft.AspNetCore.Mvc.FromQuery(Name = \"Term\")] [global::System.ComponentModel.DataAnnotations.StringLengthAttribute(100, MinimumLength = 3)] string? @term");

        // The copied attribute applications are real code on the shape method — they must compile.
        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_GatesSwitchableModulesOnly() {
        var generated = RunGenerator(out _);

        // An always-on module (Billing) is mapped unconditionally on every transport — never wrapped in IsModuleEnabled.
        generated.Should().Contain("        MapBillingHttp(__elarionEndpoints);");
        generated.Should().Contain("        AddBillingHandlers(dispatcher);");
        generated.Should().NotContain("if (IsModuleEnabled(configuration, \"Billing\"))");

        // The switchable module (Shipping) is gated by its switch on every transport.
        generated.Should().Contain("if (IsModuleEnabled(configuration, \"Shipping\"))");
        generated.Should().Contain("MapShippingHttp(__elarionEndpoints);");
        generated.Should().Contain("AddShippingHandlers(dispatcher);");
    }

    [Fact]
    public void Bootstrapper_EmitsGatedDispatcherAggregates() {
        var generated = RunGenerator(out _);

        generated.Should().Contain(
            "internal static global::Elarion.Abstractions.Dispatch.OperationDispatcher RegisterHandlers(");
        generated.Should().Contain(
            "internal static global::Elarion.JsonRpc.Mcp.IRpcMcpMetadataSource GetMcpMetadata(");
        generated.Should().Contain(
            "global::Microsoft.Extensions.Configuration.IConfiguration configuration)");
        generated.Should().Contain("return dispatcher;");

        // The handler aggregate is an extension method on the shared registry
        // (dispatcher.RegisterHandlers(configuration)).
        generated.Should().Contain("        this global::Elarion.Abstractions.Dispatch.OperationDispatcher dispatcher,");

        // The aggregates compose the per-module handler registration and MCP metadata.
        generated.Should().Contain("AddBillingHandlers(dispatcher);");
        generated.Should().Contain("methods.AddRange(GetBillingMcpMetadata());");
    }

    [Fact]
    public void Bootstrapper_SelectsTransportSurfacesPerHandler() {
        var generated = RunGenerator(out _);

        var handlers = Slice(generated, "OperationDispatcher AddBillingHandlers(");
        var mcpMetadata = Slice(generated, "RpcMcpMethodMetadata[] GetBillingMcpMetadata()");

        // The single registry method maps every operation with its transport flags: "both" -> All,
        // a JSON-RPC-only -> JsonRpc, an MCP-only -> Mcp.
        handlers.Should().Contain("\"invoices.get\", global::Elarion.Abstractions.OperationTransports.All");
        handlers.Should().Contain("\"invoices.archive\", global::Elarion.Abstractions.OperationTransports.Rpc");
        handlers.Should().Contain("\"invoices.summarize\", global::Elarion.Abstractions.OperationTransports.Mcp");
        // Connection-only and composed flags survive the model round-trip (ADR-0053).
        handlers.Should().Contain("\"invoices.watch\", global::Elarion.Abstractions.OperationTransports.Connection");
        handlers.Should().Contain(
            "\"invoices.annotate\", global::Elarion.Abstractions.OperationTransports.Rpc | global::Elarion.Abstractions.OperationTransports.Connection");

        // The MCP tool table mirrors the MCP surface: the "both" and MCP-only operations, never the
        // JSON-RPC-only or connection-only ones.
        mcpMetadata.Should().Contain("MethodName = \"invoices.get\"")
            .And.Contain("MethodName = \"invoices.summarize\"");
        mcpMetadata.Should().NotContain("invoices.archive");
        mcpMetadata.Should().NotContain("invoices.watch");
        mcpMetadata.Should().NotContain("invoices.annotate");
    }

    [Fact]
    public void Bootstrapper_CarriesTheAgentTransportToTheRegistryAndTheToolTable() {
        var generated = RunGenerator(out _);

        var handlers = Slice(generated, "OperationDispatcher AddBillingHandlers(");
        var mcpMetadata = Slice(generated, "RpcMcpMethodMetadata[] GetBillingMcpMetadata()");
        const string ns = "global::Elarion.Abstractions.OperationTransports";

        // ADR-0207: an agent-only operation, and one that opts out of agents as one opts out of MCP.
        handlers.Should().Contain($"\"invoices.explain\", {ns}.Agent,");
        handlers.Should().Contain($"\"invoices.void\", {ns}.Rpc | {ns}.Mcp | {ns}.Connection,");

        // The tool table describes every operation an MCP client or an agent may call, and says which may.
        Entry(mcpMetadata, "invoices.explain").Should().Contain($"Transports = {ns}.Agent,");
        Entry(mcpMetadata, "invoices.get").Should().Contain($"Transports = {ns}.Mcp | {ns}.Agent,");
        Entry(mcpMetadata, "invoices.void").Should().NotContain("Transports =", "an MCP-only entry keeps the default");
        Entry(mcpMetadata, "invoices.summarize").Should().NotContain("Transports =");
    }

    [Fact]
    public void Spec0077_TheToolTableNamesModuleAndTags_AndTheDeclarationsListEveryOperation() {
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Notes {
                [AppModule("Notes")]
                public static class NotesModule { }

                public sealed record Response(bool Ok);

                [Operation("notes.list")]
                [ClientTag("assistant", "true")]
                public sealed class ListNotes : IHandler<ListNotes.Query, Result<Response>> {
                    public sealed record Query : IQuery;
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(true));
                }

                [Operation("notes.export", Transports = OperationTransports.Rpc)]
                public sealed class ExportNotes : IHandler<ExportNotes.Query, Result<Response>> {
                    public sealed record Query : IQuery;
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(true));
                }
            }
            """;
        const string ns = "global::Elarion.Abstractions.OperationTransports";

        var generated = RunGenerator(modulesSource, out _);

        // A tool selection chooses from the table by module and tag (ADR-0234) …
        var table = Slice(generated, "RpcMcpMethodMetadata[] GetNotesMcpMetadata()");
        Entry(table, "notes.list").Should().Contain("Module = \"Notes\",").And.Contain("Tags = new string[] { \"assistant\" },");
        table.Should().NotContain("notes.export");

        // … and is checked against every module and operation, on a tool surface or not.
        Slice(generated, "ToolDeclarations GetToolDeclarations()").Should()
            .Contain("\"Notes\",")
            .And.Contain($"new global::Elarion.JsonRpc.Mcp.DeclaredOperation {{ Name = \"notes.export\", Module = \"Notes\", Transports = {ns}.Rpc }},")
            .And.Contain(
                $"new global::Elarion.JsonRpc.Mcp.DeclaredOperation {{ Name = \"notes.list\", Module = \"Notes\", Transports = {ns}.All, Tags = new string[] {{ \"assistant\" }} }},");
        generated.Should().Contain("new global::Elarion.JsonRpc.Mcp.RpcMcpMetadataSource(methods, GetToolDeclarations());");
    }

    // Spec 0086, FR-006: an operation on no transport that routes by name is still an operation, mapped with no transport.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Spec0086_FR006_AnOperationOnNoTransport_IsOfferedByNoTransportThatRoutesByName(bool referenced) {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Quotes {
                [AppModule("Quotes")]
                public static class QuotesModule { }

                public sealed record Response(int Price);

                [Operation("quotes.get", Transports = OperationTransports.None)]
                public sealed class GetQuote : IHandler<GetQuote.Query, Result<Response>> {
                    public sealed record Query(int Id) : IQuery;
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
                }

                [Operation("quotes.list")]
                public sealed class ListQuotes : IHandler<ListQuotes.Query, Result<Response>> {
                    public sealed record Query : IQuery;
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) => default;
                }
            }
            """;
        const string ns = "global::Elarion.Abstractions.OperationTransports";

        var generated = referenced
            ? RunGenerator([CompileToImage(source, "Sample.Quotes")], out _)
            : RunGenerator(source, [], out _);

        // Mapped with no transport: the operation wire, MCP, connections and agents filter their routes by it.
        Slice(generated, "OperationDispatcher AddQuotesHandlers(").Should()
            .Contain($"(\"quotes.get\", {ns}.None, errors: ")
            .And.Contain($"(\"quotes.list\", {ns}.All, errors: ");
        Slice(generated, "RpcMcpMethodMetadata[] GetQuotesMcpMetadata()").Should()
            .Contain("MethodName = \"quotes.list\"")
            .And.NotContain("quotes.get");
        Slice(generated, "ToolDeclarations GetToolDeclarations()").Should()
            .Contain($"DeclaredOperation {{ Name = \"quotes.get\", Module = \"Quotes\", Transports = {ns}.None }},");
        generated.Should().Contain("Operations = new string[] { \"quotes.list\" },", "the module's URLs are the wire's");
    }

    [Fact]
    public void Spec0086_FR006_AModuleWithOnlyAnOperationOnNoTransport_UsesNoOperationWire() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Quotes {
                [AppModule("Quotes")]
                public static class QuotesModule { }

                [Operation("quotes.get", Transports = OperationTransports.None)]
                public sealed class GetQuote : IHandler<GetQuote.Query, Result<int>> {
                    public sealed record Query(int Id) : IQuery;
                    public ValueTask<Result<int>> HandleAsync(Query request, CancellationToken ct) => default;
                }
            }
            """;

        var generated = RunGenerator([CompileToImage(source, "Sample.Quotes")], out _);

        generated.Should().Contain("(\"quotes.get\", global::Elarion.Abstractions.OperationTransports.None, ");
        generated.Should().NotContain("ElarionCapability.Rpc").And.NotContain("GetQuotesMcpMetadata");
    }

    // Spec 0086, FR-008: an operation that answers a streamed file is carried by its route alone, with or without
    // Transports = None, and its route carries its client contract as a route off the operation wire does.
    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData(", Transports = OperationTransports.None", true)]
    public void Spec0086_FR008_AStreamedFileOperation_IsCarriedByItsRoute(string transports, bool referenced) {
        var source =
            $$"""
              using System.IO;
              using System.Threading;
              using System.Threading.Tasks;
              using Elarion.Abstractions;
              using Elarion.Abstractions.Modules;

              namespace Sample.Readings {
                  [AppModule("Readings")]
                  public static class ReadingsModule { }

                  [Operation("readings.export"{{transports}}), HttpEndpoint("readings/export")]
                  public sealed class ExportReadings : IHandler<ExportReadings.Query, Result<ElarionStreamedFile>> {
                      public sealed record Query : IQuery;
                      public ValueTask<Result<ElarionStreamedFile>> HandleAsync(Query request, CancellationToken ct) =>
                          ValueTask.FromResult<Result<ElarionStreamedFile>>(
                              ElarionStreamedFile.FromStream(new MemoryStream(), "text/csv"));
                  }

                  [Operation("readings.list")]
                  public sealed class ListReadings : IHandler<ListReadings.Query, Result<int>> {
                      public sealed record Query : IQuery;
                      public ValueTask<Result<int>> HandleAsync(Query request, CancellationToken ct) => default;
                  }
              }
              """;

        Compilation compilation;
        var generated = referenced
            ? RunGenerator([CompileToImage(source, "Sample.Readings")], out compilation)
            : RunGenerator(source, [], out compilation);

        generated.Should().Contain("app.MapMethods(\"readings/export\", new[] { \"GET\", \"HEAD\" },")
            .And.Contain("global::Elarion.AspNetCore.ElarionHttpResults.ToStreamedFileResult(")
            .And.Contain("HttpEndpointContract { Name = \"readings.export\"");
        generated.Should().NotContain("(\"readings.export\", global::Elarion.Abstractions.OperationTransports.");
        Slice(generated, "RpcMcpMethodMetadata[] GetReadingsMcpMetadata()").Should().NotContain("readings.export");
        Slice(generated, "ToolDeclarations GetToolDeclarations()").Should().NotContain("readings.export");
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    private static string Entry(string table, string method) {
        const string entry = "new global::Elarion.JsonRpc.Mcp.RpcMcpMethodMetadata";
        var at = table.IndexOf($"MethodName = \"{method}\"", StringComparison.Ordinal);
        at.Should().BeGreaterThanOrEqualTo(0, $"the table describes {method}");
        var start = table.LastIndexOf(entry, at, StringComparison.Ordinal);
        var next = table.IndexOf(entry, at, StringComparison.Ordinal);
        return table[start..(next < 0 ? table.Length : next)];
    }

    [Fact]
    public void Bootstrapper_SanitizesTransportMethodNamesForNonIdentifierModuleNames() {
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.BillingInvoicing {
                [AppModule("Billing.Invoicing")]
                public static class BillingInvoicingModule { }

                [HttpEndpoint("invoices")]
                [Operation("invoices.list")]
                public sealed class ListInvoices : IHandler<ListInvoices.Query, Result<ListInvoices.Response>> {
                    public sealed record Query : IQuery;
                    public sealed record Response(string Number);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("INV"));
                }
            }
            """;

        var generated = RunGenerator(modulesSource, out var compilationWithGenerated);

        generated.Should().Contain("MapBilling_Invoicing_")
            .And.Contain("AddBilling_Invoicing_");
        generated.Should().NotContain("MapBilling.InvoicingHttp");
        generated.Should().Contain("IsModuleEnabled(configuration, \"Billing.Invoicing\")");
        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_MapsFileResponseEndpointThroughFileTranslation() {
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Files {
                [AppModule("Files")]
                public static class FilesModule { }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("files/{id}")]
                public sealed class DownloadFile : IHandler<DownloadFile.Query, Result<ElarionFile>> {
                    public sealed record Query : IQuery { public required System.Guid Id { get; init; } }
                    public ValueTask<Result<ElarionFile>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<ElarionFile>>(
                            new ElarionFile(new byte[] { 1 }, "application/octet-stream"));
                }
            }
            """;

        var generated = RunGenerator(modulesSource, out var compilationWithGenerated);

        // A Result<ElarionFile> endpoint goes through the file translation and advertises a binary payload
        // (plus the marker the OpenAPI package upgrades into type: string, format: binary).
        generated.Should().Contain("app.MapGet(\"files/{id}\",");
        generated.Should().Contain("global::Elarion.AspNetCore.ElarionHttpResults.ToFileResult(");
        generated.Should().Contain(
            ".WithMetadata(new global::Microsoft.AspNetCore.Http.ProducesResponseTypeMetadata(200, null, new[] { \"application/octet-stream\" }))");
        generated.Should().Contain(".WithMetadata(global::Elarion.AspNetCore.ElarionFileEndpointMetadata.Instance)");
        generated.Should().NotContain("typeof(global::Elarion.Abstractions.ElarionFile)");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_MapsStreamedFileResponseEndpointThroughStreamedTranslation() {
        const string modulesSource =
            """
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Files {
                [AppModule("Files")]
                public static class FilesModule { }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("files/{id}/content")]
                public sealed class StreamFile : IHandler<StreamFile.Query, Result<ElarionStreamedFile>> {
                    public sealed record Query : IQuery { public required System.Guid Id { get; init; } }
                    public ValueTask<Result<ElarionStreamedFile>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<ElarionStreamedFile>>(
                            ElarionStreamedFile.FromStream(new MemoryStream(), "application/pdf"));
                }
            }
            """;

        var generated = RunGenerator(modulesSource, out var compilationWithGenerated);

        // Streamed to the body after the pipeline, and advertised as binary like the in-memory file tier. HEAD reaches the
        // same endpoint, with its checks, and answers the headers alone.
        generated.Should().Contain("app.MapMethods(\"files/{id}/content\", new[] { \"GET\", \"HEAD\" },");
        generated.Should().Contain("global::Elarion.AspNetCore.ElarionHttpResults.ToStreamedFileResult(");
        generated.Should().Contain(
            ".WithMetadata(new global::Microsoft.AspNetCore.Http.ProducesResponseTypeMetadata(200, null, new[] { \"application/octet-stream\" }))");
        generated.Should().Contain(".WithMetadata(global::Elarion.AspNetCore.ElarionFileEndpointMetadata.Instance)");
        generated.Should().NotContain("typeof(global::Elarion.Abstractions.ElarionStreamedFile)");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_MapsCreatedResponseEndpointThroughCreatedTranslation() {
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Clients {
                [AppModule("Clients")]
                public static class ClientsModule { }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("clients")]
                public sealed class CreateClient : IHandler<CreateClient.Command, Result<ElarionCreated<CreateClient.Response>>> {
                    public sealed record Command : ICommand { public required string Name { get; init; } }
                    public sealed record Response(System.Guid Id, string Name);
                    public ValueTask<Result<ElarionCreated<Response>>> HandleAsync(Command request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<ElarionCreated<Response>>>(
                            new ElarionCreated<Response>(new Response(System.Guid.Empty, request.Name)) {
                                Location = "clients/x",
                            });
                }
            }
            """;

        var generated = RunGenerator(modulesSource, out var compilationWithGenerated);

        // A Result<ElarionCreated<T>> endpoint goes through the created translation: the envelope is peeled at
        // compile time, so the advertised response is 201 with the inner type — never the envelope itself.
        generated.Should().Contain("app.MapPost(\"clients\",");
        generated.Should().Contain("global::Elarion.AspNetCore.ElarionHttpResults.ToCreatedResult(");
        generated.Should().Contain(
            ".WithMetadata(new global::Microsoft.AspNetCore.Http.ProducesResponseTypeMetadata(201, typeof(global::Sample.Clients.CreateClient.Response), new[] { \"application/json\" }))");
        generated.Should().NotContain("typeof(global::Elarion.Abstractions.ElarionCreated");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_CallsCustomizeEndpointHookAfterMetadataChain() {
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;
            using Microsoft.AspNetCore.Builder;

            namespace Sample.Exports {
                [AppModule("Exports")]
                public static class ExportsModule { }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("exports/{id}")]
                public sealed class GetExport : IHandler<GetExport.Query, Result<GetExport.Response>> {
                    public sealed record Query : IQuery { public required System.Guid Id { get; init; } }
                    public sealed record Response(string Name);

                    public static void CustomizeEndpoint(IEndpointConventionBuilder endpoint) { }

                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("x"));
                }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("exports")]
                public sealed class ListExports : IHandler<ListExports.Query, Result<ListExports.Response>> {
                    public sealed record Query : IQuery;
                    public sealed record Response(int Count);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(0));
                }
            }
            """;

        var generated = RunGenerator(modulesSource, out var compilationWithGenerated);

        // The hook rides the manifest round-trip (the handler lives in a referenced image) and the registration
        // captures the builder so the handler's conventions are applied after the generated metadata chain.
        // Deterministic emit order (verb, route, name) puts "exports" at index 0 and "exports/{id}" at 1.
        generated.Should().Contain("var __endpoint1 = app.MapGet(\"exports/{id}\",");
        generated.Should().Contain("global::Sample.Exports.GetExport.CustomizeEndpoint(__endpoint1);");
        // The hook-less endpoint stays a plain expression statement — no builder local, no hook call.
        generated.Should().Contain("app.MapGet(\"exports\",");
        generated.Should().NotContain("__endpoint0");
        generated.Should().NotContain("ListExports.CustomizeEndpoint");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_CallsHostDeclaredModuleEndpointsInsideModuleGate() {
        const string hostSource =
            """
            using Elarion.AspNetCore;
            using Microsoft.AspNetCore.Routing;

            [assembly: Elarion.Abstractions.Modules.SwitchableModules("Shipping")]

            namespace Host.Web {
                [ModuleEndpoints("Shipping")]
                internal static class ShippingWebEndpoints {
                    public static void MapEndpoints(IEndpointRouteBuilder endpoints) { }
                    public static IEndpointRouteBuilder ConfigureEndpointGroup(IEndpointRouteBuilder endpoints) => endpoints;
                }
            }
            """;

        var modulesReference = CompileToImage(ModulesSource, "Sample.Modules");
        var generated = RunGenerator(hostSource, [modulesReference], out var compilationWithGenerated);

        // The host-declared hooks run inside the feature module's gate, and the generated [HttpEndpoint] routes
        // map onto the builder the contributor's group hook returns — no hand-written IsModuleEnabled re-check.
        generated.Should().Contain("if (IsModuleEnabled(configuration, \"Shipping\"))");
        generated.Should().Contain(
            "var ShippingEndpoints = global::Host.Web.ShippingWebEndpoints.ConfigureEndpointGroup(__elarionEndpoints);");
        generated.Should().Contain("global::Host.Web.ShippingWebEndpoints.MapEndpoints(ShippingEndpoints);");
        generated.Should().Contain("MapShippingHttp(ShippingEndpoints);");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_ChainsContributorGroupHookOntoModuleGroupHook() {
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;
            using Microsoft.AspNetCore.Routing;

            namespace Sample.Billing {
                [AppModule("Billing")]
                public static class BillingModule {
                    public static IEndpointRouteBuilder ConfigureEndpointGroup(IEndpointRouteBuilder root) => root;
                }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("invoices/{id}")]
                public sealed class GetInvoice : IHandler<GetInvoice.Query, Result<GetInvoice.Response>> {
                    public sealed record Query : IQuery { public required System.Guid Id { get; init; } }
                    public sealed record Response(string Number);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("INV"));
                }
            }
            """;

        const string hostSource =
            """
            using Elarion.AspNetCore;
            using Microsoft.AspNetCore.Routing;


            namespace Host.Web {
                [ModuleEndpoints("Billing")]
                internal static class BillingExtraEndpoints {
                    public static IEndpointRouteBuilder ConfigureEndpointGroup(IEndpointRouteBuilder endpoints) => endpoints;
                }
            }
            """;

        var modulesReference = CompileToImage(modulesSource, "Sample.Modules");
        var generated = RunGenerator(hostSource, [modulesReference], out var compilationWithGenerated);

        // The module's own group hook wraps first; the contributor's chains onto the result.
        generated.Should().Contain(
            "var BillingEndpoints = global::Sample.Billing.BillingModule.ConfigureEndpointGroup(__elarionEndpoints);");
        generated.Should().Contain(
            "BillingEndpoints = global::Host.Web.BillingExtraEndpoints.ConfigureEndpointGroup(BillingEndpoints);");
        generated.Should().Contain("MapBillingHttp(BillingEndpoints);");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_ConsumesModuleEndpointsFromReferencedManifest() {
        // A web companion assembly publishes its [ModuleEndpoints] contributor through the manifest; the host
        // bootstrapper calls it without the companion being part of the host compilation.
        var module = EncodeFields(
            "Manifest", "ManifestOnly", "global::ManifestOnly.ManifestModule", "", "0", "0", "0");
        var hooks = EncodeFields("Manifest", "global::ManifestOnly.ManifestWebEndpoints", "1", "0");

        var librarySource = $$"""
                              [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.Schema", "2")]
                              [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.Module.v3", "{{module}}")]
                              [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.ModuleEndpoints.v1", "{{hooks}}")]

                              namespace ManifestOnly;

                              public static class ManifestModule { }

                              public static class ManifestWebEndpoints {
                                  public static void MapEndpoints(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) { }
                              }
                              """;

        var libraryReference = CompileToImage(librarySource, "Sample.ManifestOnly");
        var generated = RunGenerator(Host("Manifest"), [libraryReference], out var compilationWithGenerated);

        generated.Should().Contain("if (IsModuleEnabled(configuration, \"Manifest\"))");
        generated.Should().Contain("global::ManifestOnly.ManifestWebEndpoints.MapEndpoints(__elarionEndpoints);");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_WarnsAndSkipsModuleEndpointsNamingUnknownModule() {
        const string hostSource =
            """
            using Elarion.AspNetCore;
            using Microsoft.AspNetCore.Routing;


            namespace Host.Web {
                [ModuleEndpoints("Nowhere")]
                internal static class NowhereEndpoints {
                    public static void MapEndpoints(IEndpointRouteBuilder endpoints) { }
                }
            }
            """;

        var result = RunGeneratorRun(hostSource, ModulesSource);

        result.Diagnostics.Should().Contain(d => d.Id == "ELMOD004" && d.Severity == DiagnosticSeverity.Warning);
        var generated = result.GeneratedTrees
            .Single(tree => string.Equals(
                Path.GetFileName(tree.FilePath), "ElarionBootstrapper.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();
        generated.Should().NotContain("NowhereEndpoints");
    }

    [Fact]
    public void Bootstrapper_RoutesModuleEndpointsThroughConfigureEndpointGroupHook() {
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;
            using Microsoft.AspNetCore.Routing;

            namespace Sample.Billing {
                [AppModule("Billing")]
                public static class BillingModule {
                    public static IEndpointRouteBuilder ConfigureEndpointGroup(IEndpointRouteBuilder root) => root;
                }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("invoices/{id}")]
                public sealed class GetInvoice : IHandler<GetInvoice.Query, Result<GetInvoice.Response>> {
                    public sealed record Query : IQuery { public required System.Guid Id { get; init; } }
                    public sealed record Response(string Number);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("INV"));
                }
            }

            namespace Sample.Shipping {
                [AppModule("Shipping")]
                public static class ShippingModule {
                    public static IEndpointRouteBuilder ConfigureEndpointGroup(IEndpointRouteBuilder root) => root;
                }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("shipments")]
                public sealed class CreateShipment : IHandler<CreateShipment.Command, Result<CreateShipment.Response>> {
                    public sealed record Command : ICommand { public required string Address { get; init; } }
                    public sealed record Response(System.Guid Id);
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(System.Guid.Empty));
                }
            }
            """;

        var generated = RunGenerator(
            Host("Shipping"), [CompileToImage(modulesSource, "Sample.Modules")], out var compilationWithGenerated);

        // The always-on module's generated routes are mapped onto the builder its hook returns, not the root.
        generated.Should().Contain(
            "var BillingEndpoints = global::Sample.Billing.BillingModule.ConfigureEndpointGroup(__elarionEndpoints);");
        generated.Should().Contain("MapBillingHttp(BillingEndpoints);");

        // The feature module's hook is invoked inside its feature gate.
        generated.Should().Contain("if (IsModuleEnabled(configuration, \"Shipping\"))");
        generated.Should().Contain(
            "var ShippingEndpoints = global::Sample.Shipping.ShippingModule.ConfigureEndpointGroup(__elarionEndpoints);");
        generated.Should().Contain("MapShippingHttp(ShippingEndpoints);");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_WarnsWhenModulesShareNamespace() {
        const string modulesSource =
            """
            using Elarion.Abstractions.Modules;

            namespace Sample.Inventory {
                [AppModule("Inventory")]
                public static class InventoryModule { }

                [AppModule("Catalog")]
                public static class CatalogModule { }
            }
            """;

        var diagnostics = RunGeneratorDiagnostics(modulesSource);

        diagnostics.Should().Contain(d => d.Id == "ELMOD001" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Bootstrapper_CarriesTheAgentTransportThroughAReferencedAssemblysManifest() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Referenced.Notes {
                [AppModule("Notes")]
                public static class NotesModule { }

                [Operation("notes.explain", Transports = OperationTransports.Agent)]
                public sealed class ExplainNote : IHandler<ExplainNote.Query, Result<ExplainNote.Response>> {
                    public sealed record Query { public required System.Guid Id { get; init; } }
                    public sealed record Response(string Text);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("T"));
                }

                [Operation("notes.purge", Transports = OperationTransports.All & ~OperationTransports.Agent)]
                public sealed class PurgeNotes : IHandler<PurgeNotes.Command, Result<PurgeNotes.Response>> {
                    public sealed record Command { public required System.Guid Id { get; init; } }
                    public sealed record Response(bool Ok);
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(true));
                }
            }
            """;
        var reference = CompileToImage(source, "Referenced.Notes");

        var generated = RunGenerator([reference], out _);
        const string ns = "global::Elarion.Abstractions.OperationTransports";

        generated.Should().Contain($"(\"notes.explain\", {ns}.Agent,");
        generated.Should().Contain($"(\"notes.purge\", {ns}.Rpc | {ns}.Mcp | {ns}.Connection,");
        Entry(Slice(generated, "RpcMcpMethodMetadata[] GetNotesMcpMetadata()"), "notes.explain")
            .Should().Contain($"Transports = {ns}.Agent,");
    }

    [Fact]
    public void Bootstrapper_ComposesThePackagedAgentsModule_OnTheWireOnly() {
        // ADR-0207: referencing Elarion.Agents composes its module; its operations are never an MCP or agent tool.
        var agents = SharedMetadataReferences.FromFile(typeof(Elarion.Agents.AgentSessions).Assembly.Location);

        var generated = RunGenerator([agents], out var compilationWithGenerated);
        const string ns = "global::Elarion.Abstractions.OperationTransports";

        foreach (var operation in new[] {
                     "agents.sessions.create", "agents.sessions.list", "agents.sessions.get", "agents.sessions.delete",
                     "agents.sessions.setAccessMode", "agents.models.list"
                 })
            generated.Should().Contain($"(\"{operation}\", {ns}.Rpc | {ns}.Connection,");
        generated.Should().NotContain("\"agents.approvals.answer\"", "approvals are answered by resuming the run (ADR-0211)");
        generated.Should().NotContain("GetAgentsMcpMetadata()");
        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Spec0082_FR001_Bootstrapper_ComposesThePackagedJobsModule_OnTheWireConnectionsAndMcp() {
        // Spec 0082, FR-001: referencing Elarion.Jobs composes its module; its operations are on the wire, on
        // connections and MCP tools, never agent tools (plan, choice 3).
        var jobs = SharedMetadataReferences.FromFile(typeof(Elarion.Jobs.Operations.JobsModule).Assembly.Location);

        var generated = RunGenerator(Host("Jobs"), [jobs], out var compilationWithGenerated).ReplaceLineEndings("\n");
        const string ns = "global::Elarion.Abstractions.OperationTransports";

        foreach (var operation in new[] {
                     "jobs.list", "jobs.get", "jobs.retry", "jobs.cancel", "jobs.retryMany", "jobs.cancelMany",
                     "jobs.schedules.list", "jobs.schedules.pause", "jobs.schedules.resume", "jobs.schedules.runNow"
                 })
            generated.Should().Contain($"(\"{operation}\", {ns}.Rpc | {ns}.Mcp | {ns}.Connection,");
        generated.Should().Contain("MethodName = \"jobs.retryMany\"", "an MCP tool, described by the handler")
            .And.Contain("Permissions = new string[] { \"jobs.retryMany\" }");
        // FR-004: the host switches the module off as one unit; the job store, a package default, is not gated.
        var compose = Slice(generated, "internal static void Compose(");
        compose.Should().Contain(
            "if (IsModuleEnabled(configuration, \"Jobs\"))\n            global::Elarion.Jobs.Operations.JobsModuleElarionModuleServices.ConfigureDefaultServices(services);");
        compose.Should().Contain("        global::Elarion.Jobs.JobsPackageDefaults.Register(elarion);");
        generated.Should().Contain("if (IsModuleEnabled(configuration, \"Jobs\"))\n            AddJobsHandlers(dispatcher);")
            .And.Contain("if (IsModuleEnabled(configuration, \"Jobs\"))\n            methods.AddRange(GetJobsMcpMetadata());");
        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_ConsumesReferencedAssemblyManifest() {
        var manifestReference = CompileToImage(ManifestOnlySource(), "Sample.ManifestOnly");

        var generated = RunGenerator([manifestReference], out var compilationWithGenerated);

        generated.Should().Contain("MapManifestHttp(__elarionEndpoints);");
        generated.Should().Contain("AddManifestHandlers(dispatcher);");
        generated.Should().Contain("app.MapGet(\"manifest\",");
        generated.Should().Contain(
            "dispatcher.Map<global::ManifestOnly.GetManifest.Query, global::ManifestOnly.GetManifest.Response>(\"manifest.get\", global::Elarion.Abstractions.OperationTransports.All, errors: global::System.Array.Empty<global::Elarion.Abstractions.ErrorContract>(), client: new global::Elarion.Abstractions.Dispatch.OperationClientMetadata { Module = \"Manifest\" });");
        // A manifest entry carries its declared error contract into the registration (ADR-0080).
        generated.Should().Contain(
            "dispatcher.Map<global::ManifestOnly.GetLegacy.Query, global::ManifestOnly.GetLegacy.Response>(\"manifest.legacy\", global::Elarion.Abstractions.OperationTransports.Rpc | global::Elarion.Abstractions.OperationTransports.Mcp, errors: new global::Elarion.Abstractions.ErrorContract[] { new global::Elarion.Abstractions.ErrorContract { Code = \"invoice.exported_change\", Kind = global::Elarion.Abstractions.ErrorKind.DecisionRequired, Decision = new global::Elarion.Abstractions.DecisionContract { Options = new string[] { \"onlyHere\", \"reexport\" }, PerItem = true } }, new global::Elarion.Abstractions.ErrorContract { Code = \"not_found\", Kind = global::Elarion.Abstractions.ErrorKind.NotFound }, new global::Elarion.Abstractions.ErrorContract { Code = \"token.malformed\", Kind = global::Elarion.Abstractions.ErrorKind.Validation, DataType = typeof(global::ManifestOnly.GetLegacy.Response) } }, client: new global::Elarion.Abstractions.Dispatch.OperationClientMetadata { Module = \"Manifest\" });");
        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_RegistersResourceFiltersFromReferencedManifest_Gated() {
        var filterReference = CompileToImage(ResourceFilterLibSource(), "Sample.FilterLib");

        var generated = RunGenerator(Host("FilterLib"), [filterReference], out var compilationWithGenerated);

        // The switchable module's filters are registered through AddElarion, gated by the module flag.
        Slice(generated, "internal static void Compose(")
            .Should().Contain("if (IsModuleEnabled(configuration, \"FilterLib\"))")
            .And.Contain("AddFilterLibResourceFilters(services);");

        // A field-only spec registers its static Specification as a singleton; a shared spec registers scoped. Both
        // only fill a gap (TryAdd), so an authorizer the application registered itself is not replaced.
        var method = Slice(generated, "IServiceCollection AddFilterLibResourceFilters(");
        method.Should().Contain(
            "global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<global::Elarion.Abstractions.Authorization.IQueryAuthorizer<global::FilterLib.Contact>>(services, global::FilterLib.ContactAccess.Specification);");
        method.Should().Contain(
            "global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddScoped<global::Elarion.Abstractions.Authorization.IQueryAuthorizer<global::FilterLib.Order>, global::FilterLib.OrderAccess>(services);");

        // The registrations reference the referenced assembly's real types, so the generated code compiles.
        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_RegistersANonPublicReferencedResourceFilter_ThroughItsRegistrar() {
        var module = EncodeFields(
            "FilterLib", "FilterLib", "global::FilterLib.FilterModule", "", "0", "0", "0");
        var owner = EncodeFields("global::FilterLib.ContactAccess", "global::FilterLib.Contact", "FilterLib", "0",
            "global::FilterLib.ContactAccessElarionRegistration");
        var library = $$"""
            using System;
            using System.Linq.Expressions;
            using Elarion.Abstractions.Authorization;
            using Elarion.Abstractions.Identity;

            [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.Schema", "2")]
            [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.Module.v3", "{{module}}")]
            [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.ResourceFilter.v1", "{{owner}}")]

            namespace FilterLib;

            public static class FilterModule { }

            internal sealed class Contact { public Guid Id { get; set; } }

            internal sealed class ContactAccess : IQueryAuthorizer<Contact> {
                public static ContactAccess Specification { get; } = new();
                public Expression<Func<Contact, bool>>? GetFilter(ICurrentUser user, ResourceOperation operation) => null;
            }

            public static class ContactAccessElarionRegistration {
                public static void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services) { }
            }
            """;
        var filterReference = CompileToImage(library, "Sample.FilterLib");

        var generated = RunGenerator([filterReference], out var compilationWithGenerated);

        Slice(generated, "IServiceCollection AddFilterLibResourceFilters(")
            .Should().Contain("global::FilterLib.ContactAccessElarionRegistration.Register(services);")
            .And.NotContain("global::FilterLib.ContactAccess.Specification");
        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_DiscoversTransportHandlersInHostCompilation() {
        // The single-project layout: Program, [AppModule], and every handler live in one compilation, the
        // application assembly — there is no referenced manifest, so the bootstrapper must
        // discover the transport handlers directly from the current compilation.
        const string hostSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;
            using Elarion.AspNetCore;

            [assembly: Elarion.Abstractions.Modules.SwitchableModules("Shipping")]

            namespace Host.App {
                [AppModule("App")]
                public static class AppModule { }

                [HttpEndpoint("things/{id}")]
                [Operation]
                public sealed class GetThing : IHandler<GetThing.Query, Result<GetThing.Response>> {
                    public sealed record Query : IQuery { public required System.Guid Id { get; init; } }
                    public sealed record Response(string Name);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("thing"));
                }

                [Operation("things.archive", Transports = OperationTransports.Mcp)]
                public sealed class ArchiveThing : IHandler<ArchiveThing.Command, Result<ArchiveThing.Response>> {
                    public sealed record Command { public required System.Guid Id { get; init; } }
                    public sealed record Response(bool Ok);
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(true));
                }
            }

            namespace Host.Shipping {
                [AppModule("Shipping")]
                public static class ShippingModule { }

                [Operation(Transports = OperationTransports.None)]
                [HttpEndpoint("shipments")]
                public sealed class CreateShipment : IHandler<CreateShipment.Command, Result<CreateShipment.Response>> {
                    public sealed record Command : ICommand { public required string Address { get; init; } }
                    public sealed record Response(System.Guid Id);
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(System.Guid.Empty));
                }
            }
            """;

        var generated = RunGenerator(hostSource, [], out var compilationWithGenerated);

        // All three transports are wired from the host compilation alone.
        generated.Should().Contain("MapAppHttp(__elarionEndpoints);");
        generated.Should().Contain("app.MapGet(\"things/{id}\",");
        generated.Should().Contain(
            "dispatcher.Map<global::Host.App.GetThing.Query, global::Host.App.GetThing.Response>(\"app.getThing\", global::Elarion.Abstractions.OperationTransports.All, errors: " + ImplicitErrors + ", client: new global::Elarion.Abstractions.Dispatch.OperationClientMetadata { Module = \"App\", RequiresAuthentication = true, Permissions = new string[] { \"app.getThing\" } });");
        generated.Should().Contain(
            "dispatcher.Map<global::Host.App.ArchiveThing.Command, global::Host.App.ArchiveThing.Response>(\"things.archive\", global::Elarion.Abstractions.OperationTransports.Mcp, errors: " + ImplicitErrors + ", client: new global::Elarion.Abstractions.Dispatch.OperationClientMetadata { Module = \"App\", RequiresAuthentication = true, Permissions = new string[] { \"things.archive\" } });");
        generated.Should().Contain("GetAppMcpMetadata()");

        // Feature-module gating applies to host-compilation handlers exactly like referenced ones.
        generated.Should().Contain("if (IsModuleEnabled(configuration, \"Shipping\"))");
        generated.Should().Contain("MapShippingHttp(__elarionEndpoints);");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_RegistersDeclaredAndInheritedErrors_WithEachOperation() {
        // The cases of a handler's result (ADR-0170) and a decorator's declaration reach the registered contract, so the
        // runtime check admits those codes and the schema export lists them; the generated registration compiles.
        const string hostSource =
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;
            using Elarion.Abstractions.Pipeline;
            using Elarion.AspNetCore;

            namespace Host.App {
                public sealed record ConstraintProblem(string Constraint);

                [DeclaredError("things.not_found", ErrorKind.NotFound, Message = "No such thing.")]
                public sealed partial record ThingNotFound(Guid Id);

                [HandlerDecorator(PipelineSlot.Outer)]
                [ProducesError(ErrorKind.Conflict, typeof(ConstraintProblem))]
                public sealed class ConstraintDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
                    : IHandler<TRequest, TResponse> where TRequest : ICommand {
                    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                        inner.HandleAsync(request, ct);
                }

                [AppModule("App")]
                public static class AppModule { }

                [Operation("things.get")]
                public sealed class GetThing : IHandler<GetThing.Query, Result<GetThing.Response, ThingNotFound>> {
                    public sealed record Query : IQuery { public required Guid Id { get; init; } }
                    public sealed record Response(string Name);
                    public ValueTask<Result<Response, ThingNotFound>> HandleAsync(Query request, CancellationToken ct) =>
                        // Through the union's members: the tests compile with the generators' Roslyn floor, which
                        // predates the union conversions of C# 15.
                        ValueTask.FromResult(request.Id == Guid.Empty
                            ? Result<Response, ThingNotFound>.IUnionMembers.Create(new ThingNotFound(request.Id))
                            : Result<Response, ThingNotFound>.IUnionMembers.Create(new Response("thing")));
                }

                [Operation("things.archive")]
                public sealed class ArchiveThing : IHandler<ArchiveThing.Command, Result<ArchiveThing.Response>> {
                    public sealed record Command : ICommand { public required Guid Id { get; init; } }
                    public sealed record Response(bool Ok);
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(true));
                }
            }
            """;

        var generated = RunGenerator(hostSource, [], out var compilationWithGenerated);

        const string contract = "global::Elarion.Abstractions.ErrorContract";
        const string kind = "global::Elarion.Abstractions.ErrorKind";
        generated.Should().Contain(
            "dispatcher.Map<global::Host.App.GetThing.Query, global::Host.App.GetThing.Response>(\"things.get\", "
            + "global::Elarion.Abstractions.OperationTransports.All, errors: "
            + $"new {contract}[] {{ new {contract} {{ Code = \"forbidden\", Kind = {kind}.Forbidden }}, "
            + $"new {contract} {{ Code = \"things.not_found\", Kind = {kind}.NotFound, DataType = typeof(global::Host.App.ThingNotFound) }}, "
            + $"new {contract} {{ Code = \"unauthorized\", Kind = {kind}.Unauthorized }} }}, client: {Implicit("things.get", "App")});");
        generated.Should().Contain(
            "dispatcher.Map<global::Host.App.ArchiveThing.Command, global::Host.App.ArchiveThing.Response>(\"things.archive\", "
            + "global::Elarion.Abstractions.OperationTransports.All, errors: "
            // The command's transaction stage answers its concurrency failures (ADR-0146).
            + $"new {contract}[] {{ new {contract} {{ Code = \"concurrency.conflict\", Kind = {kind}.Conflict }}, "
            + $"new {contract} {{ Code = \"concurrency.contended\", Kind = {kind}.Conflict }}, "
            + $"new {contract} {{ Code = \"concurrency.locked\", Kind = {kind}.Conflict }}, "
            + $"new {contract} {{ Code = \"conflict\", Kind = {kind}.Conflict, DataType = typeof(global::Host.App.ConstraintProblem) }}, "
            + $"new {contract} {{ Code = \"forbidden\", Kind = {kind}.Forbidden }}, "
            + $"new {contract} {{ Code = \"unauthorized\", Kind = {kind}.Unauthorized }} }}, client: {Implicit("things.archive", "App")});");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_WarnsOnHostCompilationHandlerUnderNoModule() {
        const string hostSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.AspNetCore;


            namespace Host.Orphan {
                [HttpEndpoint("orphans")]
                [Operation("orphans.list")]
                public sealed class ListOrphans : IHandler<ListOrphans.Query, Result<ListOrphans.Response>> {
                    public sealed record Query : IQuery;
                    public sealed record Response(int Count);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(0));
                }
            }
            """;

        var result = RunGeneratorRun(hostSource, ModulesSource);

        // A host-compilation handler outside every module is mapped ungated and warned, mirroring manifests.
        result.Diagnostics.Should().Contain(d => d.Id == "ELHTTP003" && d.Severity == DiagnosticSeverity.Warning);
        result.Diagnostics.Should().Contain(d => d.Id == "ELRPC001" && d.Severity == DiagnosticSeverity.Warning);
        var generated = result.GeneratedTrees
            .Single(tree => string.Equals(
                Path.GetFileName(tree.FilePath), "ElarionBootstrapper.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();
        generated.Should().Contain("app.MapGet(\"orphans\",");
        generated.Should().Contain("\"orphans.list\", global::Elarion.Abstractions.OperationTransports.All");
    }

    [Fact]
    public void Bootstrapper_ContributesTheHostWideDecorators_ToTheHandlersOfReferencedAssemblies() {
        // A host-wide decorator of the host (ADR-0146): the bootstrapper generates the pipeline contributor that the
        // pipelines of the referenced assembly's handlers ask at each slot, registers it, and adds the decorator's
        // declared errors to their operations, which their own manifests could not know.
        const string hostSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Pipeline;
            using Elarion.AspNetCore;

            [assembly: Elarion.Abstractions.Modules.SwitchableModules("Shipping")]

            namespace Host.App {
                public sealed class Trail { }

                [HandlerDecorator(PipelineSlot.Admitted, HostWide = true)]
                [ProducesError("trail.closed", ErrorKind.Conflict)]
                public sealed class TrailDecorator<TIn, TOut>(IHandler<TIn, TOut> inner, Trail trail, HandlerMetadata handler)
                    : IHandler<TIn, TOut> {
                    public static bool AppliesTo(HandlerMetadata handler) => handler.HandlerType.Name != "Skipped";
                    public ValueTask<TOut> HandleAsync(TIn request, CancellationToken ct) => inner.HandleAsync(request, ct);
                }

                [HandlerDecorator(PipelineSlot.Outer, HostWide = true)]
                public sealed class TallyDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
                    : IHandler<TRequest, TResponse> {
                    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                        inner.HandleAsync(request, ct);
                }
            }
            """;

        var modulesReference = CompileToImage(ModulesSource, "Sample.Modules");
        var generated = RunGenerator(hostSource, [modulesReference], out var compilationWithGenerated);

        generated.Should().Contain(
            "global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions"
            + ".TryAddSingleton<global::Elarion.Abstractions.Pipeline.IHandlerPipelineContributor>(services, "
            + "ElarionHandlerPipelineContributor.Instance);");
        // The predicate runs once per handler, when its pipeline first asks; a decorator without one always attaches.
        generated.Should().Contain("var __applies0 = true;");
        generated.Should().Contain(
            "var __applies1 = global::Host.App.TrailDecorator<TRequest, TResponse>.AppliesTo(handler);");
        generated.Should().Contain("case global::Elarion.Abstractions.Pipeline.PipelineSlot.Outer:");
        generated.Should().Contain("case global::Elarion.Abstractions.Pipeline.PipelineSlot.Admitted:");
        generated.Should().NotContain("PipelineSlot.Inner:");
        // The factory uses the decorator's own type parameter names, so its dependencies are written as declared.
        generated.Should().Contain(
            "=> new global::Host.App.TrailDecorator<TIn, TOut>(inner, global::Microsoft.Extensions.DependencyInjection."
            + "ServiceProviderServiceExtensions.GetRequiredService<global::Host.App.Trail>(services), metadata);");
        Slice(generated, "OperationDispatcher AddBillingHandlers(")
            .Should().Contain("Code = \"trail.closed\"");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_WithoutHostWideDecorators_RegistersNoContributor() {
        var generated = RunGenerator(out _);

        generated.Should().NotContain("IHandlerPipelineContributor");
    }

    // A host without a transport package (a worker, a module's test host) references neither Elarion.JsonRpc nor
    // Elarion.AspNetCore: its handlers are still registered, but it serves no MCP, and the types that would describe an
    // MCP tool table are not there to compile against.
    [Fact]
    public void AHostWithoutElarionJsonRpc_GetsNoMcpTable_AndCompiles() {
        var modules = CompileToImage(ModulesSource, "Sample.Modules");
        var references = CreateMetadataReferences()
            .Where(static reference => reference.Display is not { } path
                                       || !Path.GetFileName(path).StartsWith("Elarion.JsonRpc", StringComparison.Ordinal)
                                       && !Path.GetFileName(path).StartsWith("Elarion.AspNetCore", StringComparison.Ordinal))
            .Append(modules)
            .ToArray();
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var host = CSharpCompilation.Create(
            "Host",
            [CSharpSyntaxTree.ParseText("[assembly: Elarion.Abstractions.Modules.SwitchableModules(\"Shipping\")]", parseOptions,
                cancellationToken: TestContext.Current.CancellationToken)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new AppModuleDiscoveryGenerator().AsSourceGenerator(),
                new ModuleServiceRegistrationGenerator().AsSourceGenerator(),
                new ModuleDefaultServicesGenerator().AsSourceGenerator()
            ],
            parseOptions: parseOptions,
            optionsProvider: RootNamespaceOptions.Host);

        driver.RunGeneratorsAndUpdateCompilation(host, out var output, out _, TestContext.Current.CancellationToken);

        var generated = output.SyntaxTrees
            .Single(static tree => Path.GetFileName(tree.FilePath) == "ElarionBootstrapper.g.cs")
            .GetText(TestContext.Current.CancellationToken).ToString();
        generated.Should().Contain("AddBillingHandlers(dispatcher);");
        generated.Should().NotContain("Elarion.JsonRpc");
        output.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_DoesNotMatchAHostHandlerToAReferencedModuleByNamespace() {
        // Two-project layout with an extra handler in the host itself, under the namespace of a module of a referenced
        // assembly. Namespaces never match across assemblies (ADR-0140): the handler belongs to no module, so it is
        // reported and registered ungated rather than joining Billing.
        const string hostSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.AspNetCore;

            [assembly: Elarion.Abstractions.Modules.SwitchableModules("Shipping")]

            namespace Sample.Billing.Extras {
                [Operation("invoices.export")]
                public sealed class ExportInvoices : IHandler<ExportInvoices.Query, Result<ExportInvoices.Response>> {
                    public sealed record Query;
                    public sealed record Response(string Url);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("u"));
                }
            }
            """;

        var modulesReference = CompileToImage(ModulesSource, "Sample.Modules");
        var generated = RunGenerator(hostSource, [modulesReference], out var compilationWithGenerated);

        var handlers = Slice(generated, "OperationDispatcher AddBillingHandlers(");
        handlers.Should().NotContain("\"invoices.export\"");
        handlers.Should().Contain("\"invoices.get\"");
        Slice(generated, "internal static global::Elarion.Abstractions.Dispatch.OperationDispatcher RegisterHandlers(")
            .Should().Contain("Unmatched_");
        RunGeneratorRunWithReferences(hostSource, [modulesReference]).Diagnostics
            .Should().Contain(d => d.Id == "ELRPC001" && d.GetMessage(CultureInfo.InvariantCulture).Contains("invoices.export"));

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_DeduplicatesHandlerPresentInBothCompilationAndManifest() {
        // A manifest entry naming the same operation and types as a host-compilation handler collapses to one
        // registration (the local entry wins, mirroring module deduplication).
        var rpc = EncodeFields(
            "things.get",
            "Host.App",
            "global::Host.App.GetThing.Query",
            "global::Host.App.GetThing.Response",
            null,
            "1",
            "1",
            null,
            string.Empty,
            "0",
            "0",
            "0",
            string.Empty);
        var librarySource = $$"""
                              [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.Schema", "2")]
                              [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.RpcMethod.v2", "{{rpc}}")]

                              namespace ManifestOnly { public static class Placeholder { } }
                              """;

        const string hostSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;
            using Elarion.AspNetCore;


            namespace Host.App {
                [AppModule("App")]
                public static class AppModule { }

                [Operation("things.get")]
                public sealed class GetThing : IHandler<GetThing.Query, Result<GetThing.Response>> {
                    public sealed record Query { public required System.Guid Id { get; init; } }
                    public sealed record Response(string Name);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("thing"));
                }
            }
            """;

        var libraryReference = CompileToImage(librarySource, "Sample.ManifestDuplicate");
        var result = RunGeneratorRunWithReferences(hostSource, [libraryReference]);

        var generated = result.GeneratedTrees
            .Single(tree => string.Equals(
                Path.GetFileName(tree.FilePath), "ElarionBootstrapper.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();

        // One registration, no ELRPC003 duplicate-name warning.
        generated.Split("dispatcher.Map<global::Host.App.GetThing.Query").Length.Should().Be(2);
        result.Diagnostics.Should().NotContain(d => d.Id == "ELRPC003");
    }

    private const string ResourceFilterBuildingBlockHostSource =
        """
        using System;
        using System.Linq.Expressions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Identity;
        using Elarion.Abstractions.Modules;
        using Elarion.AspNetCore;


        namespace Host.Contacts {
            [AppModule("Contacts")]
            public static class ContactsModule { }

            public sealed class Contact {
                public Guid Id { get; set; }
                public Guid OwnerId { get; set; }
            }

            [ResourceFilter<Contact>(OwnerProperty = "OwnerId"REGISTER_OWNER)]
            public sealed class ContactOwnerFilter : IQueryAuthorizer<Contact> {
                public static ContactOwnerFilter Specification { get; } = new();
                private ContactOwnerFilter() { }
                public Expression<Func<Contact, bool>>? GetFilter(ICurrentUser user, ResourceOperation operation) => null;
            }

            [ResourceFilter<Contact>(OwnerProperty = "OwnerId")]
            public sealed class ContactAccess : IQueryAuthorizer<Contact> {
                public static ContactAccess Specification { get; } = new();
                private ContactAccess() { }
                public Expression<Func<Contact, bool>>? GetFilter(ICurrentUser user, ResourceOperation operation) => null;
            }
        }
        """;

    [Fact]
    public void Bootstrapper_DoesNotRegisterAResourceFilterMarkedAsBuildingBlock() {
        var hostSource = ResourceFilterBuildingBlockHostSource.Replace("REGISTER_OWNER", ", Register = false");

        var result = RunGeneratorRunWithReferences(hostSource, []);

        var generated = string.Join("\n", result.GeneratedTrees.Select(tree => tree.ToString()));
        var method = Slice(generated, "IServiceCollection AddContactsResourceFilters(");
        method.Should().Contain("global::Host.Contacts.ContactAccess.Specification")
            .And.NotContain("ContactOwnerFilter");
        result.Diagnostics.Should().NotContain(diagnostic => diagnostic.Id == "ELMOD007");
    }

    [Fact]
    public void Bootstrapper_ReportsTwoRegisteredResourceFiltersForOneEntity() {
        var hostSource = ResourceFilterBuildingBlockHostSource.Replace("REGISTER_OWNER", "");

        var result = RunGeneratorRunWithReferences(hostSource, []);

        var duplicate = result.Diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "ELMOD007").Subject;
        duplicate.Severity.Should().Be(DiagnosticSeverity.Warning);
        duplicate.GetMessage().Should()
            .Contain("Host.Contacts.Contact'")
            .And.Contain("Host.Contacts.ContactAccess, Host.Contacts.ContactOwnerFilter")
            .And.Contain("Register = false");
    }

    private const string SqlResourceFilterModule =
        """
        using System;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;
        using Elarion.Sql;

        [assembly: Elarion.Abstractions.Modules.SwitchableModules("Notes")]

        namespace SqlFilters.Notes {
            [AppModule("Notes")]
            public static class NotesModule { }

            [SqlRecord("notes")]
            ACCESS sealed class Note : ISqlRecord<Note> {
                public static ISqlRowMapper<Note> SqlMapper => throw new NotSupportedException();
                public static SqlStatement Table => throw new NotSupportedException();
                public static SqlStatement Select => throw new NotSupportedException();
                public static System.Collections.Generic.IReadOnlyList<SqlMappedColumn> MappedColumns => [];
                public static string InsertCommandText => "";
                public static string InsertReturningCommandText => null;
                public static void BindInsertParameters(System.Data.Common.DbCommand command, Note row) { }
            }

            [ResourceFilter<Note>(TenantProperty = "TenantId", Register = false)]
            ACCESS sealed class NoteTenant : ISqlResourceFilter<Note> {
                static SqlResourceRule<Note> ISqlResourceFilter<Note>.Rule => new();
            }

            [ResourceFilter<Note>(OwnerProperty = "OwnerId"REGISTER)]
            ACCESS sealed class NoteAccess : ISqlResourceFilter<Note> {
                static SqlResourceRule<Note> ISqlResourceFilter<Note>.Rule => new();
            }

            [ResourceFilter<Note>(OwnerProperty = "OwnerId", Register = SECOND)]
            ACCESS sealed class NoteSecond : ISqlResourceFilter<Note> {
                static SqlResourceRule<Note> ISqlResourceFilter<Note>.Rule => new();
            }
        }
        """;

    private static string SqlFilters(string access, string second = "false") {
        return SqlResourceFilterModule.Replace("ACCESS", access).Replace("REGISTER", "").Replace("SECOND", second);
    }

    private const string RegisterNoteAccess =
        "global::Microsoft.Extensions.DependencyInjection.SqlResourceFilterServiceCollectionExtensions"
        + ".AddElarionSqlResourceFilter<global::SqlFilters.Notes.Note, global::SqlFilters.Notes.NoteAccess>(services);";

    [Fact]
    public void Bootstrapper_RegistersASqlResourceFilterAsAPointCheck_WithItsModule() {
        var generated = RunGenerator(SqlFilters("public"), [], out var compilation);

        Slice(generated, "internal static void Compose(")
            .Should().Contain("if (IsModuleEnabled(configuration, \"Notes\"))")
            .And.Contain("AddNotesResourceFilters(services);");
        Slice(generated, "IServiceCollection AddNotesResourceFilters(")
            .Should().Contain(RegisterNoteAccess)
            .And.NotContain("NoteTenant").And.NotContain("NoteSecond").And.NotContain("IQueryAuthorizer<");
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Theory]
    [InlineData("public", "AddElarionSqlResourceFilter<global::SqlFilters.Notes.Note, global::SqlFilters.Notes.NoteAccess>(services);")]
    [InlineData("internal", "global::SqlFilters.Notes.NoteAccessElarionRegistration.")]
    public void Bootstrapper_RegistersASqlResourceFilterOfAReferencedAssembly(string access, string registration) {
        var generated = RunGenerator("public static class HostMarker { }",
            [CompileToImage(SqlFilters(access), "SqlFilters")], out var compilation);

        Slice(generated, "IServiceCollection AddNotesResourceFilters(").Should().Contain(registration);
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_ReportsTwoRegisteredSqlResourceFiltersForOneRecord() {
        RunGeneratorRunWithReferences(SqlFilters("public", "true"), []).Diagnostics
            .Should().ContainSingle(static diagnostic => diagnostic.Id == "ELMOD007").Which.GetMessage()
            .Should().Contain("SqlFilters.Notes.Note'").And.Contain("NoteAccess").And.Contain("NoteSecond");
        RunGeneratorRunWithReferences(SqlFilters("public"), []).Diagnostics
            .Should().NotContain(static diagnostic => diagnostic.Id == "ELMOD007");
    }

    [Fact]
    public void Bootstrapper_RegistersResourceFiltersFromHostCompilation_Gated() {
        const string hostSource =
            """
            using System;
            using System.Linq.Expressions;
            using Elarion.Abstractions.Authorization;
            using Elarion.Abstractions.Identity;
            using Elarion.Abstractions.Modules;
            using Elarion.AspNetCore;

            [assembly: Elarion.Abstractions.Modules.SwitchableModules("Contacts")]

            namespace Host.Contacts {
                [AppModule("Contacts")]
                public static class ContactsModule { }

                public sealed class Contact {
                    public Guid Id { get; set; }
                    public Guid OwnerId { get; set; }
                }

                [Elarion.Abstractions.Authorization.ResourceFilter<Contact>(OwnerProperty = "OwnerId")]
                public sealed class ContactAccess : IQueryAuthorizer<Contact> {
                    public static ContactAccess Specification { get; } = new();
                    private ContactAccess() { }
                    public Expression<Func<Contact, bool>>? GetFilter(ICurrentUser user, ResourceOperation operation) => null;
                }
            }
            """;

        var generated = RunGenerator(hostSource, [], out var compilationWithGenerated);

        // The host-compilation spec registers through AddElarion, gated by its module flag.
        Slice(generated, "internal static void Compose(")
            .Should().Contain("if (IsModuleEnabled(configuration, \"Contacts\"))")
            .And.Contain("AddContactsResourceFilters(services);");
        Slice(generated, "IServiceCollection AddContactsResourceFilters(")
            .Should().Contain(
                "global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<global::Elarion.Abstractions.Authorization.IQueryAuthorizer<global::Host.Contacts.Contact>>(services, global::Host.Contacts.ContactAccess.Specification);");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_GeneratedCodeCompiles() {
        RunGenerator(out var compilationWithGenerated);

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_EmitsClientCapabilityManifest_FromReferencedModules() {
        // Modules of a referenced assembly must survive the manifest round-trip (encode → image → decode), and
        // every module appears with its IsModuleEnabled state; flags are not part of this manifest (ADR-0079).
        var modulesReference = CompileToImage(
            """
            using Elarion.Abstractions.Modules;

            namespace Sample.ClientModules {
                [AppModule("Billing")]
                public static class BillingModule { }

                [AppModule("Core")]
                public static class CoreModule { }
            }
            """,
            "Sample.ClientModules");

        var generated = RunGenerator([modulesReference], out var compilationWithGenerated);

        var method = Slice(generated, "ClientCapabilityManifest GetClientCapabilityManifest(");
        method.Should().Contain(
                "new global::Elarion.Abstractions.Modules.ClientModuleManifest { Name = \"Billing\", Enabled = IsModuleEnabled(configuration, \"Billing\") }")
            .And.Contain(
                "new global::Elarion.Abstractions.Modules.ClientModuleManifest { Name = \"Core\", Enabled = IsModuleEnabled(configuration, \"Core\") }");

        // The generated code references the real Elarion.Session manifest types, so it compiles.
        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_EmitsModulesOnlyClientCapabilityManifest_ForTheHostsModules() {
        // The method is emitted with a modules-only manifest so
        // AddElarionSession(configuration.GetClientCapabilityManifest()) compiles for every host — the session
        // bootstrap still projects per-user module enablement from it (an empty manifest would drop that).
        var generated = RunGenerator(out var compilationWithGenerated);

        var method = Slice(generated, "ClientCapabilityManifest GetClientCapabilityManifest(");
        method.Should().Contain(
                "new global::Elarion.Abstractions.Modules.ClientModuleManifest { Name = \"Billing\", Enabled = IsModuleEnabled(configuration, \"Billing\") }")
            .And.Contain(
                "new global::Elarion.Abstractions.Modules.ClientModuleManifest { Name = \"Shipping\", Enabled = IsModuleEnabled(configuration, \"Shipping\") }");

        // The generated code references the real Elarion.Session manifest types, so it compiles.
        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_EmitsEmptyClientCapabilityManifest_WhenHostDeclaresNoModules() {
        // The floor case behind the CS0117 report: a host with no [AppModule] at all still gets the method, so
        // AddElarionSession(configuration.GetClientCapabilityManifest()) compiles without falling back to the
        // undocumented ClientCapabilityManifest.Empty.
        var generated = RunGenerator([], out var compilationWithGenerated);

        var method = Slice(generated, "ClientCapabilityManifest GetClientCapabilityManifest(");
        method.Should().Contain("Modules = new global::Elarion.Abstractions.Modules.ClientModuleManifest[]")
            .And.NotContain("new global::Elarion.Abstractions.Modules.ClientModuleManifest {");

        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_IsDeterministic() {
        var first = RunGenerator(out _);
        var second = RunGenerator(out _);

        second.Should().Be(first);
    }

    [Fact]
    public void Bootstrapper_WarnsOnDuplicateOperationName() {
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Dup {
                [AppModule("Dup")]
                public static class DupModule { }

                [Operation("dup.op")]
                public sealed class FirstOp : IHandler<FirstOp.Query, Result<FirstOp.Response>> {
                    public sealed record Query;
                    public sealed record Response(string V);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("a"));
                }

                [Operation("dup.op")]
                public sealed class SecondOp : IHandler<SecondOp.Query, Result<SecondOp.Response>> {
                    public sealed record Query;
                    public sealed record Response(string V);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("b"));
                }
            }
            """;

        var diagnostics = RunGeneratorDiagnostics(modulesSource);

        diagnostics.Should().Contain(d => d.Id == "ELRPC003" && d.Severity == DiagnosticSeverity.Warning);
        diagnostics.Should().NotContain(d => d.Id == "ELMOD019");
    }

    // ADR-0162: an operation name is its URL on the operation wire, so it belongs to one module.
    [Fact]
    public void Bootstrapper_RefusesTwoModulesDeclaringOneOperation() {
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Billing {
                [AppModule("Billing")]
                public static class BillingModule { }

                [Operation("documents.print")]
                public sealed class PrintInvoice : IHandler<PrintInvoice.Command, Result<PrintInvoice.Response>> {
                    public sealed record Command;
                    public sealed record Response(string V);
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("a"));
                }
            }

            namespace Sample.Shipping {
                [AppModule("Shipping")]
                public static class ShippingModule { }

                [Operation("Documents.Print")]
                public sealed class PrintLabel : IHandler<PrintLabel.Command, Result<PrintLabel.Response>> {
                    public sealed record Command;
                    public sealed record Response(string V);
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("b"));
                }
            }
            """;

        var diagnostics = RunGeneratorDiagnostics(modulesSource);

        var collision = diagnostics.Should().ContainSingle(d => d.Id == "ELMOD019").Subject;
        collision.Severity.Should().Be(DiagnosticSeverity.Error);
        collision.GetMessage(CultureInfo.InvariantCulture).Should()
            .Contain("'Billing'").And.Contain("'Shipping'").And.Contain("'Documents.Print'");
        diagnostics.Should().NotContain(d => d.Id == "ELRPC003");
    }

    // Spec 0161, FR-021 and FR-022: the former names reach the bus, the tool metadata and the contract of a route through the
    // manifest of the module's assembly; a repeated one counts once.
    [Fact]
    public void Spec0161_Bootstrapper_RegistersTheFormerNamesOfAnOperation() {
        var generated = RunGenerator(RenamedSource(
            "[Operation(\"invoices.issue\", Aliases = [\"invoices.create\", \"Invoices.Create\", \"billing.createInvoice\"])]",
            "[Operation(\"invoices.export\", Transports = OperationTransports.None, Aliases = [\"invoices.dump\"])] [HttpEndpoint(\"/export\")]"),
            out var compilation);

        const string names = "new string[] { \"invoices.create\", \"billing.createInvoice\" }";
        generated.Should().Contain("aliases: " + names + ");");
        generated.Should().Contain("    Aliases = " + names + ",");
        generated.Should().Contain("Aliases = new string[] { \"invoices.dump\" }");
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Theory]
    [InlineData("invoices.list", "", "is the name of operation 'invoices.list'")]
    [InlineData("Invoices.List", "", "is the name of operation 'invoices.list'")]
    [InlineData("invoices.issue", "", "is its present name")]
    [InlineData("invoices.create", ", Aliases = [\"invoices.create\"]", "is a former name of operation 'invoices.issue' as well")]
    public void Spec0161_FR023_Bootstrapper_RefusesAFormerNameThatIsTaken(string alias, string others, string says) {
        var diagnostics = RunGeneratorDiagnostics(RenamedSource(
            $"[Operation(\"invoices.issue\", Aliases = [\"{alias}\"])]", $"[Operation(\"invoices.list\"{others})]"));

        var taken = diagnostics.Should().ContainSingle(static d => d.Id == "ELRPC035").Subject;
        taken.Severity.Should().Be(DiagnosticSeverity.Error);
        taken.GetMessage(CultureInfo.InvariantCulture).Should().Contain(says).And.Contain($"'{alias}'");
    }

    // Two operations of two modules, so what is refused within a module is refused across them as well.
    private static string RenamedSource(string first, string second) {
        return $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Billing {
                [AppModule("Billing")]
                public static class BillingModule { }

                {{first}}
                public sealed class IssueInvoice : IHandler<IssueInvoice.Command, Result<IssueInvoice.Response>> {
                    public sealed record Command;
                    public sealed record Response(string V);
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("a"));
                }
            }

            namespace Sample.Reports {
                [AppModule("Reports")]
                public static class ReportsModule { }

                {{second}}
                public sealed class ListInvoices : IHandler<ListInvoices.Query, Result<ListInvoices.Response>> {
                    public sealed record Query : IQuery;
                    public sealed record Response(string V);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("b"));
                }
            }
            """;
    }

    // ADR-0162: each operation carries its module to the bus, where the schema export and the OpenAPI tags read it.
    [Fact]
    public void Bootstrapper_RecordsTheModuleOfEachOperation() {
        var generated = RunGenerator(out _);

        generated.Should().Contain(
            "(\"invoices.get\", global::Elarion.Abstractions.OperationTransports.All, errors: " + ImplicitErrors
            + ", client: " + Implicit("invoices.get", "Billing") + ");");
    }

    // ADR-0162: the composition document names each module's operations on the wire, which a deployment's proxy or
    // rate limit addresses; an operation off the wire (MCP or a connection only) has no URL and is not listed.
    [Fact]
    public void Bootstrapper_DescribesEachModulesOperationsOnTheWire() {
        var generated = RunGenerator(out _);

        var describe = generated[generated.IndexOf("ElarionComposition.Describe(", StringComparison.Ordinal)..];
        describe.Should().Contain(
            "Operations = new string[] { \"invoices.annotate\", \"invoices.archive\", \"invoices.get\", \"invoices.void\" },");
        describe.Should().Contain("Operations = new string[] { \"shipments.create\" },");
    }

    private const string ResourceModulesSource =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;

        namespace Sample.Inv {
            [AppModule("Invoices")]
            public static class InvoicesModule { }

            public sealed record R(string V);

            [Operation("invoices.list")]
            public sealed class ListInvoices : IHandler<ListInvoices.Query, Result<R>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<R>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<R>>(new R("a"));
            }

            [Operation("notifications.list"), Reads("invoices.approvals")]
            public sealed class ListNotifications : IHandler<ListNotifications.Query, Result<R>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<R>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<R>>(new R("a"));
            }

            [Operation("invoices.finalise"), Writes("notifications", "invoices.approvals", "notifcations")]
            public sealed class FinaliseInvoice : IHandler<FinaliseInvoice.Command, Result<R>> {
                public sealed record Command : ICommand;
                public ValueTask<Result<R>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<R>>(new R("a"));
            }
        }
        """;

    [Fact]
    public void Bootstrapper_WarnsOnAWrittenResourceNoQueryReads_AcrossAReferencedModule() {
        // The module is compiled to an image, so its declarations reach the host through the Elarion manifest.
        var diagnostics = RunGeneratorDiagnostics(ResourceModulesSource);

        var unread = diagnostics.Where(d => d.Id == "ELRPC014").ToList();
        unread.Should().ContainSingle();
        unread[0].Severity.Should().Be(DiagnosticSeverity.Warning);
        unread[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Should().Contain("invoices.finalise").And.Contain("'notifcations'");
    }

    [Fact]
    public void Bootstrapper_InfersOperationName_FromModuleAndHandlerName() {
        const string modulesSource =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;

            namespace Sample.Catalog {
                [AppModule("Catalog")]
                public static class CatalogModule { }

                [Operation]
                public sealed class CreateProduct : IHandler<CreateProduct.Command, Result<CreateProduct.Response>> {
                    public sealed record Command { public required string Name { get; init; } }
                    public sealed record Response(System.Guid Id);
                    public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response(System.Guid.Empty));
                }

                [Operation(Transports = OperationTransports.Rpc)]
                public sealed class GetProductHandler : IHandler<GetProductHandler.Query, Result<GetProductHandler.Response>> {
                    public sealed record Query { public required System.Guid Id { get; init; } }
                    public sealed record Response(string Name);
                    public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                        ValueTask.FromResult<Result<Response>>(new Response("p"));
                }
            }
            """;

        var generated = RunGenerator(modulesSource, out var compilationWithGenerated);

        // No explicit name -> {module}.{handler-name minus Handler/Command/Query/Request suffix, camelCased}.
        generated.Should().Contain("\"catalog.createProduct\", global::Elarion.Abstractions.OperationTransports.All");
        generated.Should().Contain("\"catalog.getProduct\", global::Elarion.Abstractions.OperationTransports.Rpc");
        compilationWithGenerated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void Bootstrapper_DuplicateModuleNameAcrossAssemblies_ReportsElmod006AndKeepsOneWinner() {
        // Regression: same-named modules from two assemblies both survived deduplication (keyed on
        // name + type FQN), emitting duplicate switch case labels (CS0152) and duplicate per-module methods
        // (CS0111) with no diagnostic. Now the duplicate is reported and one ordinal-first winner is emitted.
        const string duplicateSource =
            """
            using Elarion.Abstractions.Modules;

            namespace Zulu {
                [AppModule("Billing")]
                public static class BillingModule { }
            }
            """;

        var references = new[] {
            CompileToImage(ModulesSource, "Sample.Modules"),
            CompileToImage(duplicateSource, "Zulu.Modules")
        };
        var result = RunGeneratorRunWithReferences(HostSource, references);

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD006" && d.Severity == DiagnosticSeverity.Error);

        var generated = result.GeneratedTrees
            .Single(tree => string.Equals(
                Path.GetFileName(tree.FilePath), "ElarionBootstrapper.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();

        // One winner: the ordinal-first type FQN (Sample.Billing.BillingModule < Zulu.BillingModule) — a single
        // switch arm and no reference to the losing module type.
        System.Text.RegularExpressions.Regex.Matches(generated, "\"Billing\" => ").Count.Should().Be(1);
        generated.Should().NotContain("Zulu.BillingModule");

        // The emitted bootstrapper still compiles (the CS0111/CS0152 regression).
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "Host",
            [
                CSharpSyntaxTree.ParseText(HostSource, parseOptions,
                    cancellationToken: TestContext.Current.CancellationToken),
                // The bootstrapper with the assembly's services the service generator emits beside it.
                .. result.GeneratedTrees.Select(tree => CSharpSyntaxTree.ParseText(
                    tree.GetText(TestContext.Current.CancellationToken), parseOptions,
                    cancellationToken: TestContext.Current.CancellationToken))
            ],
            CreateMetadataReferences().Concat(references).ToArray(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    // Extracts a single emitted method body (from its signature marker to the matching closing brace) so a test can
    // assert which transport surface a handler landed on without being confused by call sites elsewhere in the file.
    private static string Slice(string source, string signatureMarker) {
        var start = source.IndexOf(signatureMarker, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, "the emitted source should contain {0}", signatureMarker);

        var braceStart = source.IndexOf('{', start);
        braceStart.Should().BeGreaterThanOrEqualTo(0);

        var depth = 0;
        for (var i = braceStart; i < source.Length; i++)
            if (source[i] == '{') {
                depth++;
            }
            else if (source[i] == '}') {
                depth--;
                if (depth == 0) return source.Substring(braceStart, i - braceStart + 1);
            }

        return source[braceStart..];
    }

    // The shared modules (Billing and Shipping) composed by a host that names Shipping switchable: Billing is always
    // on, Shipping is gated by Modules:Shipping:Enabled.
    private static string RunGenerator(out Compilation compilationWithGenerated) {
        return RunGenerator(
            Host("Shipping"), [CompileToImage(ModulesSource, "Sample.Modules")], out compilationWithGenerated);
    }

    // The default host, naming the given modules in [assembly: SwitchableModules].
    private static string Host(params string[] switchable) {
        return HostSource + "\n[assembly: Elarion.Abstractions.Modules.SwitchableModules("
               + string.Join(", ", switchable.Select(static name => "\"" + name + "\"")) + ")]\n";
    }

    private static string RunGenerator(string modulesSource, out Compilation compilationWithGenerated) {
        var modulesReference = CompileToImage(modulesSource, "Sample.Modules");
        return RunGenerator([modulesReference], out compilationWithGenerated);
    }

    private static string RunGenerator(IReadOnlyList<MetadataReference> moduleReferences,
        out Compilation compilationWithGenerated) {
        return RunGenerator(HostSource, moduleReferences, out compilationWithGenerated);
    }

    private static string RunGenerator(
        string hostSource,
        IReadOnlyList<MetadataReference> moduleReferences,
        out Compilation compilationWithGenerated) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var hostTree = CSharpSyntaxTree.ParseText(hostSource, parseOptions);
        var references = CreateMetadataReferences().Concat(moduleReferences).ToArray();
        var hostCompilation = CSharpCompilation.Create(
            "Host",
            [hostTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        // The module-services skeleton generator always runs alongside the bootstrapper in a real build; a
        // host-compilation [AppModule] needs its generated ConfigureDefaultServices sibling to compile.
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new AppModuleDiscoveryGenerator().AsSourceGenerator(),
                new ModuleServiceRegistrationGenerator().AsSourceGenerator(),
                new ModuleDefaultServicesGenerator().AsSourceGenerator(),
                // Writes what a declared error of the source says about itself, as in an application.
                new Elarion.Abstractions.Generators.DeclaredErrorGenerator().AsSourceGenerator()
            ],
            parseOptions: parseOptions,
            optionsProvider: RootNamespaceOptions.Host);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            hostCompilation, out compilationWithGenerated, out var diagnostics, TestContext.Current.CancellationToken);

        diagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        return driver.GetRunResult().GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), "ElarionBootstrapper.g.cs",
                StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static string ManifestOnlySource() {
        var module = EncodeFields(
            "Manifest",
            "ManifestOnly",
            "global::ManifestOnly.ManifestModule",
            "",
            "0",
            "0",
            "0");
        // The nested binding-members blob (ADR-0071): GetManifest.Query's one member, `required Guid Id`,
        // bound from the query string as an IParsable value type — eleven fields per member, the last the
        // (here empty) nested validation-attribute blob.
        var httpMembers = EncodeFields(
            "Id", "Id", "Query", "Parsable", "global::System.Guid", "0", "1", "0", "0", null, "");
        var http = EncodeFields(
            "ManifestOnly.GetManifest",
            "ManifestOnly",
            "global::ManifestOnly.GetManifest.Query",
            "global::ManifestOnly.GetManifest.Response",
            "manifest",
            "Get",
            "1",
            "0",
            "0",
            null,
            "0",
            httpMembers);
        var rpc = EncodeFields(
            "manifest.get",
            "ManifestOnly",
            "global::ManifestOnly.GetManifest.Query",
            "global::ManifestOnly.GetManifest.Response",
            null,
            "1",
            "1",
            null,
            string.Empty,
            "0",
            "0",
            // OnConnection and, after client metadata and resources (none), OnAgent: "1" so the entry decodes as All.
            "1",
            // Declared errors (ADR-0080): none.
            string.Empty,
            null,
            null,
            "1");
        // A JSON-RPC + MCP entry (no connection surface) carrying a declared error contract.
        var errorsRpc = EncodeFields(
            "manifest.legacy",
            "ManifestOnly",
            "global::ManifestOnly.GetLegacy.Query",
            "global::ManifestOnly.GetLegacy.Response",
            null,
            "1",
            "1",
            null,
            string.Empty,
            "0",
            "0",
            "0",
            EncodeFields(
                // A declared decision (ADR-0101) carries its answer shape in the kind field.
                "invoice.exported_change", "DecisionRequired;1|onlyHere,reexport", null,
                "not_found", "NotFound", null,
                "token.malformed", "Validation", "global::ManifestOnly.GetLegacy.Response"));

        return $$"""
                 using System.Threading;
                 using System.Threading.Tasks;
                 using Elarion.Abstractions;

                 [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.Schema", "2")]
                 [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.Module.v3", "{{module}}")]
                 [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.HttpEndpoint.v2", "{{http}}")]
                 [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.RpcMethod.v2", "{{rpc}}")]
                 [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.RpcMethod.v2", "{{errorsRpc}}")]

                 namespace ManifestOnly;

                 public static class ManifestModule { }

                 public sealed class GetManifest : IHandler<GetManifest.Query, Result<GetManifest.Response>> {
                     public sealed record Query { public required System.Guid Id { get; init; } }
                     public sealed record Response(string Name);
                     public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                         ValueTask.FromResult<Result<Response>>(new Response("manifest"));
                 }

                 public sealed class GetLegacy : IHandler<GetLegacy.Query, Result<GetLegacy.Response>> {
                     public sealed record Query { public required System.Guid Id { get; init; } }
                     public sealed record Response(string Name);
                     public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                         ValueTask.FromResult<Result<Response>>(new Response("legacy"));
                 }
                 """;
    }

    private static string ResourceFilterLibSource() {
        var module = EncodeFields(
            "FilterLib", "FilterLib", "global::FilterLib.FilterModule", "", "0", "0", "0");
        var owner = EncodeFields(
            "global::FilterLib.ContactAccess", "global::FilterLib.Contact", "FilterLib", "0");
        var shared = EncodeFields(
            "global::FilterLib.OrderAccess", "global::FilterLib.Order", "FilterLib", "1");

        return $$"""
                 using System;
                 using System.Linq.Expressions;
                 using Elarion.Abstractions.Authorization;
                 using Elarion.Abstractions.Identity;
                 using Elarion.Authorization.EntityFrameworkCore;

                 [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.Schema", "2")]
                 [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.Module.v3", "{{module}}")]
                 [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.ResourceFilter.v1", "{{owner}}")]
                 [assembly: System.Reflection.AssemblyMetadata("Elarion.Manifest.ResourceFilter.v1", "{{shared}}")]

                 namespace FilterLib;

                 public static class FilterModule { }

                 public sealed class Contact { public Guid Id { get; set; } }
                 public sealed class Order { public Guid Id { get; set; } }

                 public sealed class ContactAccess : IQueryAuthorizer<Contact> {
                     public static ContactAccess Specification { get; } = new();
                     private ContactAccess() { }
                     public Expression<Func<Contact, bool>>? GetFilter(ICurrentUser user, ResourceOperation operation) => null;
                 }

                 public sealed class OrderAccess : IQueryAuthorizer<Order> {
                     public OrderAccess(IResourceGrantSource grants) { }
                     public Expression<Func<Order, bool>>? GetFilter(ICurrentUser user, ResourceOperation operation) => null;
                 }
                 """;
    }

    private static string EncodeFields(params string?[] fields) {
        var result = new System.Text.StringBuilder();
        foreach (var field in fields) {
            if (field is null) {
                result.Append("-1:");
                continue;
            }

            result.Append(field.Length);
            result.Append(':');
            result.Append(field);
        }

        return result.ToString();
    }

    private static IReadOnlyList<Diagnostic> RunGeneratorDiagnostics(string modulesSource) {
        return RunGeneratorRun(HostSource, modulesSource).Diagnostics;
    }

    private static GeneratorDriverRunResult RunGeneratorRun(string hostSource, string modulesSource) {
        return RunGeneratorRunWithReferences(hostSource, [CompileToImage(modulesSource, "Sample.Modules")]);
    }

    private static GeneratorDriverRunResult RunGeneratorRunWithReferences(
        string hostSource,
        IReadOnlyList<MetadataReference> moduleReferences) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var hostTree = CSharpSyntaxTree.ParseText(hostSource, parseOptions);
        var references = CreateMetadataReferences().Concat(moduleReferences).ToArray();
        var hostCompilation = CSharpCompilation.Create(
            "Host",
            [hostTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new AppModuleDiscoveryGenerator().AsSourceGenerator(), new ModuleServiceRegistrationGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            optionsProvider: RootNamespaceOptions.Host);
        driver = driver.RunGenerators(hostCompilation, TestContext.Current.CancellationToken);

        return driver.GetRunResult();
    }

    private static MetadataReference CompileToImage(string source, string assemblyName) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
        Compilation compilation = CSharpCompilation.Create(
            assemblyName,
            [tree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ElarionManifestGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation, out compilation, out var diagnostics, TestContext.Current.CancellationToken);

        diagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        using var stream = new MemoryStream();
        compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken).Success.Should().BeTrue();
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");

        trustedPlatformAssemblies.Should().NotBeNull();

        // The hosts these tests compose see only the modules they declare (ADR-0207).
        return SharedMetadataReferences.WithoutPackagedModules(trustedPlatformAssemblies!.Split(Path.PathSeparator))
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
