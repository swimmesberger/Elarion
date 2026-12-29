using System.Reflection;
using System.Runtime.Loader;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.AspNetCore.Builder;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// An application compiled by the real generators as a consumer's is: a module assembly, and a host assembly that
/// references it and composes it from its manifest. The host's <c>Host.Build</c> is run in this process, so a test calls
/// the generated registration itself, not a copy of it.
/// </summary>
internal static class CompiledWebApplication {
    private const string HostSource =
        """
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Hosting;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Hosting;

        PREAMBLE

        namespace Compiled.Host {
            public static class Host {
                public static void Main() { }

                public static WebApplication Build(System.Action<WebApplicationBuilder> configure) {
                    var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
                    builder.Services.AddRouting();
                    builder.Services.AddLogging();
                    configure(builder);
                    builder.AddElarion(elarion => COMPOSITION);
                    var app = builder.Build();
                    PIPELINE
                    return app;
                }
            }
        }
        """;

    /// <summary>The host's composition unless a test gives its own: the in-memory stores.</summary>
    public const string DefaultComposition = "elarion.UseInMemory()";

    /// <summary>The request pipeline of the host unless a test gives its own: the routes under <c>/api</c>.</summary>
    public const string DefaultPipeline = """app.UseElarion(); app.MapGroup("/api").MapElarion();""";

    /// <summary>Compiles <paramref name="moduleSource"/> and the host that composes it, and returns the host's builder.</summary>
    /// <param name="name">A name unique to the calling test class and host: the assemblies stay loaded.</param>
    /// <param name="moduleSource">The module assembly's source.</param>
    /// <param name="composition">The expression on <c>elarion</c> the host passes to <c>AddElarion</c>.</param>
    /// <param name="preamble">The host's assembly attributes, for example <c>[assembly: SwitchableModules("Reports")]</c>.</param>
    /// <param name="pipeline">The host's statements after <c>builder.Build()</c>, on <c>app</c>.</param>
    /// <param name="devices">Whether the host references <c>Elarion.Devices</c>, whose module needs a device store.</param>
    public static Func<Action<WebApplicationBuilder>, WebApplication> Compile(
        string name, string moduleSource, string composition = DefaultComposition, string preamble = "",
        string pipeline = DefaultPipeline, bool devices = false) {
        var (_, image) = CompileAssembly(name + ".Modules", moduleSource, OutputKind.DynamicallyLinkedLibrary, [], devices);
        var hostSource = HostSource
            .Replace("PREAMBLE", preamble, StringComparison.Ordinal)
            .Replace("COMPOSITION", composition, StringComparison.Ordinal)
            .Replace("PIPELINE", pipeline, StringComparison.Ordinal);
        var (host, _) = CompileAssembly(name + ".Host", hostSource, OutputKind.ConsoleApplication, [image], devices);
        var build = host.GetType("Compiled.Host.Host")!.GetMethod("Build")!;
        return build.CreateDelegate<Func<Action<WebApplicationBuilder>, WebApplication>>();
    }

    private static (Assembly Assembly, MetadataReference Reference) CompileAssembly(
        string name, string source, OutputKind kind, MetadataReference[] references, bool devices) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        // Without Elarion.Jobs: the host names no SQL database, and a host that referenced the package would compose its
        // module Jobs, which refuses to start without the job store (spec 0082). Without Elarion.Workflows, which carries
        // a part of that module (spec 0083) and needs the module composed. Without Elarion.DurableObjects, which brings the
        // job store, and without the tests' fixture modules, whose durable objects refuse a host without PostgreSQL
        // (spec 0074, FR-028). Without the devices' packages unless the host is about them: their module refuses a host
        // without a device store (spec 0120, FR-038). Without Elarion.Mail and Elarion.Webhooks, whose modules refuse a host without
        // a SQL database as well (specs 0158 and 0159).
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Distinct(StringComparer.Ordinal)
            .Where(path => Path.GetFileName(path) is not ("Elarion.Jobs.dll" or "Elarion.Workflows.dll"
                or "Elarion.DurableObjects.dll" or "Elarion.Mail.dll" or "Elarion.Webhooks.dll" or "Elarion.Tests.Fixtures.dll")
                && (devices || !Path.GetFileName(path).StartsWith("Elarion.Devices.", StringComparison.Ordinal))
                && Path.GetFileName(path) is not "Elarion.Devices.Updates.dll")
            .Select(static path => (MetadataReference)SharedMetadataReferences.FromFile(path));
        var compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            platform.Concat(references),
            new CSharpCompilationOptions(kind,
                nullableContextOptions: NullableContextOptions.Enable));

        // Every generator the Elarion package brings, as in a consumer's build.
        var generators = typeof(AppModuleDiscoveryGenerator).Assembly.GetTypes()
            .Where(static type => type.GetCustomAttribute<GeneratorAttribute>() is not null && !type.IsAbstract)
            .Select(static type => ((IIncrementalGenerator)Activator.CreateInstance(type)!).AsSourceGenerator());
        CSharpGeneratorDriver.Create(generators, parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, ct);
        diagnostics.Where(static d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();

        using var stream = new MemoryStream();
        var emit = output.Emit(stream, cancellationToken: ct);
        emit.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var image = stream.ToArray();
        // The default context, so the host finds the module assembly by name.
        return (AssemblyLoadContext.Default.LoadFromStream(new MemoryStream(image)), MetadataReference.CreateFromImage(image));
    }
}
