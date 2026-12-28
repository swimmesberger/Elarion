using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

public sealed class ErrorContractGeneratorTests {
    private const string Header =
        """
        using System.Text.Json.Serialization;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Idempotency;

        namespace Sample.Errors;

        public sealed record TokenProblem(string Reason);

        public enum ExportedChange { OnlyHere, Reexport }

        """;

    private static string Handler(string attributes, string response = "public sealed record Response(string Name);") =>
        Header
        + $$"""
            {{attributes}}
            {{(attributes.Contains("Authorization.", StringComparison.Ordinal) ? "" : Anonymous)}}
            [Operation("tokens.redeem")]
            public sealed class Redeem : IHandler<Redeem.Command, Result<Redeem.Response>> {
                public sealed record Command(string Token);
                {{response}}
                public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(AppError.NotFound("x"));
            }
            """;

    [Fact]
    public void DeclaredErrors_ArePublishedInTheManifest_WithKindAndPayload() {
        var generated = Run(Handler(
            """
            [ProducesError("token.malformed", ErrorKind.Validation, typeof(TokenProblem))]
            [ProducesError(ErrorKind.NotFound)]
            """), out var diagnostics);

        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        generated.Should().Contain("token.malformed").And.Contain("global::Sample.Errors.TokenProblem")
            .And.Contain("not_found").And.Contain("NotFound");
    }

    [Fact]
    public void RequiresDecision_IsPublishedAsADecisionRequiredErrorWithItsAnswerShape() {
        var generated = Run(Handler(
            """
            [RequiresDecision("invoice.exported_change", Options = typeof(ExportedChange), DataType = typeof(TokenProblem))]
            [RequiresDecision("tokens.possible_duplicate", PerItem = true)]
            """), out var diagnostics);

        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        ContractOf(generated, "tokens.redeem").Should().Equal(
            "invoice.exported_change:DecisionRequired;0|onlyHere,reexport:global::Sample.Errors.TokenProblem",
            "tokens.possible_duplicate:DecisionRequired;1|confirm:");
    }

    [Fact]
    public void RequiresDecision_WithOptionsThatAreNotAnEnum_IsReported() {
        Run(Handler("""[RequiresDecision("invoice.exported_change", Options = typeof(TokenProblem))]"""),
            out var diagnostics);

        diagnostics.Should().ContainSingle(d => d.Id == "ELERR003");
    }

    [Fact]
    public void IdempotentHandler_ImpliesTheIdempotencyErrors() {
        var generated = Run(Handler("[Idempotent]"), out _);

        generated.Should().Contain("idempotency.key_required")
            .And.Contain("idempotency.in_progress").And.Contain("idempotency.key_reused")
            .And.Contain("idempotency.answer_unreadable");
    }

    [Fact]
    public void ACommandInAUnitOfWork_DeclaresTheConcurrencyErrors_AndAQueryOrANoTransactionCommandDoesNot() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Idempotency;
            using Elarion.Abstractions.Modules;
            using Elarion.Abstractions.Pipeline;

            namespace Sample.Orders;

            [AppModule("Orders")]
            public static class OrdersModule { }

            [Elarion.Abstractions.Authorization.AllowAnonymous]
            [Operation("orders.place")]
            public sealed class Place : IHandler<Place.Command, Result<string>> {
                public sealed record Command(string Id) : ICommand;
                public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<string>>(request.Id);
            }

            [Elarion.Abstractions.Authorization.AllowAnonymous]
            [Operation("orders.get")]
            public sealed class Get : IHandler<Get.Query, Result<string>> {
                public sealed record Query(string Id) : IQuery;
                public ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<string>>(request.Id);
            }

            [NoTransaction]
            [Elarion.Abstractions.Authorization.AllowAnonymous]
            [Operation("orders.notify")]
            public sealed class Notify : IHandler<Notify.Command, Result<string>> {
                public sealed record Command(string Id) : ICommand;
                public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<string>>(request.Id);
            }

            [Idempotent]
            [Elarion.Abstractions.Authorization.AllowAnonymous]
            [Operation("orders.pay")]
            public sealed class Pay : IHandler<Pay.Command, Result<string>> {
                public sealed record Command(string Id) : ICommand;
                public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<string>>(request.Id);
            }
            """;

        var generated = Run(source, out var diagnostics);

        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        string[] concurrency =
            ["concurrency.conflict:Conflict:", "concurrency.contended:Conflict:", "concurrency.locked:Conflict:"];
        ContractOf(generated, "orders.place").Should().Equal(concurrency);
        ContractOf(generated, "orders.pay").Should().Contain(concurrency);
        ContractOf(generated, "orders.get").Should().BeEmpty();
        ContractOf(generated, "orders.notify").Should().BeEmpty();
    }

    [Fact]
    public void PreviewableCommand_ImpliesThePreviewErrors_WithTheOutcomeAsTheChangedPayload() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Previews;

            namespace Sample.Errors;

            [Elarion.Abstractions.Authorization.AllowAnonymous]
            [Operation("imports.commit")]
            public sealed class Import : IHandler<Import.Command, Result<Import.Outcome>> {
                public sealed record Command(bool Preview = false, string? PreviewFingerprint = null) : IPreviewableRequest;

                public sealed record Outcome(int NewRows) : IPreviewOutcome<Outcome> {
                    public string? PreviewFingerprint { get; init; }
                    public Outcome WithPreviewFingerprint(string? fingerprint) => this with { PreviewFingerprint = fingerprint };
                }

                public ValueTask<Result<Outcome>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Outcome>>(new Outcome(1));
            }

            // A previewable request whose response cannot carry a fingerprint gets no decorator (ELPREV001, reported
            // by the handler generator), so no preview errors either; it is a command, so its transaction stage answers.
            [Elarion.Abstractions.Authorization.AllowAnonymous]
            [Operation("imports.plain")]
            public sealed class Plain : IHandler<Plain.Command, Result<string>> {
                public sealed record Command(bool Preview = false, string? PreviewFingerprint = null) : IPreviewableRequest;

                public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<string>>("x");
            }
            """;

        var generated = Run(source, out var diagnostics);

        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        // The preview decorator owns the unit of work of a preview and of a checked commit, so it also answers their
        // concurrency failures (spec 0011, FR-016).
        ContractOf(generated, "imports.commit").Should().Equal(
            "concurrency.conflict:Conflict:", "concurrency.contended:Conflict:", "concurrency.locked:Conflict:",
            "preview.changed:Conflict:global::Sample.Errors.Import.Outcome", "preview.unsupported:Internal:");
        ContractOf(generated, "imports.plain").Should().Equal(
            "concurrency.conflict:Conflict:", "concurrency.contended:Conflict:", "concurrency.locked:Conflict:");
    }

    [Fact]
    public void DeclaredUploadLimits_ImplyTheUploadErrors_WithTheLimitAsTypedPayload() {
        const string source =
            """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;

            namespace Sample.Errors;

            [Elarion.Abstractions.Authorization.AllowAnonymous]
            [Operation("imports.statement")]
            public sealed class ImportStatement : IHandler<ImportStatement.Command, Result<int>> {
                public sealed record Command(
                    [property: UploadLimits(MaxBytes = 1024, ContentTypes = ["text/csv"])] UploadedFile Statement) {
                    [UploadLimits(FileExtensions = [".xlsx"])]
                    public IReadOnlyList<UploadedFile> Workbooks { get; init; } = [];
                }

                public ValueTask<Result<int>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<int>>(1);
            }

            // Only the limit kinds a request declares are implied; its own declaration of a code still wins.
            [Elarion.Abstractions.Authorization.AllowAnonymous]
            [Operation("imports.contacts")]
            [ProducesError(ErrorCodes.UploadNotFound, ErrorKind.Validation, typeof(string))]
            public sealed class ImportContacts : IHandler<ImportContacts.Command, Result<int>> {
                public sealed record Command([property: UploadLimits(FileExtensions = [".vcf"])] UploadedFile File);

                public ValueTask<Result<int>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<int>>(1);
            }

            // An uploaded file without declared limits implies nothing: its handler declares what it passes.
            [Elarion.Abstractions.Authorization.AllowAnonymous]
            [Operation("imports.plain")]
            public sealed class ImportPlain : IHandler<ImportPlain.Command, Result<int>> {
                public sealed record Command(UploadedFile File);

                public ValueTask<Result<int>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<int>>(1);
            }
            """;

        var generated = Run(source, out var diagnostics);

        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        ContractOf(generated, "imports.statement").Should().Equal(
            "upload.content_type:Validation:global::Elarion.Abstractions.UploadContentTypeData",
            "upload.file_extension:Validation:global::Elarion.Abstractions.UploadFileExtensionData",
            "upload.not_found:Validation:",
            "upload.too_large:Validation:global::Elarion.Abstractions.UploadTooLargeData");
        ContractOf(generated, "imports.contacts").Should().Equal(
            "upload.file_extension:Validation:global::Elarion.Abstractions.UploadFileExtensionData",
            "upload.not_found:Validation:string");
        ContractOf(generated, "imports.plain").Should().BeEmpty();
    }

    [Theory]
    [InlineData("[ProducesError(ErrorCodes.UploadTooLarge, ErrorKind.Validation)]", "upload.too_large", "with no payload")]
    [InlineData("[ProducesError(ErrorCodes.UploadContentType, ErrorKind.Validation, typeof(TokenProblem))]",
        "upload.content_type", "with payload 'Sample.Errors.TokenProblem'")]
    [InlineData("[ProducesError(ErrorCodes.UploadNotFound, ErrorKind.Validation, typeof(TokenProblem))]",
        "upload.not_found", "answers it with no payload")]
    public void UploadCode_DeclaredWithAnotherPayloadThanIUploadedFilesSends_IsAWarning(
        string declaration, string code, string detail) {
        Run(Handler(declaration), out var diagnostics);

        var warning = diagnostics.Should().ContainSingle(d => d.Id == "ELERR004").Subject;
        warning.Severity.Should().Be(DiagnosticSeverity.Warning);
        warning.GetMessage().Should().Contain($"'{code}'").And.Contain(detail);
    }

    [Fact]
    public void UploadCode_DeclaredWithItsPayload_IsAccepted() {
        Run(Handler(
            """
            [ProducesError(ErrorCodes.UploadNotFound, ErrorKind.Validation)]
            [ProducesError(ErrorCodes.UploadTooLarge, ErrorKind.Validation, typeof(UploadTooLargeData))]
            [ProducesError(ErrorCodes.UploadFileExtension, ErrorKind.Validation, typeof(UploadFileExtensionData))]
            """), out var diagnostics);

        diagnostics.Should().NotContain(d => d.Id == "ELERR004" || d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void RequirePermission_ImpliesUnauthorizedAndForbidden() {
        var generated = Run(Handler("[Elarion.Abstractions.Authorization.RequirePermission(\"a\", \"read\")]"), out _);

        generated.Should().Contain("unauthorized").And.Contain("forbidden");
    }

    [Fact]
    public void AHandlerThatDeclaresNoRequirement_ImpliesUnauthorizedAndForbidden() {
        // ADR-0141: it requires its operation's own permission, which refuses like a declared requirement.
        var generated = Run(Header + """
            [Operation("tokens.redeem")]
            public sealed class Redeem : IHandler<Redeem.Command, Result<Redeem.Response>> {
                public sealed record Command(string Token);
                public sealed record Response(string Name);
                public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(AppError.NotFound("x"));
            }
            """, out _);

        ContractOf(generated, "tokens.redeem").Should().Equal("forbidden:Forbidden:", "unauthorized:Unauthorized:");
    }

    [Fact]
    public void RequireResourceDeniedAsNotFound_ImpliesNotFound() {
        var hidden = Run(Handler(
            "[Elarion.Abstractions.Authorization.RequireResource(typeof(Redeem), Id = \"Token\", " +
            "DenyAs = Elarion.Abstractions.Authorization.ResourceDenial.NotFound)]"), out _);
        var forbidden = Run(Handler(
            "[Elarion.Abstractions.Authorization.RequireResource(typeof(Redeem), Id = \"Token\")]"), out _);

        ContractOf(hidden, "tokens.redeem").Should().Equal(
            "forbidden:Forbidden:", "not_found:NotFound:", "unauthorized:Unauthorized:");
        ContractOf(forbidden, "tokens.redeem").Should().Equal("forbidden:Forbidden:", "unauthorized:Unauthorized:");
    }

    [Fact]
    public void InvalidErrorCode_IsReported() {
        Run(Handler("[ProducesError(\"Token.Bad\", ErrorKind.Validation)]"), out var diagnostics);

        diagnostics.Should().ContainSingle(d => d.Id == "ELERR001" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ConflictingDeclarationsOfOneCode_AreReported() {
        Run(Handler(
            """
            [ProducesError("seat.taken", ErrorKind.Conflict)]
            [ProducesError("seat.taken", ErrorKind.BusinessRule)]
            """), out var diagnostics);

        diagnostics.Should().ContainSingle(d => d.Id == "ELERR002" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ResponseMember_NonNullableWithIgnoreCondition_IsReported() {
        Run(Handler(
            "",
            """
            public sealed record Response(string Name) {
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
                public int Count { get; init; }
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
                public string Required { get; init; } = "";
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
                public string? Fine { get; init; }
            }
            """), out var diagnostics);

        diagnostics.Where(d => d.Id == "ELRPC004").Select(d => d.GetMessage())
            .Should().HaveCount(2)
            .And.Contain(m => m.Contains("Response.Count"))
            .And.Contain(m => m.Contains("Response.Required"));
    }

    [Fact]
    public void ErrorContractOutput_IsDeterministic_AndCachedAfterAnIrrelevantEdit() {
        var source = Handler(
            """
            [ProducesError("b.two", ErrorKind.Conflict)]
            [ProducesError("a.one", ErrorKind.Conflict)]
            """);
        Run(source, out _).Should().Be(Run(source, out _));

        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ElarionManifestGenerator(), source, "ManifestRpcMethods", "Manifest");
    }

    [Fact]
    public void KindOnlyDeclaration_UsesTheRuntimeDefaultCodeOfEveryKind() {
        foreach (var kind in Enum.GetValues<ErrorKind>()) {
            var generated = Run(Handler($"[ProducesError(ErrorKind.{kind})]"), out _);

            generated.Should().Contain(ErrorCodes.ForKind(kind), kind.ToString());
        }
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("a.b_c", true)]
    [InlineData("v2.x9", true)]
    [InlineData("Ab", false)]
    [InlineData("a..b", false)]
    [InlineData("1a", false)]
    [InlineData("a-b", false)]
    [InlineData("a.", false)]
    public void ErrorCodeFormat_MatchesTheRuntimeRule(string code, bool valid) {
        ErrorCodes.IsValid(code).Should().Be(valid);
        var diagnostics = new List<Diagnostic>();
        Run(Handler($"[ProducesError(\"{code}\", ErrorKind.Conflict)]"), out var found);
        found.Any(d => d.Id == "ELERR001").Should().Be(!valid);
    }

    // A multi-handler source for the scope tests: two modules, two application decorators of the assembly, and a
    // command without a transaction. Each test fills in its own module, decorator and handler declarations. The scoped
    // handlers are anonymous so their contracts hold only what each test declares; an operation that takes its own
    // permission (ADR-0141) also lists unauthorized and forbidden.
    private const string Anonymous = "[Elarion.Abstractions.Authorization.AllowAnonymous]";

    private static string Scoped(
        string ordersModuleAttributes = "",
        string conflictDecoratorAttributes = "",
        string commandDecoratorAttributes = "",
        string handlerAttributes = "") =>
        $$"""
          using System;
          using System.Threading;
          using System.Threading.Tasks;
          using Elarion.Abstractions;
          using Elarion.Abstractions.Modules;
          using Elarion.Abstractions.Pipeline;

          namespace Sample.Scoped {
              public sealed record Conflicted(string Constraint);

              {{conflictDecoratorAttributes}}
              [HandlerDecorator(PipelineSlot.Outer)]
              public sealed class ConflictDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
                  : IHandler<TRequest, TResponse> {
                  public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                      inner.HandleAsync(request, ct);
              }

              {{commandDecoratorAttributes}}
              [HandlerDecorator(PipelineSlot.Outer, Order = 1)]
              public sealed class CommandDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
                  : IHandler<TRequest, TResponse> where TRequest : ICommand {
                  public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                      inner.HandleAsync(request, ct);
              }
          }

          namespace Sample.Scoped.Orders {
              {{ordersModuleAttributes}}
              [AppModule("Orders")]
              public static class OrdersModule { }

              {{handlerAttributes}}
              {{(handlerAttributes.Contains("Require", StringComparison.Ordinal) ? "" : Anonymous)}}
              [Operation("orders.get")]
              public sealed class GetOrder : IHandler<GetOrder.Query, Result<GetOrder.Response>> {
                  public sealed record Query(string Id) : IQuery;
                  public sealed record Response(string Id);
                  public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                      ValueTask.FromResult<Result<Response>>(new Response(request.Id));
              }

              [Elarion.Abstractions.Authorization.AllowAnonymous]
              [Operation("orders.place")]
              public sealed class PlaceOrder : IHandler<PlaceOrder.Command, Result<PlaceOrder.Response>> {
                  public sealed record Command(string Id) : ICommand;
                  public sealed record Response(string Id);
                  public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                      ValueTask.FromResult<Result<Response>>(new Response(request.Id));
              }

              [NoTransaction]
              [Elarion.Abstractions.Authorization.AllowAnonymous]
              [Operation("orders.ping")]
              public sealed class PingOrders : IHandler<PingOrders.Command, Result<PingOrders.Response>> {
                  public sealed record Command : ICommand;
                  public sealed record Response(bool Ok);
                  public ValueTask<Result<Response>> HandleAsync(Command request, CancellationToken ct) =>
                      ValueTask.FromResult<Result<Response>>(new Response(true));
              }
          }

          namespace Sample.Scoped.Billing {
              [AppModule("Billing")]
              public static class BillingModule { }

              [Elarion.Abstractions.Authorization.AllowAnonymous]
              [Operation("billing.get")]
              public sealed class GetBill : IHandler<GetBill.Query, Result<GetBill.Response>> {
                  public sealed record Query(string Id) : IQuery;
                  public sealed record Response(string Id);
                  public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                      ValueTask.FromResult<Result<Response>>(new Response(request.Id));
              }
          }
          """;

    [Fact]
    public void ProducesErrorOnAModule_IsReported_AndDeclaresNothing() {
        // A module used to declare defaults for its operations (ADR-0080); a handler's own errors are now the cases of
        // its result (ADR-0170), so the attribute on a module is an error, not a silent no-op.
        var generated = Run(Scoped(ordersModuleAttributes: "[ProducesError(ErrorKind.Conflict)]"), out var diagnostics);

        diagnostics.Should().ContainSingle(d => d.Id == "ELRPC022")
            .Which.GetMessage().Should().Contain("Sample.Scoped.Orders.OrdersModule");
        ContractOf(generated, "orders.get").Should().BeEmpty();
    }

    [Fact]
    public void DecoratorDeclarations_ApplyToTheOperationsTheDecoratorWraps() {
        var generated = Run(Scoped(
            conflictDecoratorAttributes: "[ProducesError(ErrorKind.Conflict, typeof(Conflicted))]",
            commandDecoratorAttributes: "[ProducesError(\"order.throttled\", ErrorKind.BusinessRule)]"),
            out var diagnostics);

        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        ContractOf(generated, "orders.get").Should().Equal("conflict:Conflict:global::Sample.Scoped.Conflicted");
        // The command-only decorator is excluded from queries by its constraint, but wraps commands; a command's
        // transaction stage adds the concurrency answers (ADR-0146)...
        ContractOf(generated, "orders.place").Should().Equal(
            "concurrency.conflict:Conflict:", "concurrency.contended:Conflict:", "concurrency.locked:Conflict:",
            "conflict:Conflict:global::Sample.Scoped.Conflicted", "order.throttled:BusinessRule:");
        // ...unless it has none. Every decorator of the assembly wraps it all the same: there is no opting out.
        ContractOf(generated, "orders.ping").Should().Equal(
            "conflict:Conflict:global::Sample.Scoped.Conflicted", "order.throttled:BusinessRule:");
        ContractOf(generated, "billing.get").Should().Equal("conflict:Conflict:global::Sample.Scoped.Conflicted");
    }

    [Fact]
    public void TheHandlersOwnDeclaration_RanksAboveADecorators() {
        var generated = Run(Scoped(
            conflictDecoratorAttributes: "[ProducesError(ErrorKind.Conflict, typeof(Conflicted))]",
            handlerAttributes: "[ProducesError(ErrorKind.Conflict)]"), out _);

        ContractOf(generated, "orders.get").Should().Equal("conflict:Conflict:");
        ContractOf(generated, "billing.get").Should().Equal("conflict:Conflict:global::Sample.Scoped.Conflicted");
    }

    [Fact]
    public void ImpliedErrors_RankAboveDecoratorDeclarations() {
        var generated = Run(Scoped(
            conflictDecoratorAttributes: "[ProducesError(ErrorKind.Unauthorized, typeof(Conflicted))]",
            handlerAttributes: "[Elarion.Abstractions.Authorization.RequirePermission(\"orders\", \"read\")]"), out _);

        ContractOf(generated, "orders.get").Should().Equal("forbidden:Forbidden:", "unauthorized:Unauthorized:");
        ContractOf(generated, "billing.get").Should().Equal(
            "unauthorized:Unauthorized:global::Sample.Scoped.Conflicted");
    }

    [Fact]
    public void InvalidOrConflictingDecoratorDeclarations_AreReportedOncePerDecorator() {
        Run(Scoped(
            conflictDecoratorAttributes:
            """
            [ProducesError("order.closed", ErrorKind.Conflict)]
            [ProducesError("order.closed", ErrorKind.BusinessRule)]
            """,
            commandDecoratorAttributes: "[ProducesError(\"also-bad\", ErrorKind.Conflict)]"), out var diagnostics);

        diagnostics.Should().ContainSingle(d => d.Id == "ELERR001")
            .Which.GetMessage().Should().Contain("CommandDecorator").And.Contain("'also-bad'");
        diagnostics.Should().ContainSingle(d => d.Id == "ELERR002")
            .Which.GetMessage().Should().Contain("ConflictDecorator").And.Contain("'order.closed'");
    }

    [Fact]
    public void ScopedContract_IsCachedAfterAnIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ElarionManifestGenerator(),
            Scoped(conflictDecoratorAttributes: "[ProducesError(ErrorKind.Conflict)]"),
            "ManifestRpcMethods", "ManifestRpcErrorScopes", "Manifest");
    }

    [Fact]
    public void ScopedContract_FollowsAnEditToAnotherFile() {
        // The decorator lives outside the handlers' file: the per-handler discovery stays cached while the scope stage
        // re-reads the declarations from the current compilation.
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var ct = TestContext.Current.CancellationToken;
        var handlers = CSharpSyntaxTree.ParseText(Scoped(), parseOptions, cancellationToken: ct);
        var decorator = CSharpSyntaxTree.ParseText(AuditDecorator(""), parseOptions, cancellationToken: ct);
        var compilation = CreateCompilation([handlers, decorator]);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ElarionManifestGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, true));
        driver = driver.RunGenerators(compilation, ct);
        ContractOf(Manifest(driver), "orders.get").Should().BeEmpty();

        var edited = CSharpSyntaxTree.ParseText(
            AuditDecorator("[ProducesError(ErrorKind.NotFound)]"), parseOptions, cancellationToken: ct);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(decorator, edited), ct);

        ContractOf(Manifest(driver), "orders.get").Should().Equal("not_found:NotFound:");
        driver.GetRunResult().Results.Single().TrackedSteps["ManifestRpcMethods"]
            .SelectMany(step => step.Outputs)
            .Should().OnlyContain(output => output.Reason == IncrementalStepRunReason.Cached);
    }

    private static string AuditDecorator(string attributes) =>
        $$"""
          using System.Threading;
          using System.Threading.Tasks;
          using Elarion.Abstractions;
          using Elarion.Abstractions.Pipeline;

          namespace Sample.Scoped;

          {{attributes}}
          [HandlerDecorator(PipelineSlot.Outer, Order = 2)]
          public sealed class AuditDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
              : IHandler<TRequest, TResponse> {
              public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                  inner.HandleAsync(request, ct);
          }
          """;

    // A handler whose result declares its errors as cases (ADR-0170); the cases live next to it.
    private static string UnionHandler(string cases, string errors, string attributes = "") =>
        $$"""
          using System.Threading;
          using System.Threading.Tasks;
          using Elarion.Abstractions;

          namespace Sample.Union;

          {{cases}}

          {{attributes}}
          {{Anonymous}}
          [Operation("seats.book")]
          public sealed class BookSeat : IHandler<BookSeat.Query, Result<BookSeat.Response, {{errors}}>> {
              public sealed record Query(string Seat) : IQuery;
              public sealed record Response(string Seat);
              public ValueTask<Result<Response, {{errors}}>> HandleAsync(Query request, CancellationToken ct) =>
                  ValueTask.FromResult(default(Result<Response, {{errors}}>));
          }
          """;

    private const string SeatCases =
        """
        public sealed record Hold(string Holder);

        [DeclaredError("seats.taken", ErrorKind.Conflict)]
        public sealed partial record SeatTaken(Hold By);

        [DeclaredError("seats.unknown", ErrorKind.NotFound, Message = "No such seat.")]
        public sealed partial record SeatUnknown;
        """;

    [Fact]
    public void TheCasesOfTheResult_AreTheOperationsDeclaredErrors_WithTheCaseAsPayload() {
        var generated = Run(UnionHandler(SeatCases, "SeatTaken, SeatUnknown"), out var diagnostics);

        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        ContractOf(generated, "seats.book").Should().Equal(
            "seats.taken:Conflict:global::Sample.Union.SeatTaken",
            "seats.unknown:NotFound:global::Sample.Union.SeatUnknown");
        // The operation's response is the success type, not the union.
        generated.Should().Contain("global::Sample.Union.BookSeat.Response");
    }

    [Fact]
    public void ACaseAndAForwardedError_ShareTheContract() {
        var generated = Run(UnionHandler(
            SeatCases, "SeatTaken", "[ProducesError(\"seats.sort_unknown\", ErrorKind.Validation)]"), out _);

        ContractOf(generated, "seats.book").Should().Equal(
            "seats.sort_unknown:Validation:", "seats.taken:Conflict:global::Sample.Union.SeatTaken");
    }

    [Fact]
    public void ACaseFromAContractAssembly_IsReadFromMetadata() {
        // The case lives in an assembly without handlers, like a module's contract assembly: the handler's generators
        // never ran there, so its declaration is read from metadata.
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var ct = TestContext.Current.CancellationToken;
        var contract = CSharpCompilation.Create(
            "Sample.Contracts",
            [CSharpSyntaxTree.ParseText(
                """
                using Elarion.Abstractions;
                namespace Sample.Contracts;
                [DeclaredError("seats.taken", ErrorKind.Conflict)]
                public sealed partial record SeatTaken(int Row);
                """, parseOptions, cancellationToken: ct)],
            CreateCompilation([]).References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        contract.Emit(image, cancellationToken: ct).Success.Should().BeTrue();

        var handlers = CreateCompilation([
                CSharpSyntaxTree.ParseText(UnionHandler("using Sample.Contracts;", "SeatTaken"), parseOptions,
                    cancellationToken: ct)
            ])
            .AddReferences(MetadataReference.CreateFromImage(image.ToArray()));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ElarionManifestGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        driver = driver.RunGenerators(handlers, ct);

        ContractOf(Manifest(driver), "seats.book").Should().Equal("seats.taken:Conflict:global::Sample.Contracts.SeatTaken");
    }

    [Fact]
    public void AHandlerWithDeclaredErrors_IsRegisteredAsItsOwnResult_AndBehindOneAdapterForTheTransports() {
        var generated = RunRegistration(UnionHandler(SeatCases, "SeatTaken, SeatUnknown"), out var diagnostics);

        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        const string request = "global::Sample.Union.BookSeat.Query";
        const string value = "global::Sample.Union.BookSeat.Response";
        const string union =
            $"global::Elarion.Abstractions.Result<{value}, global::Sample.Union.SeatTaken, global::Sample.Union.SeatUnknown>";
        // The pipeline is the handler's own result (ADR-0210): every stage is closed over it, and a caller in process
        // resolves it.
        generated.Should()
            .Contain($"typeof(global::Elarion.Abstractions.IHandler<{request}, {union}>),\n            sp => BuildPipeline(sp),")
            .And.Contain($"private static global::Elarion.Abstractions.IHandler<{request}, {union}> BuildPipeline(")
            .And.Contain($"global::Elarion.Abstractions.IHandler<{request}, {union}> handler =");
        // The transports resolve Result<T>: the pipeline behind the one adapter, which needs nothing generated.
        generated.Should().Contain(
            $"sp => new global::Elarion.Pipeline.ErrorUnionHandler<{request}, {value}, {union}>("
            + $"sp.GetRequiredService<global::Elarion.Abstractions.IHandler<{request}, {union}>>()),");
        generated.Should().NotContain("ErrorUnionCaller").And.NotContain("__ToResult").And.NotContain("__FromResult")
            .And.NotContain("No such seat.");
    }

    [Theory]
    [InlineData("public sealed record Plain;", "Plain", "ELRPC017")]
    [InlineData("", "AppError", "ELRPC018")]
    [InlineData("[DeclaredError(\"seats.taken\", ErrorKind.Conflict)] public sealed partial record Taken;", "Taken, Taken", "ELRPC018")]
    [InlineData(
        "[DeclaredError(\"seats.taken\", ErrorKind.Conflict)] public sealed partial record A; "
        + "[DeclaredError(\"seats.taken\", ErrorKind.Conflict)] public sealed partial record B;",
        "A, B", "ELRPC019")]
    public void AnUnusableCase_IsReported(string cases, string errors, string id) {
        RunRegistration(UnionHandler(cases, errors), out var diagnostics);

        diagnostics.Should().Contain(d => d.Id == id && d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("[DeclaredError(\"Seats.Taken\", ErrorKind.Conflict)] public sealed partial record Taken;", "Taken")]
    [InlineData("[DeclaredError(\"seats.ask\", ErrorKind.DecisionRequired)] public sealed partial record Ask;", "Ask")]
    public void ACaseWhoseDeclarationIsInvalid_IsReportedWhereItIsDeclared_AndJoinsNoContract(string cases, string errors) {
        // ELRPC020 is the contracts generator's, at the declaration (DeclaredErrorGeneratorTests); the handler's
        // generators say nothing more and publish no error for the case.
        RunRegistration(UnionHandler(cases, errors), out var diagnostics);
        var manifest = Run(UnionHandler(cases, errors), out _);

        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        ContractOf(manifest, "seats.book").Should().BeEmpty();
    }

    [Fact]
    public void ACodeDeclaredAsACaseAndWithProducesError_IsReported() {
        RunRegistration(UnionHandler(
            SeatCases, "SeatTaken", "[ProducesError(\"seats.taken\", ErrorKind.Conflict)]"), out var diagnostics);

        diagnostics.Should().ContainSingle(d => d.Id == "ELRPC021")
            .Which.GetMessage().Should().Contain("'seats.taken'");
    }

    // One operation's published contract as "code:Kind:payload" entries, decoded from its manifest entry: a
    // length-prefixed field list whose last field is the errors blob of code/kind/payload triples.
    private static string[] ContractOf(string manifest, string operation) {
        const string marker = "\"Elarion.Manifest.RpcMethod.v2\", \"";
        foreach (var line in manifest.Split('\n')) {
            var start = line.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) continue;

            var value = line.Substring(start + marker.Length);
            var fields = Decode(value.Substring(0, value.LastIndexOf("\")]", StringComparison.Ordinal)));
            if (fields[0] != operation) continue;

            // The error contract is field 12; later fields were appended after it (client metadata).
            var errors = Decode(fields[12]!);
            var result = new List<string>();
            for (var i = 0; i < errors.Count; i += 3)
                result.Add($"{errors[i]}:{errors[i + 1]}:{errors[i + 2]}");

            return [.. result];
        }

        throw new InvalidOperationException($"No manifest entry for operation '{operation}'.");
    }

    private static List<string?> Decode(string value) {
        var fields = new List<string?>();
        var position = 0;
        while (position < value.Length) {
            var colon = value.IndexOf(':', position);
            var length = int.Parse(
                value.AsSpan(position, colon - position), System.Globalization.CultureInfo.InvariantCulture);
            position = colon + 1;
            if (length < 0) {
                fields.Add(null);
                continue;
            }

            fields.Add(value.Substring(position, length));
            position += length;
        }

        return fields;
    }

    private static CSharpCompilation CreateCompilation(IEnumerable<SyntaxTree> trees) {
        return CSharpCompilation.Create(
            "ErrorContracts",
            trees,
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator).Select(p => (MetadataReference)SharedMetadataReferences.FromFile(p)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static string Manifest(GeneratorDriver driver) {
        return driver.GetRunResult().GeneratedTrees
            .SingleOrDefault(t => Path.GetFileName(t.FilePath) == "ElarionManifest.g.cs")?.GetText().ToString()
            ?? string.Empty;
    }

    // The handler registration generator's output and diagnostics: it owns a result's cases (ELRPC017-ELRPC021).
    private static string RunRegistration(string source, out IReadOnlyList<Diagnostic> diagnostics) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CreateCompilation([CSharpSyntaxTree.ParseText(source, parseOptions)]);

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new HandlerRegistrationGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        var result = driver.RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult();
        diagnostics = result.Diagnostics;

        return string.Join("\n", result.GeneratedTrees.Select(t => t.GetText().ToString()));
    }

    private static string Run(string source, out IReadOnlyList<Diagnostic> diagnostics) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CreateCompilation([CSharpSyntaxTree.ParseText(source, parseOptions)]);

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ElarionManifestGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        var result = driver.RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult();
        diagnostics = result.Diagnostics;

        return result.GeneratedTrees
            .SingleOrDefault(t => Path.GetFileName(t.FilePath) == "ElarionManifest.g.cs")?.GetText().ToString()
            ?? string.Empty;
    }
}
