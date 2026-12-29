using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Authorization;
using Elarion.Generators;
using Elarion.Pipeline;
using Elarion.Tests.Authorization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The generated side of member-scoped permissions (<c>[RequirePermissionFor]</c>, spec 0008): the binding the handler
/// registration emits and enforces, its diagnostics, and the client metadata the bootstrapper registers for the schema.
/// </summary>
public sealed class MemberPermissionGeneratorTests {
    private const string Preamble =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;
        using Microsoft.Extensions.DependencyInjection;

        """;

    private const string Sample = Preamble +
                                  """

                                  namespace Sample.App {
                                      [AppModule("App")]
                                      public static class AppModule { }

                                      public enum RecordKind {
                                          [PermissionResource("properties")] Property,
                                          [PermissionResource("tenants")] Tenant
                                      }

                                      public sealed record Owner(RecordKind Kind, Guid Id);

                                      [Operation]
                                      [RequirePermissionFor(nameof(ListFields.Query.Kind), Verbs.Read, AnyOf = [ElarionPermissions.Settings.Read])]
                                      [DeclarePermission("settings", "read")]
                                      public sealed class ListFields : IHandler<ListFields.Query, Result<string>> {
                                          public sealed record Query(RecordKind Kind) : IQuery;
                                          public ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) =>
                                              ValueTask.FromResult(Result<string>.Success("ran"));
                                      }

                                      [Operation]
                                      [RequirePermissionFor(nameof(ListNotes.Query.Owner) + "." + nameof(Owner.Kind), Verbs.Read)]
                                      [RequirePermission("notes", "read")]
                                      public sealed class ListNotes : IHandler<ListNotes.Query, Result<string>> {
                                          public sealed record Query(Owner? Owner) : IQuery;
                                          public ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) =>
                                              ValueTask.FromResult(Result<string>.Success("ran"));
                                      }

                                      [Operation]
                                      [RequirePermissionFor(nameof(TouchRecord.Command.Kind), Verbs.Write, AnyOf = ["settings.write"])]
                                      public sealed class TouchRecord : IHandler<TouchRecord.Command, Result<string>> {
                                          public sealed record Command(RecordKind? Kind) : ICommand;
                                          public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) =>
                                              ValueTask.FromResult(Result<string>.Success("ran"));
                                      }

                                      public static class Probe {
                                          public static Task<string> Fields(IServiceProvider services, int kind) =>
                                              Run<ListFields.Query>(services, new ListFields.Query((RecordKind)kind));

                                          public static Task<string> Notes(IServiceProvider services, int? kind) =>
                                              Run<ListNotes.Query>(services,
                                                  new ListNotes.Query(kind is { } k ? new Owner((RecordKind)k, Guid.Empty) : null));

                                          public static Task<string> Touch(IServiceProvider services, int? kind) =>
                                              Run<TouchRecord.Command>(services, new TouchRecord.Command((RecordKind?)kind));

                                          private static async Task<string> Run<TRequest>(IServiceProvider services, TRequest request) {
                                              using var scope = services.CreateScope();
                                              var handler = scope.ServiceProvider.GetRequiredService<IOperation<TRequest, Result<string>>>();
                                              var result = await handler.HandleAsync(request, CancellationToken.None);
                                              return result.IsSuccess ? result.Value : result.Error.Kind.ToString();
                                          }
                                      }
                                  }
                                  """;

    [Fact]
    public void EmitsATypedBindingWithASwitchAndPassesItToTheDecorator() {
        var (result, diagnostics) = Run(Sample);

        diagnostics.Should().BeEmpty();
        var source = GetGenerated(result, "Sample_App_ListFields.g.cs");
        source.Should().Contain(
            "global::System.Collections.Generic.IReadOnlyList<global::Elarion.Abstractions.Authorization.MemberPermissionBinding<global::Sample.App.ListFields.Query>> __memberPermissionBindings =");
        source.Should().Contain(
            """
                        new(
                            "Kind",
                            static __r => __r.Kind switch
                            {
                                global::Sample.App.RecordKind.Property => "properties.read",
                                global::Sample.App.RecordKind.Tenant => "tenants.read",
                                _ => null
                            }, new string[] { global::Sample.App.ElarionPermissions.Settings.Read }),
            """);
        source.Should().Contain("memberPermissionBindings: __memberPermissionBindings");
    }

    [Fact]
    public void ReadsANestedMemberThroughNullConditionalAccess() {
        var (result, _) = Run(Sample);

        var source = GetGenerated(result, "Sample_App_ListNotes.g.cs");
        source.Should().Contain("\"Owner.Kind\",");
        source.Should().Contain("static __r => __r.Owner?.Kind switch");
        // No AnyOf: the binding ends with the switch.
        source.Should().Contain("            _ => null\n                }),");
    }

    [Theory]
    [InlineData(0, new[] { "properties.read" }, "ran")]
    [InlineData(1, new[] { "properties.read" }, "Forbidden")]
    [InlineData(1, new[] { "tenants.read" }, "ran")]
    [InlineData(1, new[] { "settings.read" }, "ran")]
    [InlineData(99, new[] { "properties.read", "tenants.read" }, "Forbidden")]
    [InlineData(99, new[] { "settings.read" }, "ran")]
    public void EnforcesThePermissionTheKindNames(int kind, string[] permissions, string expected) {
        Invoke("Fields", Holding(permissions), kind).Should().Be(expected);
    }

    [Fact]
    public void AnswersAnUnauthenticatedCallerUnauthorized() {
        Invoke("Fields", new FakeCurrentUser(), 0).Should().Be("Unauthorized");
    }

    [Theory]
    [InlineData(0, new[] { "notes.read", "properties.read" }, "ran")]
    [InlineData(0, new[] { "properties.read" }, "Forbidden")]
    [InlineData(1, new[] { "notes.read", "properties.read" }, "Forbidden")]
    [InlineData(null, new[] { "notes.read", "properties.read", "tenants.read" }, "Forbidden")]
    public void ANestedMemberNeedsItsPermissionAndTheStaticOne(int? kind, string[] permissions, string expected) {
        Invoke("Notes", Holding(permissions), kind).Should().Be(expected);
    }

    [Theory]
    [InlineData(1, new[] { "tenants.write" }, "ran")]
    [InlineData(1, new[] { "tenants.read" }, "Forbidden")]
    [InlineData(null, new[] { "properties.write", "tenants.write" }, "Forbidden")]
    [InlineData(null, new[] { "settings.write" }, "ran")]
    public void ANullMemberIsSatisfiedOnlyByAnAnyOfPermission(int? kind, string[] permissions, string expected) {
        Invoke("Touch", Holding(permissions), kind).Should().Be(expected);
    }

    [Fact]
    public void AMemberThatDoesNotResolve_ReportsElauth007() {
        var result = Run(Sample.Replace("nameof(ListFields.Query.Kind)", "\"Missing\""));

        result.Diagnostics.Should().Contain(d => d.Id == "ELAUTH007" && d.Severity == DiagnosticSeverity.Error);
        GetGenerated(result.Result, "Sample_App_ListFields.g.cs").Should().NotContain("__memberPermissionBindings");
    }

    [Fact]
    public void AMemberThatIsNotAnEnum_ReportsElauth008() {
        var result = Run(Sample.Replace("public sealed record Query(RecordKind Kind) : IQuery;",
            "public sealed record Query(string Kind) : IQuery;"));

        result.Diagnostics.Should().Contain(d => d.Id == "ELAUTH008" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void AnEnumValueWithoutAResource_ReportsElauth009NamingIt() {
        var result = Run(Sample.Replace("[PermissionResource(\"tenants\")] Tenant", "Tenant, [PermissionResource(\"leases\")] Lease"));

        result.Diagnostics.Should().Contain(d =>
            d.Id == "ELAUTH009" && d.Severity == DiagnosticSeverity.Error && d.GetMessage().Contains("RecordKind.Tenant"));
    }

    [Fact]
    public void AnEnumAlias_NeedsNoResourceOfItsOwn() {
        var result = Run(Sample.Replace("[PermissionResource(\"tenants\")] Tenant", "[PermissionResource(\"tenants\")] Tenant, Renter = Tenant"));

        result.Diagnostics.Should().BeEmpty();
        GetGenerated(result.Result, "Sample_App_ListFields.g.cs").Should().NotContain("Renter");
    }

    [Theory]
    [InlineData("Verbs.Read, AnyOf = [ElarionPermissions.Settings.Read]", "Generated.Verbs.Read, AnyOf = [ElarionPermissions.Settings.Read]")]
    [InlineData("AnyOf = [ElarionPermissions.Settings.Read]", "AnyOf = [Generated.Permissions.Any]")]
    [InlineData("[PermissionResource(\"tenants\")]", "[PermissionResource(Generated.Resources.Tenants)]")]
    public void AnArgumentTheGeneratorCannotRead_ReportsElauth010(string written, string unreadable) {
        var result = Run(Sample.Replace(written, unreadable));

        result.Diagnostics.Should().Contain(d => d.Id == "ELAUTH010" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void AStreamHandlerBindsItsMemberScopedPermission() {
        const string stream = Preamble +
                              """

                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  public enum RecordKind {
                                      [PermissionResource("properties")] Property
                                  }

                                  [Operation]
                                  [RequirePermissionFor(nameof(WatchRecords.Query.Kind), Verbs.Read)]
                                  public sealed class WatchRecords : IStreamHandler<WatchRecords.Query, int> {
                                      public sealed record Query(RecordKind Kind);
                                      public ValueTask<Result<System.Collections.Generic.IAsyncEnumerable<int>>> HandleAsync(Query request, CancellationToken ct) =>
                                          default;
                                  }
                              }
                              """;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create("StreamMemberPermission",
            [CSharpSyntaxTree.ParseText(stream, parseOptions, cancellationToken: TestContext.Current.CancellationToken)],
            References(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new StreamHandlerRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics,
            TestContext.Current.CancellationToken);

        diagnostics.Should().BeEmpty();
        output.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var source = output.SyntaxTrees.Single(tree => tree.FilePath.EndsWith("WatchRecords.stream.g.cs", StringComparison.Ordinal))
            .ToString();
        source.Should().Contain("new global::Elarion.Abstractions.Authorization.MemberPermissionBinding<global::Sample.App.WatchRecords.Query>[] {");
        source.Should().Contain("global::Sample.App.RecordKind.Property => \"properties.read\",");
    }

    private const string HostSource =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;
        using Elarion.AspNetCore;


        namespace Host.App {
            [AppModule("App")]
            public static class AppModule { }

            public enum RecordKind {
                [PermissionResource("properties")] Property,
                [PermissionResource("tenants")] Tenant
            }

            [Operation("customFields.list")]
            [RequirePermissionFor(nameof(ListFields.Query.Kind), Verbs.Read, AnyOf = [ElarionPermissions.Settings.Read, "settings.write"])]
            [DeclarePermission("settings", "read")]
            public sealed class ListFields : IHandler<ListFields.Query, Result<ListFields.Response>> {
                public sealed record Query(RecordKind Kind) : IQuery;
                public sealed record Response(int Count);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(0));
            }
        }
        """;

    private const string ClientMetadata =
        "client: new global::Elarion.Abstractions.Dispatch.OperationClientMetadata { Module = \"App\", RequiresAuthentication = true, "
        + "MemberPermissions = new global::Elarion.Abstractions.Dispatch.ClientMemberPermission[] { "
        + "new global::Elarion.Abstractions.Dispatch.ClientMemberPermission { Member = \"Kind\", "
        + "Permissions = new global::System.Collections.Generic.Dictionary<string, string> { [\"Property\"] = \"properties.read\", [\"Tenant\"] = \"tenants.read\" }, "
        + "AnyOf = new string[] { global::{0}.ElarionPermissions.Settings.Read, \"settings.write\" } } } });";

    [Fact]
    public void RegistersTheClientMetadataOfAHostCompilationHandler() {
        var generated = RunBootstrapper(HostSource, "Host.App", []);

        generated.Should().Contain(ClientMetadata.Replace("{0}", "Host.App"));
    }

    [Fact]
    public void RegistersTheClientMetadataThroughTheManifest_WithTheModulesCatalog() {
        var modules = CompileModuleImage(HostSource
            .Replace("using Elarion.AspNetCore;", "")
            .Replace("namespace Host.App", "namespace Sample.Fields"), "Sample.Fields");

        var generated = RunBootstrapper(
            """
            using Elarion.AspNetCore;
            namespace Host.Shell;
            """, "Host.Shell", [modules]);

        generated.Should().Contain(ClientMetadata.Replace("{0}", "Sample.Fields"));
    }

    private static string Invoke(string probe, ICurrentUser user, int? kind) {
        var assembly = CompiledSample.Value;
        var services = new ServiceCollection();
        services.AddSingleton(user);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddElarionAuthorization();
        foreach (var handler in new[] { "ListFields", "ListNotes", "TouchRecord" })
            assembly.GetType($"Sample.App.{handler}Registration")!
                .GetMethod($"Add{handler}", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [services]);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var method = assembly.GetType("Sample.App.Probe")!.GetMethod(probe)!;
        var argument = probe == "Fields" ? (object)kind!.Value : kind;
        return ((Task<string>)method.Invoke(null, [provider, argument])!).GetAwaiter().GetResult();
    }

    internal static FakeCurrentUser Holding(string[] permissions) {
        return new FakeCurrentUser {
            IsAuthenticated = true, Claims = [.. permissions.Select(static permission => ("permission", permission))]
        };
    }

    private static readonly Lazy<Assembly> CompiledSample = new(() => Compile(Sample));

    internal static Assembly Compile(string source) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "MemberPermissionSample" + Guid.CreateVersion7().ToString("N"),
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            References(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new HandlerRegistrationGenerator().AsSourceGenerator(),
                new ModuleDefaultServicesGenerator().AsSourceGenerator(),
                new PermissionCatalogGenerator().AsSourceGenerator()
            ],
            parseOptions: parseOptions,
            optionsProvider: new RootNamespaceOptions("Sample.App"));
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);
        generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        output.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        using var image = new MemoryStream();
        output.Emit(image).Success.Should().BeTrue();
        return Assembly.Load(image.ToArray());
    }

    internal static (GeneratorDriverRunResult Result, IReadOnlyList<Diagnostic> Diagnostics) Run(
        string source, IIncrementalGenerator? generator = null) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "MemberPermissionGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [(generator ?? new HandlerRegistrationGenerator()).AsSourceGenerator()],
            parseOptions: parseOptions, optionsProvider: new RootNamespaceOptions("Sample.App"));
        var result = driver.RunGenerators(compilation).GetRunResult();
        return (result, result.Diagnostics);
    }

    // The bootstrapper of a host compilation, which must compile with its generated catalog.
    internal static string RunBootstrapper(string hostSource, string rootNamespace,
        IReadOnlyList<MetadataReference> moduleReferences) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "Host",
            [CSharpSyntaxTree.ParseText(hostSource, parseOptions)],
            References().Concat(moduleReferences),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new AppModuleDiscoveryGenerator().AsSourceGenerator(),
                new ModuleServiceRegistrationGenerator().AsSourceGenerator(),
                new ModuleDefaultServicesGenerator().AsSourceGenerator(),
                new PermissionCatalogGenerator().AsSourceGenerator()
            ],
            parseOptions: parseOptions,
            optionsProvider: new RootNamespaceOptions(rootNamespace, bootstrapperHost: true));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics,
            TestContext.Current.CancellationToken);

        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        output.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return driver.GetRunResult().GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), "ElarionBootstrapper.g.cs",
                StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();
    }

    // A module assembly as a package ships it: its manifest and its generated catalog, nothing else.
    internal static MetadataReference CompileModuleImage(string source, string assemblyName) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new ElarionManifestGenerator().AsSourceGenerator(),
                new PermissionCatalogGenerator().AsSourceGenerator(),
                new ModuleDefaultServicesGenerator().AsSourceGenerator()
            ],
            parseOptions: parseOptions,
            optionsProvider: new RootNamespaceOptions(assemblyName));
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics,
            TestContext.Current.CancellationToken);

        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        using var stream = new MemoryStream();
        var emitted = output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        emitted.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static string GetGenerated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static IReadOnlyList<MetadataReference> References() {
        var tpa = SharedMetadataReferences
            .WithoutPackagedModules(((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator))
            .Select(static path => SharedMetadataReferences.FromFile(path));
        return tpa.Concat([
            SharedMetadataReferences.FromFile(typeof(IHandler<,>).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(AuthorizationDecorator<,>).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(IPermissionChecker).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(ClaimsPermissionChecker).Assembly.Location)
        ]).Distinct().ToArray();
    }
}
