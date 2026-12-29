using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

public sealed class AuthorizationGeneratorTests {
    private const string Preamble =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;

        """;

    [Fact]
    public void AttachesAuthorizationDecoratorToGuardedHandler() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record DoThingCommand(int Id) : ICommand;
                                  public sealed record DoThingResponse(string Name);

                                  [Operation]
                                  [RequirePermission("tenants", "write")]
                                  public sealed class GuardedHandler : IHandler<DoThingCommand, Result<DoThingResponse>> {
                                      public ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                                  }
                              }
                              """;

        var (result, _) = Run(source);
        var generated = GetGenerated(result, "Sample_App_GuardedHandler.g.cs");

        generated.Should().Contain("global::Elarion.Pipeline.AuthorizationDecorator<");
        generated.Should().Contain("GetRequiredService<global::Elarion.Abstractions.Authorization.IAuthorizer>()");
        generated.Should().Contain("__handlerMetadata");
        // The request-independent admission gate is registered under the request type, so a transport that cannot
        // bind the payload still answers an unauthorized caller with 401/403 instead of invalid params.
        generated.Should().Contain("KeyedSingleton<global::Elarion.Abstractions.Dispatch.IOperationGate>(typeof(");
        generated.Should().Contain("new global::Elarion.Pipeline.AuthorizationGate(__handlerMetadata)");
        // A declared permission replaces the operation's own (ADR-0141).
        generated.Should().NotContain("operationPermission");
        // Authorization is the outermost functional gate, just inside the observability decorator.
        generated.IndexOf("AuthorizationDecorator", StringComparison.Ordinal)
            .Should().BeLessThan(generated.IndexOf("ObservabilityDecorator", StringComparison.Ordinal));

        AssertCompiles(source, generated);
    }

    [Fact]
    public void RequiresTheOperationsOwnPermission_WhenTheHandlerDeclaresNone() {
        // ADR-0141, ADR-0245: every operation is authorized; one that declares nothing requires an authenticated caller
        // holding the permission named like the operation — here inferred, "{module}.{operation}".
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record ReadThingQuery(int Id) : IQuery;
                                  public sealed record ReadThingResponse(string Name);

                                  [Operation]
                                  public sealed class ReadThingHandler : IHandler<ReadThingQuery, Result<ReadThingResponse>> {
                                      public ValueTask<Result<ReadThingResponse>> HandleAsync(ReadThingQuery request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<ReadThingResponse>.Success(new ReadThingResponse("x")));
                                  }
                              }
                              """;

        var (result, _) = Run(source);
        var generated = GetGenerated(result, "Sample_App_ReadThingHandler.g.cs");

        generated.Should().Contain("global::Elarion.Pipeline.AuthorizationDecorator<");
        generated.Should().Contain("operationPermission: \"app.readThing\"");
        generated.Should().Contain("new global::Elarion.Pipeline.AuthorizationGate(__handlerMetadata, \"app.readThing\")");
        AssertCompiles(source, generated);
    }

    [Fact]
    public void TheOperationsPermissionIsItsExplicitName() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record CreateInvoiceCommand(int Id) : ICommand;

                                  [Operation("invoices.create")]
                                  public sealed class CreateInvoiceHandler : IHandler<CreateInvoiceCommand, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(CreateInvoiceCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              }
                              """;

        var (result, _) = Run(source);

        GetGenerated(result, "Sample_App_CreateInvoiceHandler.g.cs")
            .Should().Contain("operationPermission: \"invoices.create\"");
    }

    [Fact]
    public void Spec0086_FR009_FR010_AnOperationOnNoTransport_IsReachedByItsType_WithItsPermission() {
        // gRPC, a host endpoint and OperationInvoker resolve the handler by its type: the registration and the
        // operation's permission do not depend on Transports.
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record GetQuoteQuery(int Id) : IQuery;

                                  [Operation("quotes.get", Transports = OperationTransports.None)]
                                  public sealed class GetQuoteHandler : IHandler<GetQuoteQuery, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(GetQuoteQuery request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              }
                              """;

        var (result, diagnostics) = Run(source);
        var generated = GetGenerated(result, "Sample_App_GetQuoteHandler.g.cs");

        diagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
        generated.Should().Contain("global::Elarion.Abstractions.IHandler<global::Sample.App.GetQuoteQuery, global::Elarion.Abstractions.Result<int>>")
            .And.Contain("operationPermission: \"quotes.get\"")
            .And.NotContain("ApplicationCall");
        // Spec 0088, FR-007: without a resource rule, the authorization stage is in the way in only.
        generated.IndexOf("if (wayIn)", StringComparison.Ordinal).Should()
            .BePositive().And.BeLessThan(generated.IndexOf("AuthorizationDecorator<", StringComparison.Ordinal));
        generated.Should().NotContain("checksCaller");
        AssertCompiles(source, generated);
    }

    [Fact]
    public void ARequireResourceKeepsTheOperationsPermission_ARequireAuthenticatedReplacesIt() {
        // [RequireResource] says which record, not who: the operation's own permission still applies.
        // [RequireAuthenticated] says who — any signed-in caller — and replaces it.
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record Thing;
                                  public sealed record EditThingCommand(int Id) : ICommand;
                                  public sealed record ShowProfileQuery : IQuery;

                                  [Operation]
                                  [RequireResource(typeof(Thing), Id = nameof(EditThingCommand.Id))]
                                  public sealed class EditThingHandler : IHandler<EditThingCommand, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(EditThingCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }

                                  [Operation]
                                  [RequireAuthenticated]
                                  public sealed class ShowProfileHandler : IHandler<ShowProfileQuery, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(ShowProfileQuery request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              }
                              """;

        var (result, _) = Run(source);

        // Spec 0088, FR-007 and FR-008: with a resource rule, the stage is in both registrations, told which it is in.
        GetGenerated(result, "Sample_App_EditThingHandler.g.cs")
            .Should().Contain("operationPermission: \"app.editThing\"").And.Contain("checksCaller: wayIn");
        var profile = GetGenerated(result, "Sample_App_ShowProfileHandler.g.cs");
        profile.Should().Contain("global::Elarion.Pipeline.AuthorizationDecorator<");
        profile.Should().NotContain("operationPermission");
    }

    [Fact]
    public void AllowAnonymousTakesNoRequirement() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record PublicQuery(int Id) : IQuery;

                                  [Operation]
                                  [AllowAnonymous]
                                  public sealed class PublicHandler : IHandler<PublicQuery, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(PublicQuery request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              }
                              """;

        var (result, _) = Run(source);
        var open = GetGenerated(result, "Sample_App_PublicHandler.g.cs");

        open.Should().NotContain("AuthorizationDecorator");
        open.Should().NotContain("IOperationGate");
        open.Should().NotContain("ApplicationCall");
        AssertCompiles(source, open);
    }

    [Fact]
    public void AHandlerThatCannotRefuseACall_TakesNoRequirement() {
        // A response that is not a Result is dispatched by no transport, so only application code reaches it: it is no
        // operation, and its pipeline has no authorization stage (spec 0088, FR-007).
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record PlainQuery(int Id) : IQuery;

                                  public sealed class PlainHandler : IHandler<PlainQuery, int> {
                                      public ValueTask<int> HandleAsync(PlainQuery request, CancellationToken ct) => ValueTask.FromResult(1);
                                  }
                              }
                              """;

        var (result, diagnostics) = Run(source);

        GetGenerated(result, "Sample_App_PlainHandler.g.cs").Should().NotContain("AuthorizationDecorator")
            .And.NotContain("ApplicationCall").And.NotContain("IOperation<");
        diagnostics.Should().NotContain(d => d.Id == "ELAUTH001");
    }

    [Fact]
    public void ASingletonHandlerTakingTheOperationsPermission_IsReported() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record PingQuery : IQuery;

                                  [Operation, HandlerScope(ServiceScope.Singleton)]
                                  public sealed class PingHandler : IHandler<PingQuery, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(PingQuery request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              }
                              """;

        var (_, diagnostics) = Run(source);

        diagnostics.Should().Contain(d => d.Id == "ELSG013" &&
                                          d.GetMessage().Contains("[AllowAnonymous]", StringComparison.Ordinal));
    }

    [Fact]
    public void Spec0137_FR013_TheRateLimit_IsTheFirstStageOfTheWayIn_AndNotOfTheHandlersPipeline() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record PingCommand : ICommand;

                                  [RateLimit("ping")]
                                  public abstract class LimitedHandler { }

                                  [Operation, Elarion.Abstractions.Auditing.Auditable]
                                  public sealed class PingHandler : LimitedHandler, IHandler<PingCommand, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(PingCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              }
                              """;

        var (result, diagnostics) = Run(source);

        diagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        var generated = GetGenerated(result, "Sample_App_PingHandler.g.cs");
        generated.Should().MatchRegex(
            @"if \(wayIn\)\s+handler = new global::Elarion\.Pipeline\.RateLimitDecorator<[^;]+""ping"", ""app\.ping""\);");
        var limit = generated.IndexOf("new global::Elarion.Pipeline.RateLimitDecorator<", StringComparison.Ordinal);
        limit.Should().BeGreaterThan(generated.IndexOf("new global::Elarion.Pipeline.AuditDecorator<", StringComparison.Ordinal),
            "a refused call leaves no audit record");
        limit.Should().BeLessThan(generated.IndexOf("new global::Elarion.Pipeline.ObservabilityDecorator<", StringComparison.Ordinal));
        GetGenerated(result, "Sample_App_AppModuleElarionModuleServices.HandlerUses.g.cs").Should().Contain("ElarionCapability.RateLimiting")
            .And.Contain("Detail = \"ping\"");
    }

    [Fact]
    public void Spec0137_AnOperationThatCannotRefuse_IsReported() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record PingQuery : IQuery;

                                  [Operation, AllowAnonymous, RateLimit("ping")]
                                  public sealed class PingHandler : IHandler<PingQuery, int> {
                                      public ValueTask<int> HandleAsync(PingQuery request, CancellationToken ct) => new(1);
                                  }
                              }
                              """;

        var (_, diagnostics) = Run(source);

        diagnostics.Should().ContainSingle(d => d.Id == "ELRATE002").Which.GetMessage().Should().Contain("PingHandler");
    }

    [Fact]
    public void Spec0137_ASingletonOperationWithARateLimit_IsReported() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record PingQuery : IQuery;

                                  [Operation, AllowAnonymous, RateLimit("ping"), HandlerScope(ServiceScope.Singleton)]
                                  public sealed class PingHandler : IHandler<PingQuery, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(PingQuery request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              }
                              """;

        var (_, diagnostics) = Run(source);

        diagnostics.Should().Contain(d => d.Id == "ELSG013" && d.GetMessage().Contains("[RateLimit]", StringComparison.Ordinal));
    }

    [Fact]
    public void ReportsElauth001WhenResponseCannotRepresentFailure() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record PlainQuery(int Id) : IQuery;
                                  public sealed record PlainResponse(string Name);

                                  // Bare (non-Result) response: authorization cannot short-circuit -> ELAUTH001.
                                  [Operation]
                                  [RequirePermission("x", "read")]
                                  public sealed class PlainHandler : IHandler<PlainQuery, PlainResponse> {
                                      public ValueTask<PlainResponse> HandleAsync(PlainQuery request, CancellationToken ct) =>
                                          ValueTask.FromResult(new PlainResponse("x"));
                                  }
                              }
                              """;

        var (result, diagnostics) = Run(source);

        diagnostics.Any(d => d.Id == "ELAUTH001" && d.Severity == DiagnosticSeverity.Error).Should().BeTrue();
        GetGenerated(result, "Sample_App_PlainHandler.g.cs").Should().NotContain("AuthorizationDecorator");
    }

    [Fact]
    public void AttachesAuthorizationFromBaseHandlerClass() {
        // [RequirePermission] is Inherited = true, so a requirement declared on a BASE handler must attach the
        // decorator to the derived handler — otherwise the derived handler ships with no enforcement (C5).
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record DoThingCommand(int Id) : ICommand;
                                  public sealed record DoThingResponse(string Name);

                                  [RequirePermission("tenants", "write")]
                                  public abstract class GuardedBase : IHandler<DoThingCommand, Result<DoThingResponse>> {
                                      public abstract ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct);
                                  }

                                  [Operation]
                                  public sealed class DerivedHandler : GuardedBase {
                                      public override ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                                  }
                              }
                              """;

        var (result, _) = Run(source);
        var generated = GetGenerated(result, "Sample_App_DerivedHandler.g.cs");

        generated.Should().Contain("global::Elarion.Pipeline.AuthorizationDecorator<");
        AssertCompiles(source, generated);
    }

    [Fact]
    public void AllowAnonymousOnDerivedOverridesBaseRequirement() {
        // [AllowAnonymous] on the derived handler must win over an inherited base requirement, matching the
        // runtime HandlerMetadata GetCustomAttribute(inherit: true) semantics.
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record DoThingCommand(int Id) : ICommand;
                                  public sealed record DoThingResponse(string Name);

                                  [RequirePermission("tenants", "write")]
                                  public abstract class GuardedBase : IHandler<DoThingCommand, Result<DoThingResponse>> {
                                      public abstract ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct);
                                  }

                                  [Operation]
                                  [AllowAnonymous]
                                  public sealed class OpenDerivedHandler : GuardedBase {
                                      public override ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                                  }
                              }
                              """;

        var (result, _) = Run(source);
        GetGenerated(result, "Sample_App_OpenDerivedHandler.g.cs").Should().NotContain("AuthorizationDecorator");
    }

    [Fact]
    public void Spec0086_FR020_AnEventConsumer_IsNoOperation_AndTakesNoRequirement() {
        // An event consumer acts on behalf of the application (ADR-0141): its delivery resolves its handler, which has no
        // authorization stage, and it has no way in, so no caller reaches it (spec 0088, FR-035).
        const string source =
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Authorization;
            using Elarion.Abstractions.Messaging;
            using Elarion.Abstractions.Modules;


            namespace Sample.App {
                [AppModule("App")]
                public static class AppModule { }

                public sealed record OrderPlaced(int Id) : IIntegrationEvent;

                public sealed class OrderPlacedConsumer : IHandler<OrderPlaced> {
                    public ValueTask<Result> HandleAsync(OrderPlaced request, CancellationToken ct) =>
                        ValueTask.FromResult(Result.Success());
                }
            }
            """;

        var (result, _) = Run(source);
        var consumer = GetGenerated(result, "Sample_App_OrderPlacedConsumer.g.cs");
        consumer.Should().NotContain("AuthorizationDecorator").And.NotContain("ApplicationCall");
    }

    [Fact]
    public void Spec0086_FR029_ARequirementOnAnEventConsumer_IsReported() {
        // A requirement says who may call an operation; an event consumer is no operation, so the delivery, which has no
        // caller, would have refused every event.
        const string source =
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Authorization;
            using Elarion.Abstractions.Messaging;
            using Elarion.Abstractions.Modules;


            namespace Sample.App {
                [AppModule("App")]
                public static class AppModule { }

                public sealed record OrderPlaced(int Id) : IIntegrationEvent;

                [RequirePermission("orders", "process")]
                public sealed class OrderPlacedConsumer : IHandler<OrderPlaced> {
                    public ValueTask<Result> HandleAsync(OrderPlaced request, CancellationToken ct) =>
                        ValueTask.FromResult(Result.Success());
                }
            }
            """;

        var (_, diagnostics) = Run(source);

        diagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Which.Id.Should().Be("ELAUTH019");
    }

    [Fact]
    public void Spec0086_FR001_FR011_Spec0088_FR007_AHandlerWithoutOperation_TakesNoPermission_AndHasNoAuthorizationStage() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record WritePageCommand(int Page) : ICommand;

                                  public sealed class WritePageHandler : IHandler<WritePageCommand, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(WritePageCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              }
                              """;

        var (result, diagnostics) = Run(source);
        var generated = GetGenerated(result, "Sample_App_WritePageHandler.g.cs");

        diagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
        generated.Should().NotContain("AuthorizationDecorator").And.NotContain("operationPermission")
            .And.NotContain("IOperationGate").And.NotContain("ApplicationCall").And.NotContain("IOperation<");
        AssertCompiles(source, generated);
    }

    [Fact]
    public void Spec0086_FR011_FR028_ARequireResourceOnAHandlerWithoutOperation_Builds_WithoutAPermission() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record Thing;
                                  public sealed record EditThingCommand(int Id) : ICommand;

                                  [RequireResource(typeof(Thing), Id = nameof(EditThingCommand.Id))]
                                  public sealed class EditThingHandler : IHandler<EditThingCommand, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(EditThingCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              }
                              """;

        var (result, diagnostics) = Run(source);
        var generated = GetGenerated(result, "Sample_App_EditThingHandler.g.cs");

        diagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        // Spec 0088, FR-008: the resource rule is checked wherever the handler is sent; no caller reaches it.
        generated.Should().Contain("global::Elarion.Pipeline.AuthorizationDecorator<")
            .And.Contain("checksCaller: false")
            .And.NotContain("operationPermission").And.NotContain("ApplicationCall");
        AssertCompiles(source, generated);
    }

    public static TheoryData<string, string> CallerStatements => new() {
        { "[HttpEndpoint(\"pages\")]", "[HttpEndpoint]" },
        { "[McpTool]", "[McpTool]" },
        { "[RequirePermission(\"pages\", \"write\")]", "[RequirePermission]" },
        { "[RequirePermissionFor(nameof(WritePageCommand.Kind), \"write\")]", "[RequirePermissionFor]" },
        { "[RequireRole(\"admin\")]", "[RequireRole]" },
        { "[RequireClaim(\"scope\", \"pages\")]", "[RequireClaim]" },
        { "[RequirePolicy(\"pages\")]", "[RequirePolicy]" },
        { "[RequireAuthenticated]", "[RequireAuthenticated]" },
        { "[AllowAnonymous]", "[AllowAnonymous]" },
        { "[RateLimit(\"pages\")]", "[RateLimit]" }
    };

    [Theory]
    [MemberData(nameof(CallerStatements))]
    public void Spec0086_FR029_AStatementAboutCallers_OnAHandlerWithoutOperation_IsReported(
        string attribute, string name) {
        var diagnostic = CallerStatementDiagnostic($$"""
                                                    {{attribute}}
                                                    public sealed class WritePageHandler : IHandler<WritePageCommand, Result<int>> {
                                                        public ValueTask<Result<int>> HandleAsync(WritePageCommand request, CancellationToken ct) =>
                                                            ValueTask.FromResult(Result<int>.Success(1));
                                                    }
                                                    """);

        diagnostic.GetMessage().Should().Contain("WritePageHandler").And.Contain($"carries {name}")
            .And.Contain("add [Operation]").And.Contain($"remove {name}");
    }

    [Theory]
    [MemberData(nameof(CallerStatements))]
    public void Spec0086_FR029_AStatementAboutCallers_InheritedByAHandlerWithoutOperation_IsReported(
        string attribute, string name) {
        var diagnostic = CallerStatementDiagnostic($$"""
                                                    {{attribute}}
                                                    public abstract class PageHandlerBase : IHandler<WritePageCommand, Result<int>> {
                                                        public abstract ValueTask<Result<int>> HandleAsync(WritePageCommand request, CancellationToken ct);
                                                    }

                                                    public sealed class WritePageHandler : PageHandlerBase {
                                                        public override ValueTask<Result<int>> HandleAsync(WritePageCommand request, CancellationToken ct) =>
                                                            ValueTask.FromResult(Result<int>.Success(1));
                                                    }
                                                    """);

        diagnostic.GetMessage().Should().Contain("WritePageHandler").And.Contain($"carries {name}");
    }

    [Theory]
    [MemberData(nameof(CallerStatements))]
    public void Spec0086_FR029_AStatementAboutCallers_OnAnOperation_IsNotReported(string attribute, string name) {
        var source = CallerStatementSource($$"""
                                            [Operation]
                                            {{attribute}}
                                            public sealed class WritePageHandler : IHandler<WritePageCommand, Result<int>> {
                                                public ValueTask<Result<int>> HandleAsync(WritePageCommand request, CancellationToken ct) =>
                                                    ValueTask.FromResult(Result<int>.Success(1));
                                            }
                                            """);

        var (_, diagnostics) = Run(source);

        diagnostics.Should().NotContain(d => d.Id == "ELAUTH019", name);
    }

    [Fact]
    public void Spec0086_FR014_FR029_AStreamHandlerWithoutOperation_IsGuarded_AndAStatementAboutItsCallersIsReported() {
        const string bare = Preamble +
                            """

                            namespace Sample.App {
                                using System.Collections.Generic;

                                [AppModule("App")]
                                public static class AppModule { }

                                public sealed record TailQuery(int Id) : IQuery;

                                public sealed class TailHandler : IStreamHandler<TailQuery, int> {
                                    public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(TailQuery request, CancellationToken ct) =>
                                        throw new NotSupportedException();
                                }

                                [RequireAuthenticated]
                                public sealed class FollowHandler : IStreamHandler<FollowQuery, int> {
                                    public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(FollowQuery request, CancellationToken ct) =>
                                        throw new NotSupportedException();
                                }

                                public sealed record FollowQuery(int Id) : IQuery;
                            }
                            """;

        var ct = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "AuthorizationGeneratorStreams",
            [CSharpSyntaxTree.ParseText(bare, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: ct)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var run = CSharpGeneratorDriver.Create(new StreamHandlerRegistrationGenerator())
            .RunGenerators(compilation, ct).GetRunResult();

        run.Diagnostics.Should().ContainSingle(d => d.Id == "ELAUTH019").Which.GetMessage().Should()
            .Contain("FollowHandler").And.Contain("[RequireAuthenticated]");
        var tail = GetGenerated(run, "Sample_App_TailHandler.stream.g.cs");
        tail.Should().NotContain("ApplicationCall")
            .And.NotContain("StreamAuthorizationDecorator").And.NotContain("operationPermission");
    }

    [Fact]
    public void Spec0086_FR040_ARequireResource_OnAnOperationThatAdmitsEveryone_IsAnError_AtTheAttribute() {
        var source = AnonymousResourceSource("""
                                             [Operation]
                                             [AllowAnonymous]
                                             [RequireResource(typeof(Thing), Id = nameof(EditThingCommand.Id))]
                                             public sealed class EditThingHandler : IHandler<EditThingCommand, Result<int>> {
                                                 public ValueTask<Result<int>> HandleAsync(EditThingCommand request, CancellationToken ct) =>
                                                     ValueTask.FromResult(Result<int>.Success(1));
                                             }
                                             """);

        var (_, diagnostics) = Run(source);

        var diagnostic = diagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Which;
        diagnostic.Id.Should().Be("ELAUTH020");
        diagnostic.GetMessage().Should().Contain("EditThingHandler").And.Contain("[AllowAnonymous]")
            .And.Contain("[RequireResource]").And.Contain("remove [AllowAnonymous]")
            .And.Contain("check the record in the handler");
        source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
            .Should().StartWith("RequireResource(");
    }

    [Theory]
    [InlineData("[AllowAnonymous]", "[RequireResource(typeof(Thing), Id = nameof(EditThingCommand.Id))]")]
    [InlineData("[RequireResource(typeof(Thing), Id = nameof(EditThingCommand.Id))]", "[AllowAnonymous]")]
    [InlineData("[AllowAnonymous, RequireResource(typeof(Thing), Id = nameof(EditThingCommand.Id))]", "")]
    public void Spec0086_FR040_ARequireResource_AndAnAllowAnonymous_Inherited_AreAnError(string onBase, string onHandler) {
        var (_, diagnostics) = Run(AnonymousResourceSource($$"""
                                                            {{onBase}}
                                                            public abstract class ThingHandlerBase : IHandler<EditThingCommand, Result<int>> {
                                                                public abstract ValueTask<Result<int>> HandleAsync(EditThingCommand request, CancellationToken ct);
                                                            }

                                                            [Operation]
                                                            {{onHandler}}
                                                            public sealed class EditThingHandler : ThingHandlerBase {
                                                                public override ValueTask<Result<int>> HandleAsync(EditThingCommand request, CancellationToken ct) =>
                                                                    ValueTask.FromResult(Result<int>.Success(1));
                                                            }
                                                            """));

        diagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Which.Id.Should().Be("ELAUTH020");
    }

    [Fact]
    public void Spec0086_FR040_ARequireResource_OnAHandlerWithoutOperation_ThatAllowsAnonymous_IsOnlyELAUTH019() {
        var (_, diagnostics) = Run(AnonymousResourceSource("""
                                                           [AllowAnonymous]
                                                           [RequireResource(typeof(Thing), Id = nameof(EditThingCommand.Id))]
                                                           public sealed class EditThingHandler : IHandler<EditThingCommand, Result<int>> {
                                                               public ValueTask<Result<int>> HandleAsync(EditThingCommand request, CancellationToken ct) =>
                                                                   ValueTask.FromResult(Result<int>.Success(1));
                                                           }
                                                           """));

        diagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Which.Id.Should().Be("ELAUTH019");
    }

    [Fact]
    public void Spec0086_FR040_ARequireResource_OnAStreamOperationThatAdmitsEveryone_IsAnError() {
        var source = Preamble +
                     """

                     namespace Sample.App {
                         using System.Collections.Generic;

                         [AppModule("App")]
                         public static class AppModule { }

                         public sealed record Thing;
                         public sealed record TailThingQuery(int Id) : IQuery;

                         [Operation]
                         [AllowAnonymous]
                         [RequireResource(typeof(Thing), Id = nameof(TailThingQuery.Id))]
                         public sealed class TailThingHandler : IStreamHandler<TailThingQuery, int> {
                             public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(TailThingQuery request, CancellationToken ct) =>
                                 throw new NotSupportedException();
                         }
                     }
                     """;

        var ct = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "AuthorizationGeneratorAnonymousStream",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: ct)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var run = CSharpGeneratorDriver.Create(new StreamHandlerRegistrationGenerator())
            .RunGenerators(compilation, ct).GetRunResult();

        var diagnostic = run.Diagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Which;
        diagnostic.Id.Should().Be("ELAUTH020");
        diagnostic.GetMessage().Should().Contain("TailThingHandler").And.Contain("[AllowAnonymous]")
            .And.Contain("[RequireResource]");
    }

    private static string AnonymousResourceSource(string handler) {
        return Preamble +
               $$"""

                 namespace Sample.App {
                     [AppModule("App")]
                     public static class AppModule { }

                     public sealed record Thing;
                     public sealed record EditThingCommand(int Id) : ICommand;

                     {{handler}}
                 }
                 """;
    }

    private static Diagnostic CallerStatementDiagnostic(string handler) {
        var (_, diagnostics) = Run(CallerStatementSource(handler));
        var diagnostic = diagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Which;
        diagnostic.Id.Should().Be("ELAUTH019");
        return diagnostic;
    }

    private static string CallerStatementSource(string handler) {
        return Preamble +
               $$"""

                 namespace Sample.App {
                     [AppModule("App")]
                     public static class AppModule { }

                     public enum PageKind { [PermissionResource("pages")] Draft }

                     public sealed record WritePageCommand(int Page, PageKind Kind) : ICommand;

                     {{handler}}
                 }
                 """;
    }

    [Fact]
    public void IrrelevantEditReusesPipeline() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record DoThingCommand(int Id) : ICommand;
                                  public sealed record DoThingResponse(string Name);

                                  [Operation]
                                  [RequirePermission("tenants", "write")]
                                  public sealed class GuardedHandler : IHandler<DoThingCommand, Result<DoThingResponse>> {
                                      public ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                                  }
                              }
                              """;

        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new HandlerRegistrationGenerator(), source, "Handlers");
    }

    private static (GeneratorDriverRunResult Result, IReadOnlyList<Diagnostic> Diagnostics) Run(string source) {
        var syntaxTree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
        var compilation = CSharpCompilation.Create(
            "AuthorizationGeneratorTests",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new HandlerRegistrationGenerator());
        var result = driver.RunGenerators(compilation).GetRunResult();
        return (result, result.Diagnostics);
    }

    private static string GetGenerated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static void AssertCompiles(string source, string generated) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "AuthorizationGeneratorCompile",
            [CSharpSyntaxTree.ParseText(source, parseOptions), CSharpSyntaxTree.ParseText(generated, parseOptions)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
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
