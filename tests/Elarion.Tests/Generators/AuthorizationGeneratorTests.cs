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
        // ADR-0141: every handler is authorized; one that declares nothing requires an authenticated caller holding
        // the permission named like its operation — here inferred, "{module}.{operation}".
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record ReadThingQuery(int Id) : IQuery;
                                  public sealed record ReadThingResponse(string Name);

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
    public void Spec0086_FR006_AnOperationOnNoTransport_IsReachedByItsType_WithItsPermission() {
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
            .And.NotContain("ApplicationOnlyDecorator");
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

                                  [RequireResource(typeof(Thing), Id = nameof(EditThingCommand.Id))]
                                  public sealed class EditThingHandler : IHandler<EditThingCommand, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(EditThingCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }

                                  [RequireAuthenticated]
                                  public sealed class ShowProfileHandler : IHandler<ShowProfileQuery, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(ShowProfileQuery request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              }
                              """;

        var (result, _) = Run(source);

        GetGenerated(result, "Sample_App_EditThingHandler.g.cs")
            .Should().Contain("operationPermission: \"app.editThing\"");
        var profile = GetGenerated(result, "Sample_App_ShowProfileHandler.g.cs");
        profile.Should().Contain("global::Elarion.Pipeline.AuthorizationDecorator<");
        profile.Should().NotContain("operationPermission");
    }

    [Fact]
    public void AllowAnonymousTakesNoRequirement_AndRunsAsAnApplicationCall() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record PublicQuery(int Id) : IQuery;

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
        open.Should().Contain("global::Elarion.Pipeline.ApplicationCallDecorator<");
        AssertCompiles(source, open);
    }

    [Fact]
    public void AHandlerThatCannotRefuseACall_TakesNoRequirement() {
        // A response that is not a Result is dispatched by no transport, so only application code reaches it.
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

        GetGenerated(result, "Sample_App_PlainHandler.g.cs").Should().NotContain("AuthorizationDecorator");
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
    public void ReportsElauth001WhenResponseCannotRepresentFailure() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record PlainQuery(int Id) : IQuery;
                                  public sealed record PlainResponse(string Name);

                                  // Bare (non-Result) response: authorization cannot short-circuit -> ELAUTH001.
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
    public void AnEventConsumerTakesNoRequirement_AndRunsAsAnApplicationCall() {
        // An event consumer acts on behalf of the application (ADR-0141): its delivery scope has no caller, so the
        // implicit requirement would fail every delivery. The handlers it calls in process skip theirs too.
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
        consumer.Should().NotContain("AuthorizationDecorator");
        consumer.Should().Contain("global::Elarion.Pipeline.ApplicationCallDecorator<");
    }

    [Fact]
    public void AnExplicitRequirementStillAttachesToAnEventConsumer() {
        // An EXPLICIT [Require*] on an event consumer is a deliberate app choice and must still attach, even though
        // the implicit requirement does not.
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

        var (result, _) = Run(source);
        GetGenerated(result, "Sample_App_OrderPlacedConsumer.g.cs").Should().Contain("AuthorizationDecorator");
    }

    [Fact]
    public void AnApplicationOnlyHandler_TakesNoPermission_AndIsRefusedOutsideAnApplicationCall() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record WritePageCommand(int Page) : ICommand;

                                  [ApplicationOnly]
                                  public sealed class WritePageHandler : IHandler<WritePageCommand, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(WritePageCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              }
                              """;

        var (result, diagnostics) = Run(source);
        var generated = GetGenerated(result, "Sample_App_WritePageHandler.g.cs");

        diagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
        generated.Should().Contain("global::Elarion.Pipeline.ApplicationOnlyDecorator<global::Sample.App.WritePageCommand, ");
        generated.Should().NotContain("AuthorizationDecorator").And.NotContain("operationPermission")
            .And.NotContain("IOperationGate").And.NotContain("ApplicationCallDecorator");
        AssertCompiles(source, generated);
    }

    [Theory]
    [InlineData("[Operation]", "ELAUTH017", "[Operation] offers it to callers outside the application")]
    [InlineData("[Operation(Transports = OperationTransports.Connection)]", "ELAUTH017", "[Operation] offers it")]
    [InlineData("[HttpEndpoint(\"pages\")]", "ELAUTH017", "[HttpEndpoint] offers it")]
    [InlineData("[RequirePermission(\"pages\", \"write\")]", "ELAUTH018", "it declares [RequirePermission]")]
    [InlineData("[RequireAuthenticated]", "ELAUTH018", "it declares [RequireAuthenticated]")]
    [InlineData("[AllowAnonymous]", "ELAUTH018", "it is [AllowAnonymous]")]
    public void AnApplicationOnlyHandler_OfferedToCallers_OrDeclaringWhoMayCallIt_IsReported(
        string attribute, string id, string reason) {
        var source = Preamble +
                     $$"""

                       namespace Sample.App {
                           [AppModule("App")]
                           public static class AppModule { }

                           public sealed record WritePageCommand(int Page) : ICommand;

                           [ApplicationOnly]
                           {{attribute}}
                           public sealed class WritePageHandler : IHandler<WritePageCommand, Result<int>> {
                               public ValueTask<Result<int>> HandleAsync(WritePageCommand request, CancellationToken ct) =>
                                   ValueTask.FromResult(Result<int>.Success(1));
                           }
                       }
                       """;

        var (_, diagnostics) = Run(source);

        var diagnostic = diagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Which;
        diagnostic.Id.Should().Be(id);
        diagnostic.GetMessage().Should().Contain("is application-only ([ApplicationOnly])").And.Contain(reason);
    }

    [Theory]
    [InlineData(
        "public sealed record Changed(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;",
        "IHandler<Changed> { public ValueTask<Result> HandleAsync(Changed request, CancellationToken ct) => ValueTask.FromResult(Result.Success()); }",
        "it consumes an event")]
    [InlineData(
        "public sealed record PlainQuery(int Id) : IQuery;",
        "IHandler<PlainQuery, int> { public ValueTask<int> HandleAsync(PlainQuery request, CancellationToken ct) => ValueTask.FromResult(1); }",
        "its response 'int' cannot carry the refusal")]
    public void AnApplicationOnlyEventConsumer_OrHandlerThatCannotRefuse_IsReported(
        string request, string handler, string reason) {
        var source = Preamble +
                     $$"""

                       namespace Sample.App {
                           [AppModule("App")]
                           public static class AppModule { }

                           {{request}}

                           [ApplicationOnly]
                           public sealed class SubjectHandler : {{handler}}
                       }
                       """;

        var (_, diagnostics) = Run(source);

        diagnostics.Should().ContainSingle(d => d.Id == "ELAUTH018").Which.GetMessage().Should().Contain(reason);
    }

    [Fact]
    public void AnApplicationOnlyStreamHandler_IsReported() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  using System.Collections.Generic;

                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public sealed record TailQuery(int Id) : IQuery;

                                  [ApplicationOnly]
                                  public sealed class TailHandler : IStreamHandler<TailQuery, int> {
                                      public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(TailQuery request, CancellationToken ct) =>
                                          throw new NotSupportedException();
                                  }
                              }
                              """;

        var ct = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "AuthorizationGeneratorStreams",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: ct)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var diagnostics = CSharpGeneratorDriver.Create(new StreamHandlerRegistrationGenerator())
            .RunGenerators(compilation, ct).GetRunResult().Diagnostics;

        diagnostics.Should().ContainSingle(d => d.Id == "ELAUTH018").Which.GetMessage().Should()
            .Contain("it is a stream handler");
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
