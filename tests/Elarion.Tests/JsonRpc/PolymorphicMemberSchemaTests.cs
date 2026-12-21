using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.Schema;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.JsonRpc;

/// <summary>
/// Spec 0087, FR-021: a record declared polymorphic with a type discriminator reaches the schema as one object case per
/// derived type, each with the discriminator as a constant and required, so the generated client renders a union the
/// discriminator narrows. The exported document is the client generator's fixture
/// (<c>tests/polymorphic-member-schema.json</c> of that package), which its test generates the union from; this test
/// keeps the two in step.
/// </summary>
public sealed partial class PolymorphicMemberSchemaTests {
    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(TextValue), "text")]
    [JsonDerivedType(typeof(NumberValue), "number")]
    [JsonDerivedType(typeof(DateValue), "date")]
    public abstract record FieldValue;

    public sealed record TextValue(string Value) : FieldValue;

    public sealed record NumberValue(decimal Value) : FieldValue;

    public sealed record DateValue(DateOnly Value) : FieldValue;

    public sealed record SaveFieldValues(FieldValue Value, IReadOnlyList<FieldValue> Values);

    [JsonSerializable(typeof(SaveFieldValues))]
    [JsonSerializable(typeof(int))]
    private sealed partial class PolymorphicJsonContext : JsonSerializerContext;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachCase_IsAnObject_WithTheDiscriminatorAsARequiredConstant(bool reflection) {
        var properties = Export(reflection)["methods"]!["fields.save"]!["params"]!["properties"]!;

        foreach (var member in new[] { properties["value"]!, properties["values"]!["items"]! }) {
            member.AsObject().ContainsKey("oneOf").Should().BeFalse();
            var cases = member["anyOf"]!.AsArray();
            cases.Select(static c => c!["properties"]!["kind"]!["const"]!.GetValue<string>())
                .Should().Equal("text", "number", "date");
            foreach (var @case in cases) {
                @case!.AsObject().ContainsKey("$ref").Should().BeFalse();
                Names(@case["required"]).Should().Equal("kind", "value");
            }

            cases.Select(static c => c!["properties"]!["value"]!["type"]!.GetValue<string>())
                .Should().Equal("string", "number", "string");
            cases[2]!["properties"]!["value"]!["format"]!.GetValue<string>().Should().Be("date");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheExport_IsTheClientGeneratorsFixture(bool reflection) {
        var fixture = JsonNode.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "JsonRpc", "Fixtures", "polymorphic-member-schema.json")));
        var exported = Export(reflection);

        JsonNode.DeepEquals(exported, fixture).Should().BeTrue(
            "src/elarion-client-generator/tests/polymorphic-member-schema.json must be what the export writes:\n{0}",
            exported.ToJsonString());
    }

    private static JsonNode Export(bool reflection) {
        var services = new ServiceCollection();
        services.AddElarionJson();
        services.ConfigureElarionJson(o => {
            if (reflection) o.EnableReflectionFallback = true;
            else o.TypeInfoResolvers.Add(PolymorphicJsonContext.Default);
        });
        var options = services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>().Options;
        var dispatcher = new OperationDispatcher()
            .MapDelegate<SaveFieldValues, int>("fields.save", static (_, _, _) => default, OperationTransports.Rpc)
            .Freeze();
        return JsonNode.Parse(OperationSchemaExporter.Generate(dispatcher, options))!;
    }

    private static string[] Names(JsonNode? required) {
        return required?.AsArray().Select(static n => n!.GetValue<string>()).ToArray() ?? [];
    }
}
