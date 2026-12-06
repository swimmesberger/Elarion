using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The cache defaults of ADR-0141: an operation's resource is the prefix of its name, a <c>[Cacheable]</c> query is
/// cached under its resources, and a command invalidates the cache of the resources it writes.
/// </summary>
public sealed class CacheDefaultsGeneratorTests {
    private const string Preamble =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Caching;
        using Elarion.Abstractions.Modules;

        [assembly: UseElarion]

        namespace Sample.App {
            [AppModule("App")]
            public static class AppModule { }

            public sealed record ListInvoicesQuery(int Page) : IQuery;
            public sealed record CreateInvoiceCommand(int Id) : ICommand;

        """;

    private const string Close = "\n}\n";

    private const string SoftInvalidation =
        "if (sp.GetService<global::Elarion.Abstractions.Caching.IHandlerCache>() is { } __cache)";

    [Fact]
    public void ACacheableQueryWithoutTags_IsCachedUnderItsResource() {
        const string source = Preamble +
                              """
                                  [Handler("invoices.list")]
                                  [Cacheable]
                                  public sealed class ListInvoicesHandler : IHandler<ListInvoicesQuery, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(ListInvoicesQuery request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              """ + Close;

        var (result, diagnostics) = Run(source);
        var generated = GetGenerated(result, "Sample_App_ListInvoicesHandler.g.cs");

        diagnostics.Should().NotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        generated.Should().Contain("CacheTags = new[] { \"invoices\" }");
        generated.Should().NotContain("CacheInvalidationDecorator");
        AssertCompiles(source, generated);
    }

    [Fact]
    public void ACacheableQuery_IsAlsoCachedUnderTheResourcesItReads() {
        const string source = Preamble +
                              """
                                  [Handler("invoices.list")]
                                  [Reads("clients")]
                                  [Cacheable]
                                  public sealed class ListInvoicesHandler : IHandler<ListInvoicesQuery, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(ListInvoicesQuery request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              """ + Close;

        var (result, _) = Run(source);
        var generated = GetGenerated(result, "Sample_App_ListInvoicesHandler.g.cs");

        generated.Should().Contain("\"invoices\"").And.Contain("\"clients\"");
    }

    [Fact]
    public void ACommand_InvalidatesItsResource_WhenAHandlerCacheIsRegistered() {
        const string source = Preamble +
                              """
                                  [Handler("invoices.create")]
                                  public sealed class CreateInvoiceHandler : IHandler<CreateInvoiceCommand, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(CreateInvoiceCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              """ + Close;

        var (result, _) = Run(source);
        var generated = GetGenerated(result, "Sample_App_CreateInvoiceHandler.g.cs");

        // Attached softly: an application without a handler cache pays nothing and needs no registration.
        generated.Should().Contain(SoftInvalidation);
        generated.Should().Contain("CacheInvalidationDecorator");
        generated.Should().Contain("CacheTags = new[] { \"invoices\" }");
        AssertCompiles(source, generated);
    }

    [Fact]
    public void ACommand_AlsoInvalidatesTheResourcesItWrites() {
        const string source = Preamble +
                              """
                                  [Handler("invoices.create")]
                                  [Writes("clients")]
                                  public sealed class CreateInvoiceHandler : IHandler<CreateInvoiceCommand, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(CreateInvoiceCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              """ + Close;

        var (result, _) = Run(source);
        var generated = GetGenerated(result, "Sample_App_CreateInvoiceHandler.g.cs");

        generated.Should().Contain("\"invoices\"").And.Contain("\"clients\"");
    }

    [Fact]
    public void ADeclaredCacheInvalidateWithoutTags_InvalidatesTheResource_AndRequiresTheCache() {
        const string source = Preamble +
                              """
                                  [Handler("invoices.create")]
                                  [CacheInvalidate]
                                  public sealed class CreateInvoiceHandler : IHandler<CreateInvoiceCommand, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(CreateInvoiceCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              """ + Close;

        var (result, _) = Run(source);
        var generated = GetGenerated(result, "Sample_App_CreateInvoiceHandler.g.cs");

        generated.Should().Contain("CacheInvalidationDecorator");
        generated.Should().NotContain(SoftInvalidation);
        generated.Should().Contain("CacheTags = new[] { \"invoices\" }");
        AssertCompiles(source, generated);
    }

    [Fact]
    public void AQuery_InvalidatesNothing() {
        const string source = Preamble +
                              """
                                  [Handler("invoices.list")]
                                  public sealed class ListInvoicesHandler : IHandler<ListInvoicesQuery, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(ListInvoicesQuery request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              """ + Close;

        var (result, _) = Run(source);

        GetGenerated(result, "Sample_App_ListInvoicesHandler.g.cs").Should().NotContain("CacheInvalidationDecorator");
    }

    [Fact]
    public void ASingletonCommand_InvalidatesNothing() {
        // A singleton handler cannot resolve the scoped cache when its chain is built.
        const string source = Preamble +
                              """
                                  [Handler("invoices.create", Scope = ServiceScope.Singleton)]
                                  [AllowAnonymous]
                                  public sealed class CreateInvoiceHandler : IHandler<CreateInvoiceCommand, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(CreateInvoiceCommand request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              """ + Close;

        var (result, _) = Run(source);

        GetGenerated(result, "Sample_App_CreateInvoiceHandler.g.cs").Should().NotContain("CacheInvalidationDecorator");
    }

    [Fact]
    public void ACacheableQueryWithoutTagsOrResource_ReportsElcache002() {
        // A name without a dot declares no resource, so there is nothing to cache under.
        const string source = Preamble +
                              """
                                  [Handler("listEverything")]
                                  [Cacheable]
                                  public sealed class ListInvoicesHandler : IHandler<ListInvoicesQuery, Result<int>> {
                                      public ValueTask<Result<int>> HandleAsync(ListInvoicesQuery request, CancellationToken ct) =>
                                          ValueTask.FromResult(Result<int>.Success(1));
                                  }
                              """ + Close;

        var (_, diagnostics) = Run(source);

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "ELCACHE002")
            .Which.GetMessage().Should().Contain("a name with a dot");
    }

    private static (GeneratorDriverRunResult Result, IReadOnlyList<Diagnostic> Diagnostics) Run(string source) {
        var syntaxTree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
        var compilation = CSharpCompilation.Create(
            "CacheDefaultsGeneratorTests",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new HandlerRegistrationGenerator());
        var result = driver.RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult();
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
            "CacheDefaultsGeneratorCompile",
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
