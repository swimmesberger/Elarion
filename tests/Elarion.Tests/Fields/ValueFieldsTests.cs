using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Validation;
using Elarion.Fields;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Fields;

/// <summary>Spec 0163, FR-012 to FR-015: what a form asks for follows from the type and its declaration.</summary>
public sealed class ValueFieldsTests {
    private static readonly IElarionJsonSerialization Json = new ServiceCollection()
        .ConfigureElarionJson(static json => json.TypeInfoResolvers.Add(ValueFieldsJsonContext.Default))
        .BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>();

    [Theory]
    [InlineData(typeof(string), ValueFieldKind.Text)]
    [InlineData(typeof(Guid), ValueFieldKind.Text)]
    [InlineData(typeof(Uri), ValueFieldKind.Text)]
    [InlineData(typeof(int), ValueFieldKind.Integer)]
    [InlineData(typeof(long?), ValueFieldKind.Integer)]
    [InlineData(typeof(decimal), ValueFieldKind.Decimal)]
    [InlineData(typeof(double), ValueFieldKind.Decimal)]
    [InlineData(typeof(bool), ValueFieldKind.Boolean)]
    [InlineData(typeof(DateOnly), ValueFieldKind.Date)]
    [InlineData(typeof(TimeOnly), ValueFieldKind.Time)]
    [InlineData(typeof(DateTimeOffset), ValueFieldKind.DateTime)]
    [InlineData(typeof(TimeSpan), ValueFieldKind.Duration)]
    [InlineData(typeof(FieldMode), ValueFieldKind.Choice)]
    [InlineData(typeof(FieldParts), ValueFieldKind.Json)]
    [InlineData(typeof(string[]), ValueFieldKind.Json)]
    [InlineData(typeof(Dictionary<string, int>), ValueFieldKind.Json)]
    [InlineData(typeof(FieldRecord), ValueFieldKind.Record)]
    public void TheKind_FollowsFromTheType(Type type, ValueFieldKind kind) {
        ValueFields.Describe(type, Json).Kind.Should().Be(kind);
    }

    [Fact]
    public void AValueMustBeGiven_WhereTheDeclarationTakesNoNull() {
        ValueFields.Describe(typeof(string), Json, isNullable: false).IsRequired.Should().BeTrue();
        ValueFields.Describe(typeof(string), Json, isNullable: true).IsRequired.Should().BeFalse();
        ValueFields.Describe(typeof(int?), Json, isNullable: false).IsRequired.Should().BeFalse("the type takes null by itself");
        ValueFields.Describe(typeof(string), Json, [new RequiredAttribute()])
            .Should().Match<ValueField>(static field => field.IsRequired && field.MinLength == 1);
    }

    [Fact]
    public void TheLimits_AreTheStandardAttributes() {
        ValueFields.Describe(typeof(int), Json, [new RangeAttribute(0, 20) { MaximumIsExclusive = true }])
            .Should().BeEquivalentTo(new { Minimum = "0", Maximum = "20", MinimumIsExclusive = false, MaximumIsExclusive = true });
        ValueFields.Describe(typeof(string), Json, [new StringLengthAttribute(80) { MinimumLength = 2 }, new RegularExpressionAttribute("[a-z]+")])
            .Should().BeEquivalentTo(new { MinLength = 2, MaxLength = 80, Pattern = "[a-z]+" });
        ValueFields.Describe(typeof(string[]), Json, [new LengthAttribute(1, 3)]).Should().BeEquivalentTo(new { MinLength = 1, MaxLength = 3 });
        ValueFields.Describe(typeof(string[]), Json, [new MinLengthAttribute(1), new MaxLengthAttribute(3)])
            .Should().BeEquivalentTo(new { MinLength = 1, MaxLength = 3 });
    }

    [Fact]
    public void DecimalBounds_AndPlaces_AreThoseOfElarionsAttributes() {
        var range = new DecimalRangeAttribute(typeof(FieldBounds), nameof(FieldBounds.Lowest), nameof(FieldBounds.Highest));

        ValueFields.Describe(typeof(decimal), Json, [range, new MaxDecimalPlacesAttribute(2)])
            .Should().BeEquivalentTo(new { Minimum = "0.05", Maximum = "999.9", MaxDecimalPlaces = 2 });
    }

    [Fact]
    public void ABound_ReadsTheSame_BeforeAndAfterTheAttributeWasUsed() {
        var range = new RangeAttribute(typeof(DateOnly), "2026-01-01", "2026-12-31") { ParseLimitsInInvariantCulture = true };
        var before = ValueFields.Describe(typeof(DateOnly), Json, [range]);
        range.IsValid(new DateOnly(2026, 6, 1)).Should().BeTrue();

        ValueFields.Describe(typeof(DateOnly), Json, [range]).Should().BeEquivalentTo(before);
        before.Maximum.Should().Be("2026-12-31");
    }

    [Fact]
    public void Choices_AreWrittenAsTheJsonOptionsWriteThem() {
        Choices(ValueFields.Describe(typeof(FieldMode), Json)).Should().Equal(("Off", "\"Off\""), ("On", "\"switched-on\""));
        Choices(ValueFields.Describe(typeof(int), Json, [new AllowedValuesAttribute(1, 2)])).Should().Equal(("1", "1"), ("2", "2"));
        ValueFields.Describe(typeof(string), Json).Choices.Should().BeNull();

        static IEnumerable<(string, string)> Choices(ValueShape field) {
            field.Kind.Should().Be(ValueFieldKind.Choice);
            return field.Choices!.Select(static choice => (choice.Name, choice.Value.GetRawText()));
        }
    }

    [Fact]
    public void ARecord_HasAFieldPerMember_OneLevelDeep() {
        var members = ValueFields.Describe(typeof(FieldRecord), Json).Members!;

        members.Select(static member => (member.Name, member.Kind, member.IsRequired)).Should().Equal(
            ("host", ValueFieldKind.Text, true),
            ("port", ValueFieldKind.Integer, false),
            ("user_name", ValueFieldKind.Text, false),
            ("mode", ValueFieldKind.Choice, false),
            ("inner", ValueFieldKind.Json, true),
            ("tags", ValueFieldKind.Json, false));
        members[0].Should().BeEquivalentTo(new { Description = "The host's name.", MaxLength = 100 });
        members[1].Should().BeEquivalentTo(new { Minimum = "1", Maximum = "65535" });
        members[3].Choices.Should().HaveCount(2);
    }

    [Fact]
    public void AField_IsWrittenAndReadAsJson() {
        var field = ValueFields.Describe(typeof(FieldRecord), Json);

        var text = JsonSerializer.Serialize(field, ValueFieldsJsonContext.Default.ValueField);

        text.Should().Contain("\"kind\":\"Record\"").And.Contain("\"name\":\"user_name\"");
        JsonSerializer.Deserialize(text, ValueFieldsJsonContext.Default.ValueField).Should().BeEquivalentTo(field,
            static options => options.Excluding(static member => member.Path.EndsWith("Choices")));
    }
}

/// <summary>One name of its own on the wire.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FieldMode>))]
public enum FieldMode {
    /// <summary>Written by its name.</summary>
    Off,

    /// <summary>Written by a name of its own.</summary>
    [JsonStringEnumMemberName("switched-on")] On
}

/// <summary>Values that combine: no choice of one.</summary>
[Flags]
public enum FieldParts {
    /// <summary>None.</summary>
    None = 0,

    /// <summary>The first.</summary>
    First = 1,

    /// <summary>The second.</summary>
    Second = 2
}

internal static class FieldBounds {
    public const decimal Lowest = 0.05m;
    public const decimal Highest = 999.9m;
}

internal sealed record FieldInner(string Name);

internal sealed record FieldRecord(
    [property: Description("The host's name."), StringLength(100)] string Host,
    [property: Range(1, 65535)] int Port = 25,
    [property: JsonPropertyName("user_name")] string? User = null) {
    public FieldMode Mode { get; init; }

    public required FieldInner Inner { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];

    public string Address => $"{Host}:{Port}";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ValueField))]
[JsonSerializable(typeof(FieldRecord))]
[JsonSerializable(typeof(FieldParts))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Dictionary<string, int>))]
[JsonSerializable(typeof(int?))]
[JsonSerializable(typeof(long?))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(Uri))]
[JsonSerializable(typeof(DateOnly))]
[JsonSerializable(typeof(TimeOnly))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(TimeSpan))]
internal sealed partial class ValueFieldsJsonContext : JsonSerializerContext;
