using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Serialization;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Serialization;

/// <summary>
/// The metadata Elarion's generator writes for a module's contract types (ADR-0149, stage two) against the metadata
/// System.Text.Json's generator writes for the same types: the same JSON written and read, the same errors, and the same
/// contract (property order, names, requiredness, nullability, attribute providers, constructor parameters), which the
/// schema export and the canonical options' modifiers read. The types live in this assembly, where System.Text.Json's
/// generator runs (<see cref="ParityJsonContext"/>); a module compiled at test time takes them as handler contracts, so
/// <see cref="ModuleDefaultServicesGenerator"/> describes them.
/// </summary>
public sealed class GeneratedJsonMetadataParityTests {
    private static readonly Lazy<IJsonTypeInfoResolver> Generated = new(CompileModuleMetadata);

    public static TheoryData<string, object> Values => new() {
        {
            "positional",
            new ParityPositional(
                Guid.Parse("0199a1c4-0000-7000-8000-000000000001"), "Ada", null, new DateOnly(2026, 12, 7),
                ParityKind.Sent, [new ParityLine("A-1", 19.99m, 2), new ParityLine("B-2", 5m, null)], [3, 1],
                new Dictionary<string, int> { ["x"] = 1 }, ParityColor.Green,
                new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.FromHours(1)))
        },
        {
            "members",
            new ParityMembers {
                Name = "n", Other = "o", Hidden = "h", First = "f", Lenient = 4, Must = 7,
                Lines = [new ParityLine("C", 1m, 1)], Tags = ["a"],
                Map = new Dictionary<Guid, long> { [Guid.Empty] = 9 },
                ByColor = new Dictionary<ParityColor, int> { [ParityColor.Green] = 2 }, Raw = JsonDocument.Parse("{\"k\":[1]}").RootElement,
                Blob = [1, 2, 3], MaybeKind = ParityKind.Draft, Temperature = new ParityTemperature(21.5),
            }
        },
        {
            "drawing",
            new ParityDrawing([new ParityCircle(2), new ParitySquare(3) { Label = "sq" }], new ParityCircle(1))
        },
        { "derived", new ParityDerived(4, "four") { Note = "base" } },
        { "constructor", new ParityConstructed(5) },
        { "numbers", new ParityNumbered(6, 7) },
        {
            "offset page",
            new OffsetPage<ParityLine> {
                Items = [new ParityLine("A-1", 19.99m, 2)], Page = 3, Size = 25, Total = 51, HasPrevious = true,
            }
        },
        {
            "keyset page",
            new Page<ParityLine> { Items = [new ParityLine("B-2", 5m, null)], StartCursor = "s", EndCursor = "e", HasNext = true }
        },
        {
            "generic",
            new ParityBatch<ParityLine, int> {
                First = new ParityLine("C-3", 1m, 1), Marker = 8, All = [new ParityLine("D-4", 2m, 2)],
                ByKey = new Dictionary<string, ParityLine> { ["d"] = new ParityLine("D-4", 2m, 2) }, Note = "n",
                Inner = new ParityBatch<ParityLine, int>.Part { Value = new ParityLine("E-5", 3m, 3), Size = 4 },
            }
        },
        { "generic positional", new ParityPair<string, ParityLine>("left", new ParityLine("F-6", 4m, null)) },
        { "generic base", new ParityLineAnswer { Value = new ParityLine("G-7", 5m, 1), Comment = "c" } },
    };

    [Theory]
    [MemberData(nameof(Values))]
    public void WritesAndReadsWhatSystemTextJsonWrites(string name, object value) {
        var expected = new JsonSerializerOptions(Canonical) { TypeInfoResolver = ParityJsonContext.Default };
        var actual = new JsonSerializerOptions(Canonical) { TypeInfoResolver = Generated.Value };
        var type = value.GetType();

        var json = JsonSerializer.Serialize(value, type, expected);
        JsonSerializer.Serialize(value, type, actual).Should().Be(json, name);

        // Read back with the generated metadata, the value writes as it did.
        var read = JsonSerializer.Deserialize(json, type, actual);
        JsonSerializer.Serialize(read, type, expected).Should().Be(json, name);
    }

    [Theory]
    [InlineData(typeof(ParityPositional))]
    [InlineData(typeof(ParityMembers))]
    [InlineData(typeof(ParityDrawing))]
    [InlineData(typeof(ParityShape))]
    [InlineData(typeof(ParityDerived))]
    [InlineData(typeof(ParityConstructed))]
    [InlineData(typeof(ParityNumbered))]
    [InlineData(typeof(OffsetPage<ParityLine>))]
    [InlineData(typeof(Page<ParityLine>))]
    [InlineData(typeof(ParityBatch<ParityLine, int>))]
    [InlineData(typeof(ParityBatch<ParityLine, int>.Part))]
    [InlineData(typeof(ParityPair<string, ParityLine>))]
    [InlineData(typeof(ParityLineAnswer))]
    public void DescribesTheContractSystemTextJsonDescribes(Type type) {
        var expected = new JsonSerializerOptions(Canonical) { TypeInfoResolver = ParityJsonContext.Default }
            .GetTypeInfo(type);
        var actual = new JsonSerializerOptions(Canonical) { TypeInfoResolver = Generated.Value }.GetTypeInfo(type);

        actual.Kind.Should().Be(expected.Kind);
        actual.NumberHandling.Should().Be(expected.NumberHandling);
        (actual.CreateObject is null).Should().Be(expected.CreateObject is null);
        (actual.PolymorphismOptions?.DerivedTypes.Count).Should().Be(expected.PolymorphismOptions?.DerivedTypes.Count);
        actual.Properties.Select(Describe).Should().Equal(expected.Properties.Select(Describe));
    }

    [Theory]
    [InlineData("""{"lenient":1,"must":2}""")]
    [InlineData("""{"name":null,"must":2}""")]
    [InlineData("""{"name":"n"}""")]
    public void RefusesWhatSystemTextJsonRefuses(string json) {
        var expected = new JsonSerializerOptions(Canonical) { TypeInfoResolver = ParityJsonContext.Default };
        var actual = new JsonSerializerOptions(Canonical) { TypeInfoResolver = Generated.Value };

        var refused = () => JsonSerializer.Deserialize<ParityMembers>(json, expected);
        refused.Should().Throw<JsonException>();
        var generated = () => JsonSerializer.Deserialize<ParityMembers>(json, actual);
        generated.Should().Throw<JsonException>();
    }

    [Fact]
    public void ReadsEveryMemberOfAPage() {
        var options = new JsonSerializerOptions(Canonical) { TypeInfoResolver = Generated.Value };

        var page = JsonSerializer.Deserialize<OffsetPage<ParityLine>>(
            """{"items":[{"sku":"A","amount":1,"quantity":null}],"page":2,"size":10,"total":11,"hasNext":true,"hasPrevious":true}""",
            options);

        page.Should().BeEquivalentTo(new OffsetPage<ParityLine> {
            Items = [new ParityLine("A", 1m, null)], Page = 2, Size = 10, Total = 11, HasNext = true, HasPrevious = true,
        });
        var incomplete = () => JsonSerializer.Deserialize<OffsetPage<ParityLine>>("""{"items":[],"page":1}""", options);
        incomplete.Should().Throw<JsonException>();
    }

    [Fact]
    public void TheModulesRegistration_ComposesTheGeneratedMetadata_IntoTheCanonicalOptions() {
        var services = new ServiceCollection();
        var assembly = Generated.Value.GetType().Assembly;
        assembly.GetType("Sample.Parity.ParityModuleElarionModuleServices")!
            .GetMethod("ConfigureDefaultServices", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);

        var serialization = services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>();

        // The canonical options refuse an undeclared enum value (WireEnums) on the generated metadata as well.
        var info = serialization.GetTypeInfo<ParityPositional>();
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(
            new ParityPositional(Guid.Empty, "n", null, default, ParityKind.Draft, [], [], [], ParityColor.Red, null),
            info))!;
        JsonSerializer.Deserialize(node.ToJsonString(), info).Should().NotBeNull();
        node["kind"] = 99;
        var undeclared = () => JsonSerializer.Deserialize(node.ToJsonString(), info);
        undeclared.Should().Throw<JsonException>();
    }

    // The settings the canonical options set (ADR-0023), without Elarion's modifiers, which wrap any resolver alike.
    private static readonly JsonSerializerOptions Canonical = new(JsonSerializerDefaults.Web) {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private static string Describe(JsonPropertyInfo property) {
        var attributes = property.AttributeProvider?.GetCustomAttributes(inherit: false).Length ?? -1;
        var parameter = property.AssociatedParameter is { } p
            ? $"{p.Name}:{p.Position}:{p.HasDefaultValue}:{p.DefaultValue}:{p.IsNullable}:{p.IsMemberInitializer}:"
              + (p.AttributeProvider is null ? "-" : "attrs")
            : "none";
        return $"{property.Name}|{property.PropertyType.Name}|order={property.Order}|required={property.IsRequired}"
               + $"|get={property.Get is not null}|set={property.Set is not null}|getNull={property.IsGetNullable}"
               + $"|setNull={property.IsSetNullable}|number={property.NumberHandling}|attrs={attributes}"
               + $"|converter={property.CustomConverter?.GetType().Name}|param={parameter}";
    }

    private static IJsonTypeInfoResolver CompileModuleMetadata() {
        // The module's handlers take and return the parity types; the generator describes everything they reach.
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Paging;
            using Elarion.Tests.Serialization;

            namespace Sample.Parity {
                [Elarion.Abstractions.Modules.AppModule("Parity")]
                public static class ParityModule;

                [Operation("parity.positional")]
                public sealed class Positional : IHandler<ParityMembers, Result<ParityPositional>> {
                    public ValueTask<Result<ParityPositional>> HandleAsync(ParityMembers r, CancellationToken ct) => default;
                }

                [Operation("parity.drawing")]
                public sealed class Drawing : IHandler<ParityDrawing, Result<ParityDerived>> {
                    public ValueTask<Result<ParityDerived>> HandleAsync(ParityDrawing r, CancellationToken ct) => default;
                }

                [Operation("parity.constructed")]
                public sealed class Constructed : IHandler<ParityConstructed, Result<ParityNumbered>> {
                    public ValueTask<Result<ParityNumbered>> HandleAsync(ParityConstructed r, CancellationToken ct) => default;
                }

                [Operation("parity.offset")]
                public sealed class Offset : IHandler<ParityPair<string, ParityLine>, Result<OffsetPage<ParityLine>>> {
                    public ValueTask<Result<OffsetPage<ParityLine>>> HandleAsync(ParityPair<string, ParityLine> r, CancellationToken ct) => default;
                }

                [Operation("parity.answer")]
                public sealed class Answer : IHandler<ParityLineAnswer, Result> {
                    public ValueTask<Result> HandleAsync(ParityLineAnswer r, CancellationToken ct) => default;
                }

                [Operation("parity.keyset")]
                public sealed class Keyset : IHandler<ParityBatch<ParityLine, int>, Result<Page<ParityLine>>> {
                    public ValueTask<Result<Page<ParityLine>>> HandleAsync(ParityBatch<ParityLine, int> r, CancellationToken ct) => default;
                }
            }
            """;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "GeneratedJsonMetadataParityTests.Dynamic",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CSharpGeneratorDriver.Create(new ModuleDefaultServicesGenerator())
            .WithUpdatedParseOptions(parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        using var image = new MemoryStream();
        var emitted = output.Emit(image);
        emitted.Success.Should().BeTrue(
            string.Join("\n", emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

        var metadata = Assembly.Load(image.ToArray()).GetType("Sample.Parity.ParityModuleElarionJsonMetadata");
        metadata.Should().NotBeNull("every parity type has a shape the generator describes");
        return (IJsonTypeInfoResolver)metadata!.GetProperty("Default", BindingFlags.Public | BindingFlags.Static)!
            .GetValue(null)!;
    }
}

#pragma warning disable CS1591 // The parity types are test data.

public enum ParityKind { Draft, Sent }

[JsonConverter(typeof(JsonStringEnumConverter<ParityColor>))]
public enum ParityColor { Red, Green }

public sealed record ParityLine([property: MaxLength(8)] string Sku, decimal Amount, int? Quantity);

public sealed record ParityPositional(
    Guid Id,
    string Name,
    string? Note,
    DateOnly Due,
    ParityKind Kind,
    IReadOnlyList<ParityLine> Lines,
    int[] Scores,
    Dictionary<string, int> Counts,
    ParityColor Color,
    DateTimeOffset? At);

public sealed class ParityTemperatureConverter : JsonConverter<ParityTemperature> {
    public override ParityTemperature Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(reader.GetDouble());

    public override void Write(Utf8JsonWriter writer, ParityTemperature value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value.Celsius);
}

[JsonConverter(typeof(ParityTemperatureConverter))]
public sealed record ParityTemperature(double Celsius);

public sealed class ParityMembers {
    [Required] public required string Name { get; init; }

    public int Count { get; init; } = 5;

    [JsonPropertyName("x")] public string? Other { get; set; }

    [JsonIgnore] public string? Hidden { get; set; }

    [JsonPropertyOrder(-1)] public string? First { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Maybe { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public int Lenient { get; set; }

    [JsonRequired] public int Must { get; set; }

    public int Computed => Count * 2;

    public List<ParityLine>? Lines { get; set; }

    public HashSet<string> Tags { get; init; } = [];

    public IReadOnlyDictionary<Guid, long>? Map { get; set; }

    // A key whose enum names its converter (written by name): System.Text.Json writes and reads it as a property name.
    public IReadOnlyDictionary<ParityColor, int>? ByColor { get; set; }

    public object? Anything { get; set; }

    public JsonElement? Raw { get; set; }

    public byte[]? Blob { get; set; }

    public ParityKind? MaybeKind { get; set; }

    public ParityTemperature? Temperature { get; set; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$shape")]
[JsonDerivedType(typeof(ParityCircle), "circle")]
[JsonDerivedType(typeof(ParitySquare), "square")]
public abstract record ParityShape;

public sealed record ParityCircle(double Radius) : ParityShape;

public sealed record ParitySquare(double Side) : ParityShape {
    public string? Label { get; init; }
}

public sealed record ParityDrawing(IReadOnlyList<ParityShape> Shapes, ParityShape Main);

public record ParityBase(int Id) {
    public string? Note { get; init; }
}

public sealed record ParityDerived(int Id, string Name) : ParityBase(Id);

public sealed class ParityConstructed {
    public ParityConstructed() {
    }

    [JsonConstructor]
    public ParityConstructed(int x, string? y = "d", ParityKind kind = ParityKind.Sent, long big = 3) {
        X = x;
        Y = y;
        Kind = kind;
        Big = big;
    }

    public int X { get; }

    public string? Y { get; }

    public ParityKind Kind { get; }

    public long Big { get; }
}

[JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
public sealed record ParityNumbered(int N, long M);

public sealed record ParityBatch<TItem, TMarker> where TItem : class, IEquatable<TItem> where TMarker : struct {
    public required TItem First { get; init; }

    public TMarker? Marker { get; init; }

    public IReadOnlyList<TItem> All { get; init; } = [];

    public Dictionary<string, TItem>? ByKey { get; init; }

    public string? Note { get; set; }

    public Part? Inner { get; init; }

    public sealed record Part {
        public required TItem Value { get; init; }

        public int Size { get; init; }
    }
}

public sealed record ParityPair<TLeft, TRight>(TLeft Left, TRight Right) where TLeft : notnull;

public abstract record ParityAnswer<T> {
    public required T Value { get; init; }
}

public sealed record ParityLineAnswer : ParityAnswer<ParityLine> {
    public string? Comment { get; init; }
}

/// <summary>System.Text.Json's metadata for the parity types: the reference the generated metadata is held to.</summary>
[JsonSerializable(typeof(ParityPositional))]
[JsonSerializable(typeof(ParityMembers))]
[JsonSerializable(typeof(ParityDrawing))]
[JsonSerializable(typeof(ParityDerived))]
[JsonSerializable(typeof(ParityConstructed))]
[JsonSerializable(typeof(ParityNumbered))]
[JsonSerializable(typeof(OffsetPage<ParityLine>))]
[JsonSerializable(typeof(Page<ParityLine>))]
[JsonSerializable(typeof(ParityBatch<ParityLine, int>))]
[JsonSerializable(typeof(ParityPair<string, ParityLine>))]
[JsonSerializable(typeof(ParityLineAnswer))]
public sealed partial class ParityJsonContext : JsonSerializerContext;
