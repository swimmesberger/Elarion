using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

public sealed class PermissionCatalogGeneratorTests {
    private const string Preamble =
        """
        using System;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;

        """;

    private const string AppSource = Preamble +
                                     """

                                     namespace Sample.App {
                                         [AppModule("App")]
                                         public static partial class AppModule { }

                                         [RequirePermission("clients", Verbs.Read)]
                                         [RequirePermission("clients", Verbs.Write)]
                                         public sealed class CreateClient { }

                                         [RequireRole("admin")]
                                         public sealed class DeleteClient { }
                                     }
                                     """;

    [Fact]
    public void EmitsPerModuleCatalogContributionWithResourceVerbAndComposes() {
        var result = Generate(AppSource);
        var extensions = GetGenerated(result, "AppPermissionCatalogExtensions.g.cs");

        extensions.Should().Contain("public static IServiceCollection AddAppPermissions(");
        extensions.Should().Contain("new global::Elarion.Abstractions.Authorization.PermissionCatalogModule");
        extensions.Should().Contain("Module = \"App\",");
        extensions.Should().Contain(
            "new global::Elarion.Abstractions.Authorization.PermissionCatalogEntry { Permission = \"clients.read\", Resource = \"clients\", Verb = \"read\" },");
        extensions.Should().Contain(
            "new global::Elarion.Abstractions.Authorization.PermissionCatalogEntry { Permission = \"clients.write\", Resource = \"clients\", Verb = \"write\" },");
        extensions.Should().Contain("Roles = new string[] { \"admin\" },");

        // The ConfigureDefaultServices filler wires it into the module aggregation (the new AddPermissions hook).
        result.GeneratedTrees
            .Select(tree => tree.GetText().ToString())
            .Should()
            .Contain(text =>
                text.Contains("static partial void AddPermissions", StringComparison.Ordinal) &&
                text.Contains("AddAppPermissions(services)", StringComparison.Ordinal));
    }

    [Fact]
    public void EmitsElarionPermissionsStaticWithKubernetesAxesAndTypedAccessors() {
        var permissions = GetGenerated(Generate(AppSource), "ElarionPermissions.g.cs");

        permissions.Should().Contain("public static partial class ElarionPermissions");
        permissions.Should().Contain(
            "public static global::System.Collections.Generic.IReadOnlyList<string> All { get; } = new string[] { \"clients.read\", \"clients.write\" };");
        permissions.Should().Contain(
            "public static global::System.Collections.Generic.IReadOnlyList<string> Roles { get; } = new string[] { \"admin\" };");
        permissions.Should().Contain("[\"App\"] = new string[] { \"clients.read\", \"clients.write\" },"); // ByModule
        permissions.Should()
            .Contain("[\"clients\"] = new string[] { \"clients.read\", \"clients.write\" },"); // ByResource
        permissions.Should().Contain("[\"read\"] = new string[] { \"clients.read\" },"); // ByVerb
        permissions.Should().Contain("[\"write\"] = new string[] { \"clients.write\" },");

        // Typed accessors: resource becomes a nested class, verb a const member.
        permissions.Should().Contain("public static class Clients");
        permissions.Should().Contain("public const string Read = \"clients.read\";");
        permissions.Should().Contain("public const string Write = \"clients.write\";");
    }

    [Fact]
    public void StaticAllDeduplicatesAndSortsAcrossHandlers() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static partial class AppModule { }

                                  [RequirePermission("z", "write")]
                                  public sealed class One { }

                                  [RequirePermission("a", "read")]
                                  [RequirePermission("z", "write")]
                                  public sealed class Two { }
                              }
                              """;

        var permissions = GetGenerated(Generate(source), "ElarionPermissions.g.cs");

        permissions.Should().Contain(
            "public static global::System.Collections.Generic.IReadOnlyList<string> All { get; } = new string[] { \"a.read\", \"z.write\" };");
    }

    [Fact]
    public void ReportsElperm001WhenRequirementNotInAnyModule() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static partial class AppModule { }
                              }

                              namespace Sample.Outside {
                                  [Operation]
                                  [RequirePermission("orphan", "read")]
                                  public sealed class OrphanHandler { }
                              }
                              """;

        var diagnostics = RunForDiagnostics(source);

        diagnostics.Any(d => d.Id == "ELPERM001" && d.Severity == DiagnosticSeverity.Warning).Should().BeTrue();
    }

    [Fact]
    public void EmitsTheCatalogWithoutATrigger() {
        const string source =
            """
            using Elarion.Abstractions.Authorization;
            using Elarion.Abstractions.Modules;

            namespace Sample.App {
                [AppModule("App")]
                public static partial class AppModule { }

                [RequirePermission("clients", Verbs.Read)]
                public sealed class CreateClient { }
            }
            """;

        var trees = RunForTrees(source);

        // Generation is on wherever the generator runs (ADR-0152).
        trees.Should().Contain(tree => tree.FilePath.EndsWith("ElarionPermissions.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void ARequirementOnARecordJoinsTheCatalog() {
        // A record is a class: the attribute used to be dropped silently because only ClassDeclarationSyntax matched.
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static partial class AppModule { }

                                  [RequirePermission("absences", Verbs.Manage)]
                                  public sealed record AbsenceAccess(string UserId);

                                  [RequireRole("auditor")]
                                  public record AuditAccess;
                              }
                              """;

        var result = Generate(source);

        GetGenerated(result, "ElarionPermissions.g.cs").Should().Contain(
            "public static global::System.Collections.Generic.IReadOnlyList<string> All { get; } = new string[] { \"absences.manage\" };")
            .And.Contain("Roles { get; } = new string[] { \"auditor\" };");
        GetGenerated(result, "AppPermissionCatalogExtensions.g.cs").Should().Contain("Permission = \"absences.manage\"");
    }

    [Fact]
    public void DeclarePermissionAddsAPermissionThatNoHandlerRequires() {
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static partial class AppModule { }

                                  [RequirePermission("comments", Verbs.Write)]
                                  public sealed class DeleteComment { }

                                  [DeclarePermission("comments", Verbs.Manage)]
                                  public sealed record CommentAccess;

                                  [DeclarePermission("comments", Verbs.Write)]
                                  [DeclarePermission("exports", "run")]
                                  public sealed class ExportRules { }
                              }
                              """;

        var result = Generate(source);
        var permissions = GetGenerated(result, "ElarionPermissions.g.cs");

        permissions.Should().Contain(
            "public static global::System.Collections.Generic.IReadOnlyList<string> All { get; } = new string[] { \"comments.manage\", \"comments.write\", \"exports.run\" };");
        permissions.Should().Contain("public const string Manage = \"comments.manage\";");
        GetGenerated(result, "AppPermissionCatalogExtensions.g.cs").Should()
            .Contain("Permission = \"comments.manage\"").And.Contain("Permission = \"exports.run\"");
        RunForDiagnostics(source).Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
    }

    private const string OperationSource = Preamble +
                                           """

                                           namespace Sample.App {
                                               using System.Threading;
                                               using System.Threading.Tasks;

                                               [AppModule("Invoicing")]
                                               public static partial class InvoicingModule { }

                                               public sealed record ListInvoicesQuery : IQuery;
                                               public sealed record CreateInvoiceCommand : ICommand;
                                               public sealed record PingQuery : IQuery;
                                               public sealed record ArchiveCommand : ICommand;

                                               [Operation]
                                               public sealed class ListInvoices : IHandler<ListInvoicesQuery, Result<int>> {
                                                   public ValueTask<Result<int>> HandleAsync(ListInvoicesQuery request, CancellationToken ct) => default;
                                               }

                                               [DeclaredError("invoices.credit_refused", ErrorKind.BusinessRule)]
                                               public sealed partial record CreditRefused;

                                               // A result with declared errors (ADR-0170) can refuse a call like Result<T>.
                                               [Operation("invoices.create")]
                                               public sealed class CreateInvoice : IHandler<CreateInvoiceCommand, Result<int, CreditRefused>> {
                                                   public ValueTask<Result<int, CreditRefused>> HandleAsync(CreateInvoiceCommand request, CancellationToken ct) => default;
                                               }

                                               [Operation]
                                               [AllowAnonymous]
                                               public sealed class Ping : IHandler<PingQuery, Result<int>> {
                                                   public ValueTask<Result<int>> HandleAsync(PingQuery request, CancellationToken ct) => default;
                                               }

                                               [Operation]
                                               [RequirePermission("archive", "run")]
                                               public sealed class Archive : IHandler<ArchiveCommand, Result<int>> {
                                                   public ValueTask<Result<int>> HandleAsync(ArchiveCommand request, CancellationToken ct) => default;
                                               }

                                               // No operations: no caller outside the application runs them, so they
                                               // have no permission and are in no catalog (ADR-0245).
                                               public sealed record WritePageCommand : ICommand;
                                               public sealed record SendMailCommand : ICommand;
                                               public sealed record TailPagesQuery : IQuery;

                                               public sealed class WritePage : IHandler<WritePageCommand, Result<int>> {
                                                   public ValueTask<Result<int>> HandleAsync(WritePageCommand request, CancellationToken ct) => default;
                                               }

                                               public sealed class TailPages : IStreamHandler<TailPagesQuery, int> {
                                                   public ValueTask<Result<System.Collections.Generic.IAsyncEnumerable<int>>> HandleAsync(
                                                       TailPagesQuery request, CancellationToken ct) => default;
                                               }

                                               [Elarion.Abstractions.Jobs.Job("invoicing.sendMail")]
                                               public sealed class SendMail : IHandler<SendMailCommand, Result<int>> {
                                                   public ValueTask<Result<int>> HandleAsync(SendMailCommand request, CancellationToken ct) => default;
                                               }
                                           }
                                           """;

    [Fact]
    public void TheOperationsOwnPermissionsJoinTheCatalog() {
        // ADR-0141: an operation that declares no requirement requires the permission named like it, so the catalog
        // lists it; an anonymous one requires none.
        var result = Generate(OperationSource);
        var permissions = GetGenerated(result, "ElarionPermissions.g.cs");

        permissions.Should().Contain(
            "public static global::System.Collections.Generic.IReadOnlyList<string> All { get; } = new string[] { \"archive.run\", \"invoices.create\", \"invoicing.listInvoices\" };");
        permissions.Should().Contain("public const string Create = \"invoices.create\";");
        permissions.Should().Contain("public const string ListInvoices = \"invoicing.listInvoices\";");
        permissions.Should().NotContain("ping");
        RunForDiagnostics(OperationSource).Should().NotContain(d => d.Id == "ELPERM001");
    }

    [Fact]
    public void Spec0086_FR011_AHandlerWithoutOperation_HasNoPermission_InTheCatalog() {
        // A handler without [Operation], a stream handler without one and a [Job]'s handler run only when the application
        // sends them, so no caller is ever checked against a permission of theirs, and an administrator is shown none.
        var result = Generate(OperationSource);

        GetGenerated(result, "ElarionPermissions.g.cs").Should().NotContain("writePage").And.NotContain("sendMail")
            .And.NotContain("tailPages");
        GetGenerated(result, "InvoicingPermissionCatalogExtensions.g.cs").Should().NotContain("writePage")
            .And.NotContain("sendMail").And.NotContain("tailPages");
    }

    [Fact]
    public void Spec0086_FR010_FR012_AnOperationCarriedByNoTransportThatRoutesByName_KeepsItsPermission() {
        // FR-006, FR-008: Transports chooses how an operation is carried, never whether it is one. An operation on no
        // named transport, one that answers a streamed file and a stream operation keep their permissions.
        const string source = Preamble +
                              """

                              namespace Sample.App {
                                  using System.Collections.Generic;
                                  using System.Threading;
                                  using System.Threading.Tasks;

                                  [AppModule("Quotes")]
                                  public static partial class QuotesModule { }

                                  public sealed record GetQuoteQuery : IQuery;
                                  public sealed record ExportQuotesQuery : IQuery;
                                  public sealed record TailQuotesQuery : IQuery;

                                  [Operation("quotes.get", Transports = OperationTransports.None)]
                                  public sealed class GetQuote : IHandler<GetQuoteQuery, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(GetQuoteQuery request, CancellationToken ct) => default;
                                  }

                                  [Operation("quotes.export"), HttpEndpoint("quotes/export")]
                                  public sealed class ExportQuotes : IHandler<ExportQuotesQuery, Result<ElarionStreamedFile>> {
                                      public ValueTask<Result<ElarionStreamedFile>> HandleAsync(ExportQuotesQuery request, CancellationToken ct) => default;
                                  }

                                  [Operation("quotes.tail")]
                                  public sealed class TailQuotes : IStreamHandler<TailQuotesQuery, int> {
                                      public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(TailQuotesQuery request, CancellationToken ct) => default;
                                  }
                              }
                              """;

        var result = Generate(source);

        GetGenerated(result, "ElarionPermissions.g.cs").Should().Contain(
            "public static global::System.Collections.Generic.IReadOnlyList<string> All { get; } = new string[] { \"quotes.export\", \"quotes.get\", \"quotes.tail\" };");
        GetGenerated(result, "QuotesPermissionCatalogExtensions.g.cs").Should()
            .Contain("Permission = \"quotes.get\"").And.Contain("Permission = \"quotes.export\"")
            .And.Contain("Permission = \"quotes.tail\"");
    }

    [Fact]
    public void PermissionsAreGroupedByQueryAndCommand() {
        var result = Generate(OperationSource);
        var permissions = GetGenerated(result, "ElarionPermissions.g.cs");

        permissions.Should().Contain(
            "public static global::System.Collections.Generic.IReadOnlyList<string> Queries { get; } = new string[] { \"invoicing.listInvoices\" };");
        permissions.Should().Contain(
            "public static global::System.Collections.Generic.IReadOnlyList<string> Commands { get; } = new string[] { \"archive.run\", \"invoices.create\" };");
        // Each resource carries its own groups, so "may write invoices" is one line of a grant.
        permissions.Should().Contain(
            "        public static global::System.Collections.Generic.IReadOnlyList<string> Commands { get; } = new string[] { \"invoices.create\" };");

        var extensions = GetGenerated(result, "InvoicingPermissionCatalogExtensions.g.cs");
        extensions.Should().Contain("Queries = new string[] { \"invoicing.listInvoices\" },");
        extensions.Should().Contain("Commands = new string[] { \"archive.run\", \"invoices.create\" },");
    }

    [Fact]
    public void IrrelevantEditReusesOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new PermissionCatalogGenerator(),
            AppSource,
            "PermissionCatalogPermissions",
            "PermissionCatalogRoles",
            "PermissionCatalogPerModule",
            "PermissionCatalogStatic");
    }

    private static GeneratorDriverRunResult Generate(string source) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "PermissionCatalogGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        // The ConfigureDefaultServices skeleton (ModuleDefaultServicesGenerator) declares the partial hooks this
        // generator's filler implements, so both run together.
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new[] {
                new PermissionCatalogGenerator().AsSourceGenerator(),
                new ModuleDefaultServicesGenerator().AsSourceGenerator(),
                // Writes what a declared error of the source says about itself, as in an application.
                new Elarion.Abstractions.Generators.DeclaredErrorGenerator().AsSourceGenerator()
            },
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);

        output.GetDiagnostics(ct)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        return driver.GetRunResult();
    }

    private static IReadOnlyList<Diagnostic> RunForDiagnostics(string source) {
        return Run(source).Diagnostics;
    }

    private static IReadOnlyList<SyntaxTree> RunForTrees(string source) {
        return Run(source).GeneratedTrees;
    }

    private static GeneratorDriverRunResult Run(string source) {
        var ct = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "PermissionCatalogGeneratorDiagnostics",
            [
                CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview),
                    cancellationToken: ct)
            ],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new PermissionCatalogGenerator());
        return driver.RunGenerators(compilation, ct).GetRunResult();
    }

    private static string GetGenerated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();
        // Elarion.Jobs ships the module Jobs (spec 0082), and Elarion.Workflows a part of it (spec 0083), whose permissions
        // and sets a compilation that references them aggregates, and so do the test suite's own fixture modules; the
        // tests' modules are the only ones of their compilation. Elarion.Mail and Elarion.Webhooks ship a module each as well.
        return trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Where(static path =>
                Path.GetFileName(path) is not ("Elarion.Jobs.dll" or "Elarion.Workflows.dll" or "Elarion.Devices.dll" or "Elarion.Devices.Updates.dll"
                    or "Elarion.Mail.dll" or "Elarion.Webhooks.dll" or "Elarion.Tests.Fixtures.dll"))
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
