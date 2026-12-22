using System.Text.RegularExpressions;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Shared JSON metadata (ADR-0180): an assembly marked <c>[assembly: SharedJsonMetadata]</c> gets one
/// <c>ElarionSharedJsonMetadata</c> for its shared-kernel types and announces it; a module, in a referencing assembly
/// or in the same one, leaves the types it covers out of its own metadata and contributes it instead.
/// </summary>
public sealed partial class SharedJsonMetadataGeneratorTests {
    internal const string SharedSource =
        """
        using System.Collections.Generic;
        using System.Text.Json;
        using System.Text.Json.Serialization;

        [assembly: Elarion.Abstractions.Serialization.SharedJsonMetadata]

        namespace Shared.Text {
            public enum RunStyle { Plain, Bold }

            public sealed record Run(string Text, RunStyle Style);

            public sealed record FormattedText(string Plain, IReadOnlyList<Run> Runs);

            [JsonPolymorphic(TypeDiscriminatorPropertyName = "$block")]
            [JsonDerivedType(typeof(Paragraph), "paragraph")]
            [JsonDerivedType(typeof(Heading), "heading")]
            public abstract record Block;

            public sealed record Paragraph(FormattedText Text) : Block;

            public sealed record Heading(int Level, FormattedText Text) : Block;

            // A module of another assembly cannot see the private setter [JsonInclude] includes; this assembly can.
            public sealed class Stamp {
                [JsonInclude] public string By { get; private set; } = "";

                public static Stamp Of(string by) => new() { By = by };
            }

            // Not described: a shape no generator of Elarion's describes.
            public sealed class Loose {
                [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
            }

            // Not roots: internal, static, generic, or a framework type's subclass.
            internal sealed record Internal(int X);

            public static class Helpers;

            public sealed class Box<T> {
                public T? Value { get; set; }
            }

            public sealed class TextAttribute : System.Attribute;

            public sealed class TextException : System.Exception;
        }
        """;

    internal const string ModuleSource =
        """
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Shared.Text;

        namespace Sample.Docs {
            [Elarion.Abstractions.Modules.AppModule("Docs")]
            public static class DocsModule;

            public sealed record Document(
                FormattedText Title, List<FormattedText> Lines, RunStyle? Style, Block Lead, Stamp Stamp, int Count);

            [Operation("docs.write")]
            public sealed class WriteDocument : IHandler<Document, Result<Document>> {
                public ValueTask<Result<Document>> HandleAsync(Document request, CancellationToken ct) => default;
            }

            [Operation("docs.title")]
            public sealed class GetTitle : IHandler<GetTitle.Query, Result<FormattedText>> {
                public sealed record Query(int Id) : IQuery;

                public ValueTask<Result<FormattedText>> HandleAsync(Query request, CancellationToken ct) => default;
            }
        }
        """;

    [Fact]
    public void ASharedAssembly_GetsOneClass_ForItsPublicSharedKernelTypes_AndAnnouncesIt() {
        var shared = Generated(Run(SharedSource, "Shared.Text"), "class ElarionSharedJsonMetadata");

        shared.Should().Contain("public sealed class ElarionSharedJsonMetadata");
        shared.Should().Contain("namespace Shared.Text;");

        // Every type the roots reach is described, primitives included, so the class needs no other resolver.
        DescribedTypes(shared).Should().BeEquivalentTo(
            "global::Shared.Text.Block", "global::Shared.Text.FormattedText", "global::Shared.Text.Heading",
            "global::Shared.Text.Paragraph", "global::Shared.Text.Run", "global::Shared.Text.RunStyle",
            "global::Shared.Text.Stamp", "global::System.Collections.Generic.IReadOnlyList<global::Shared.Text.Run>",
            "int", "string");

        // Announced: the types of the assembly and the collections of them, not the primitives every module owns.
        var start = shared.IndexOf("[assembly:", StringComparison.Ordinal);
        var announcement = shared.Substring(start, shared.IndexOf(")]", start, StringComparison.Ordinal) - start);
        announcement.Should().StartWith(
            "[assembly: global::Elarion.Abstractions.Serialization.SharedJsonContext(typeof(global::Shared.Text.ElarionSharedJsonMetadata),");
        announcement.Should().Contain("typeof(global::Shared.Text.FormattedText)")
            .And.Contain("typeof(global::System.Collections.Generic.IReadOnlyList<global::Shared.Text.Run>)")
            .And.NotContain("typeof(string)")
            .And.NotContain("typeof(int)")
            .And.NotContain("Loose")
            .And.NotContain("Internal")
            .And.NotContain("Box")
            .And.NotContain("TextAttribute")
            .And.NotContain("TextException");
    }

    [Fact]
    public void AnAssemblyThatDoesNotAsk_GetsNoSharedClass() {
        var result = Run(SharedSource.Replace("[assembly: Elarion.Abstractions.Serialization.SharedJsonMetadata]", ""),
            "Shared.Text");

        result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.Contains("ElarionSharedJsonMetadata"));
    }

    [Fact]
    public void AModule_LeavesTheSharedTypesOut_AndContributesTheSharedClass() {
        var result = Run(ModuleSource, "Sample.Docs", CompileWithGenerator(SharedSource, "Shared.Text"));

        DescribedTypes(Generated(result, "class DocsModuleElarionJsonMetadata")).Should().BeEquivalentTo(
            "global::Sample.Docs.Document", "global::Sample.Docs.GetTitle.Query",
            "global::System.Collections.Generic.List<global::Shared.Text.FormattedText>",
            "global::Shared.Text.RunStyle?", "int");

        var filler = Generated(result, "ConfigureElarionJson");
        filler.Should().Contain("o.TypeInfoResolvers.Add(global::Sample.Docs.DocsModuleElarionJsonMetadata.Default);");
        filler.Should().Contain(
            "if (!o.TypeInfoResolvers.Contains(global::Shared.Text.ElarionSharedJsonMetadata.Default))");
        filler.IndexOf("ElarionSharedJsonMetadata", StringComparison.Ordinal).Should()
            .BeGreaterThan(filler.IndexOf("DocsModuleElarionJsonMetadata", StringComparison.Ordinal),
                "the module's own metadata comes first");
    }

    [Fact]
    public void WithoutSharedMetadata_AModuleDescribesTheSharedTypesItself() {
        var result = Run(
            ModuleSource.Replace(", Stamp Stamp", ""),
            "Sample.Docs",
            CompileWithGenerator(
                SharedSource.Replace("[assembly: Elarion.Abstractions.Serialization.SharedJsonMetadata]", ""),
                "Shared.Text"));

        DescribedTypes(Generated(result, "class DocsModuleElarionJsonMetadata")).Should()
            .Contain(["global::Shared.Text.FormattedText", "global::Shared.Text.Run", "global::Shared.Text.Block"]);
        Generated(result, "ConfigureElarionJson").Should().NotContain("ElarionSharedJsonMetadata");
    }

    [Fact]
    public void AModuleWhoseTypesAreAllShared_GetsNoClass_AndStillContributesTheSharedClass() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Shared.Text;

            namespace Sample.Echo {
                [Elarion.Abstractions.Modules.AppModule("Echo")]
                public static class EchoModule;

                [Operation("echo.text")]
                public sealed class EchoText : IHandler<FormattedText, Result<FormattedText>> {
                    public ValueTask<Result<FormattedText>> HandleAsync(FormattedText request, CancellationToken ct) => default;
                }
            }
            """;

        var result = Run(source, "Sample.Echo", CompileWithGenerator(SharedSource, "Shared.Text"));

        result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.Contains("JsonMetadata.g.cs"));
        var filler = Generated(result, "ConfigureElarionJson");
        filler.Should().Contain("o.TypeInfoResolvers.Add(global::Shared.Text.ElarionSharedJsonMetadata.Default);");
        filler.Should().NotContain("EchoModuleElarionJsonMetadata");
    }

    [Fact]
    public void ModulesInTheSharedAssembly_LeaveItsSharedTypesOut() {
        // The shared types and two modules in one assembly; the namespace Shared.Text is under no module.
        var usings = string.Join("\n", ModuleSource.Split('\n').Where(line => line.StartsWith("using ")));
        var module = string.Join("\n", ModuleSource.Split('\n').Where(line => !line.StartsWith("using ")))
            .Replace("namespace Sample.Docs {", "namespace Sample.Docs {\n" + usings);
        var source = SharedSource + "\n" + module
            + """

              namespace Sample.Notes {
                  using System.Threading;
                  using System.Threading.Tasks;
                  using Elarion.Abstractions;
                  using Shared.Text;

                  [Elarion.Abstractions.Modules.AppModule("Notes")]
                  public static class NotesModule;

                  public sealed record Note(FormattedText Body, Block? Lead);

                  [Operation("notes.write")]
                  public sealed class WriteNote : IHandler<Note, Result<Note>> {
                      public ValueTask<Result<Note>> HandleAsync(Note request, CancellationToken ct) => default;
                  }
              }
              """;

        var result = Run(source, "App");

        var shared = Generated(result, "class ElarionSharedJsonMetadata");
        shared.Should().Contain("namespace App;");
        DescribedTypes(shared).Should().NotContain("global::Sample.Docs.Document");
        DescribedTypes(Generated(result, "class NotesModuleElarionJsonMetadata")).Should()
            .BeEquivalentTo("global::Sample.Notes.Note");
        DescribedTypes(Generated(result, "class DocsModuleElarionJsonMetadata")).Should()
            .NotContain("global::Shared.Text.FormattedText");

        var fillers = result.GeneratedTrees.Select(tree => tree.GetText().ToString())
            .Where(text => text.Contains("ConfigureElarionJson")).ToList();
        fillers.Should().HaveCount(2)
            .And.OnlyContain(text => text.Contains("global::App.ElarionSharedJsonMetadata.Default"));
    }

    // Stand-ins for EF Core's types: the rule looks at the namespace, not at the package.
    private const string EntityFrameworkStandIns =
        """
        namespace Microsoft.EntityFrameworkCore {
            public abstract class DbContext {
                public int Version { get; set; }
            }

            public interface IEntityTypeConfiguration<TEntity> where TEntity : class {
                void Configure(object builder);
            }
        }
        """;

    [Fact]
    public void ASingleAssemblyWithModules_SharesTheTypesItsModulesReach_AndDescribesEachOnce() {
        // Two modules and the shared types in one assembly, beside an entity, its configuration, the context and a
        // service under no module that no contract reaches (ADR-0187).
        const string source =
            """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;

            [assembly: Elarion.Abstractions.Serialization.SharedJsonMetadata]

            namespace App.Text {
                public enum RunStyle { Plain, Bold }
                public sealed record Run(string Text, RunStyle Style);
                public sealed record FormattedText(string Plain, IReadOnlyList<Run> Runs);
                public sealed record Unreached(string Name);
            }

            namespace App.Persistence {
                public sealed class NoteEntity {
                    public System.Guid Id { get; set; }
                    public string Body { get; set; } = "";
                }

                public sealed class NoteEntityConfiguration
                    : Microsoft.EntityFrameworkCore.IEntityTypeConfiguration<NoteEntity> {
                    public void Configure(object builder) { }
                }

                public sealed class AppDbContext : Microsoft.EntityFrameworkCore.DbContext {
                    public List<NoteEntity> Notes { get; set; } = new();
                }

                public sealed class Clock {
                    public System.DateTimeOffset Now() => System.DateTimeOffset.UtcNow;
                }
            }

            namespace App.Notes {
                [Elarion.Abstractions.Modules.AppModule("Notes")]
                public static class NotesModule;

                public sealed record Note(System.Guid Id, App.Text.FormattedText Body);

                [Operation("notes.write")]
                public sealed class WriteNote : IHandler<Note, Result<Note>> {
                    public ValueTask<Result<Note>> HandleAsync(Note request, CancellationToken ct) => default;
                }
            }

            namespace App.Comments {
                [Elarion.Abstractions.Modules.AppModule("Comments")]
                public static class CommentsModule;

                public sealed record Comment(App.Text.FormattedText Text, App.Text.RunStyle Emphasis);

                [Operation("comments.write")]
                public sealed class WriteComment : IHandler<Comment, Result<App.Text.FormattedText>> {
                    public ValueTask<Result<App.Text.FormattedText>> HandleAsync(Comment request, CancellationToken ct) => default;
                }
            }
            """;

        var result = Run(source + "\n" + EntityFrameworkStandIns, "App");

        DescribedTypes(Generated(result, "class ElarionSharedJsonMetadata")).Should().BeEquivalentTo(
            "global::App.Text.FormattedText", "global::App.Text.Run", "global::App.Text.RunStyle",
            "global::System.Collections.Generic.IReadOnlyList<global::App.Text.Run>", "string");
        DescribedTypes(Generated(result, "class NotesModuleElarionJsonMetadata")).Should()
            .BeEquivalentTo("global::App.Notes.Note", "global::System.Guid");
        DescribedTypes(Generated(result, "class CommentsModuleElarionJsonMetadata")).Should()
            .BeEquivalentTo("global::App.Comments.Comment");

        // Every shared type once across the assembly's metadata, not once per module.
        var described = result.GeneratedTrees.Select(tree => tree.GetText().ToString())
            .Where(text => text.Contains(": global::System.Text.Json.Serialization.JsonSerializerContext"))
            .SelectMany(DescribedTypes)
            .ToList();
        described.Where(name => name.StartsWith("global::App.Text.", StringComparison.Ordinal)).Should()
            .OnlyHaveUniqueItems();
        described.Should().NotContain(name =>
            name.Contains("Unreached") || name.Contains("Persistence") || name.Contains("ElarionSharedJsonMetadata"));
    }

    [Fact]
    public void ALibraryWithoutModules_LeavesOutTypesThatCannotBeContracts() {
        const string library =
            """
            using System.Collections.Generic;
            using System.Text.Json.Serialization;

            [assembly: Elarion.Abstractions.Serialization.SharedJsonMetadata]

            namespace Lib.Kernel {
                public sealed record Money(decimal Amount, string Currency);

                // An entity has data, and the library cannot know that no module reaches it: it stays a root.
                public sealed class InvoiceEntity {
                    public System.Guid Id { get; set; }
                    public Money Total { get; set; } = new(0, "EUR");
                }

                [JsonPolymorphic]
                [JsonDerivedType(typeof(Cash), "cash")]
                public abstract record Payment;

                public sealed record Cash(Money Amount) : Payment;

                public sealed class InvoiceConfiguration
                    : Microsoft.EntityFrameworkCore.IEntityTypeConfiguration<InvoiceEntity> {
                    public void Configure(object builder) { }
                }

                public sealed class KernelDbContext : Microsoft.EntityFrameworkCore.DbContext {
                    public List<InvoiceEntity> Invoices { get; set; } = new();
                }

                public sealed class RoundingService {
                    public decimal Round(decimal value) => value;
                }

                public sealed record Marker;

                [System.CodeDom.Compiler.GeneratedCode("tool", "1.0")]
                public sealed class GeneratedDto {
                    public int Value { get; set; }
                }
            }
            """;

        DescribedTypes(Generated(Run(library + "\n" + EntityFrameworkStandIns, "Lib.Kernel"),
                "class ElarionSharedJsonMetadata"))
            .Should().BeEquivalentTo(
                "global::Lib.Kernel.Cash", "global::Lib.Kernel.InvoiceEntity", "global::Lib.Kernel.Money",
                "global::Lib.Kernel.Payment", "decimal", "global::System.Guid", "string");
    }

    [Fact]
    public void AHandWrittenSharedContext_CoversTheTypesItLists() {
        const string library =
            """
            using System.Text.Json.Serialization;

            [assembly: Elarion.Abstractions.Serialization.SharedJsonContext(typeof(Lib.Formatting.FormattingJsonContext))]
            [assembly: Elarion.Abstractions.Serialization.SharedJsonContext(typeof(Lib.Formatting.HiddenJsonContext))]

            namespace Lib.Formatting {
                public sealed record Marked(string Text);

                public sealed record Plain(int Size);

                [JsonSerializable(typeof(Marked))]
                public sealed class FormattingJsonContext : JsonSerializerContext {
                    public FormattingJsonContext() : base(null) { }
                    public static FormattingJsonContext Default { get; } = new();
                    protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
                    public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;
                }

                // A module of another assembly cannot name it, so it covers nothing.
                [JsonSerializable(typeof(Plain))]
                internal sealed class HiddenJsonContext : JsonSerializerContext {
                    public HiddenJsonContext() : base(null) { }
                    public static HiddenJsonContext Default { get; } = new();
                    protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
                    public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;
                }
            }
            """;

        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Lib.Formatting;

            namespace Sample.Docs {
                [Elarion.Abstractions.Modules.AppModule("Docs")]
                public static class DocsModule;

                public sealed record Page(Marked Title, Plain Size);

                [Operation("docs.page")]
                public sealed class GetPage : IHandler<Page, Result<Page>> {
                    public ValueTask<Result<Page>> HandleAsync(Page request, CancellationToken ct) => default;
                }
            }
            """;

        var result = Run(source, "Sample.Docs", CompileWithGenerator(library, "Lib.Formatting"));

        DescribedTypes(Generated(result, "class DocsModuleElarionJsonMetadata")).Should().BeEquivalentTo(
            "global::Sample.Docs.Page", "global::Lib.Formatting.Plain", "int");
        var filler = Generated(result, "ConfigureElarionJson");
        filler.Should().Contain("global::Lib.Formatting.FormattingJsonContext.Default");
        filler.Should().NotContain("HiddenJsonContext");
    }

    [Fact]
    public void FiveModulesReachingTenSharedTypes_DescribeThemOnce() {
        // The measurement of ADR-0180: five modules, each a handler whose request reaches all ten types of a shared
        // formatted-text library, compiled once against the library without shared metadata and once with it.
        const string library =
            """
            using System.Collections.Generic;

            namespace Shared.Formatting {
                public enum Align { Left, Center, Right }
                public enum Weight { Normal, Bold }
                public sealed record Color(byte R, byte G, byte B);
                public sealed record Font(string Family, double Size, Weight Weight);
                public sealed record Style(Font Font, Color? Color, bool Italic);
                public sealed record Run(string Text, Style Style);
                public sealed record Link(string Href, IReadOnlyList<Run> Runs);
                public sealed record Line(IReadOnlyList<Run> Runs, Align Align);
                public sealed record Paragraph(IReadOnlyList<Line> Lines, IReadOnlyList<Link> Links);
                public sealed record FormattedText(IReadOnlyList<Paragraph> Paragraphs, string Plain);
            }
            """;

        var modules = string.Join("\n", Enumerable.Range(1, 5).Select(i =>
            $$"""
              namespace Sample.M{{i}} {
                  [Elarion.Abstractions.Modules.AppModule("M{{i}}")]
                  public static class M{{i}}Module;

                  public sealed record Note{{i}}(System.Guid Id, Shared.Formatting.FormattedText Body);

                  [Elarion.Abstractions.Operation("m{{i}}.save")]
                  public sealed class Save{{i}}
                      : Elarion.Abstractions.IHandler<Note{{i}}, Elarion.Abstractions.Result<Shared.Formatting.FormattedText>> {
                      public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result<Shared.Formatting.FormattedText>> HandleAsync(
                          Note{{i}} request, System.Threading.CancellationToken ct) => default;
                  }
              }
              """));

        var sharedLibrary = library.Replace(
            "namespace Shared.Formatting {",
            "[assembly: Elarion.Abstractions.Serialization.SharedJsonMetadata]\nnamespace Shared.Formatting {");
        var before = Measure(Run(modules, "App", CompileWithGenerator(library, "Shared.Formatting")));
        var after = Measure(Run(modules, "App", CompileWithGenerator(sharedLibrary, "Shared.Formatting")));
        var shared = Measure(Run(sharedLibrary, "Shared.Formatting"));

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"before: modules {before}; after: modules {after}, shared {shared}");
        var unsharedImage = Image(library, "Shared.Formatting");
        var sharedImage = Image(sharedLibrary, "Shared.Formatting");
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"images: library {unsharedImage.Length} -> {sharedImage.Length} bytes; modules "
            + $"{Image(modules, "App", MetadataReference.CreateFromImage(unsharedImage)).Length} -> "
            + $"{Image(modules, "App", MetadataReference.CreateFromImage(sharedImage)).Length} bytes");
        // Its request, the Guid, the ten shared types, four lists of them and four primitives.
        before.Types.Should().Be(5 * 20);
        after.Types.Should().Be(5 * 2, "each module describes its request and the Guid");
        shared.Types.Should().Be(18);
        (after.Characters + shared.Characters).Should().BeLessThan(before.Characters / 3);
    }

    private sealed record Size(int Types, int Lines, int Characters) {
        public override string ToString() => $"{Types} types, {Lines} lines, {Characters} characters";
    }

    private static Size Measure(GeneratorDriverRunResult result) {
        var classes = result.GeneratedTrees.Select(tree => tree.GetText().ToString())
            .Where(text => text.Contains(": global::System.Text.Json.Serialization.JsonSerializerContext"))
            .ToList();
        return new Size(
            classes.Sum(text => DescribedTypes(text).Count),
            classes.Sum(text => text.Split('\n').Length),
            classes.Sum(text => text.Length));
    }

    [Fact]
    public void Generator_ReusesTheSharedMetadata_AfterIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ModuleDefaultServicesGenerator(), SharedSource, "ModuleDefaultsJsonMetadata");
    }

    /// <summary>The types a generated metadata class answers for, as its <c>GetTypeInfo</c> lists them.</summary>
    internal static IReadOnlyList<string> DescribedTypes(string generated) =>
        TypeCheck().Matches(generated).Select(match => match.Groups[1].Value).ToList();

    // A type check that returns the type's metadata, not one of the member-initializer lookup.
    [GeneratedRegex(@"if \(type == typeof\((.+)\)\)\s+return Create_")]
    private static partial Regex TypeCheck();

    internal static string Generated(GeneratorDriverRunResult result, string marker) =>
        result.GeneratedTrees.Select(tree => tree.GetText().ToString()).Single(text => text.Contains(marker));

    internal static GeneratorDriverRunResult Run(
        string source, string assemblyName, params MetadataReference[] references) =>
        Run(source, assemblyName, out _, references);

    internal static GeneratorDriverRunResult Run(
        string source, string assemblyName, out Compilation output, params MetadataReference[] references) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            References().Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var driver = CSharpGeneratorDriver.Create(new ModuleDefaultServicesGenerator())
            .WithUpdatedParseOptions(parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out output, out var diagnostics);

        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return driver.GetRunResult();
    }

    /// <summary>The assembly <paramref name="source"/> compiles to, with what the generator adds, as a reference.</summary>
    internal static MetadataReference CompileWithGenerator(string source, string assemblyName) =>
        MetadataReference.CreateFromImage(Image(source, assemblyName));

    internal static byte[] Image(string source, string assemblyName, params MetadataReference[] references) {
        Run(source, assemblyName, out var output, references);
        using var image = new MemoryStream();
        var emitted = output.Emit(image);
        emitted.Success.Should().BeTrue(string.Join("\n", emitted.Diagnostics));
        return image.ToArray();
    }

    internal static IEnumerable<MetadataReference> References() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Select(path => SharedMetadataReferences.FromFile(path));
}
