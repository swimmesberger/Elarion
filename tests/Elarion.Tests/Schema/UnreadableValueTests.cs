using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Migrations;
using Xunit;

namespace Elarion.Tests.Schema;

/// <summary>Spec 0161, FR-028: what <c>contracts check</c> says of a value it cannot read has nothing of the value.</summary>
public sealed class UnreadableValueTests {
    private const string Type = "Elarion.Tests.Schema.UnreadableValueTests+Order";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    [Theory]
    [InlineData("""{"id":"secret"}""", "Cannot be read as '{0}' at '$.id'.")]
    [InlineData("""{"id":1,"lines":[{"amount":1},{"amount":"secret"}]}""", "Cannot be read as '{0}' at '$.lines[].amount'.")]
    [InlineData("""{"id":1,"byCustomer":{"secret":{"amount":"secret"}}}""", "Cannot be read as '{0}' at '$.byCustomer.*.amount'.")]
    [InlineData("""{"id":1,"byCustomer":{"it's a secret.id":{"amount":"secret"}}}""", "Cannot be read as '{0}' at '$.byCustomer.*.amount'.")]
    [InlineData("""{"id":1,"state":"secret"}""", "Cannot be read as '{0}' at '$.state'.")]
    [InlineData("""{"id":1,"shape":{"$type":"circle","radius":"secret"}}""", "Cannot be read as '{0}' at '$.shape.radius'.")]
    [InlineData("""{"id":1,"shape":{"$type":"secret"}}""", "Cannot be read as '{0}' at '$.shape'.")]
    [InlineData("""{"secret":"id"}""", "Cannot be read as '{0}', because it lacks 'id'.")]
    [InlineData("""{"id":1,"lines":[{"secret":2}]}""", "Cannot be read as '{0}' at '$.lines[]', because it lacks 'amount'.")]
    [InlineData("""secret""", "Cannot be read as '{0}'.")]
    [InlineData("""{"id":1,"secret":{""", "Cannot be read as '{0}'.")]
    [InlineData("null", null)]
    public void Spec0161_FR028_TheTypeAndTheMember_AndNothingOfTheContent(string stored, string? expected) {
        var read = () => JsonSerializer.Deserialize(stored, Json.GetTypeInfo(typeof(Order)));

        if (expected is null) {
            read.Should().NotThrow("this build reads it");
            return;
        }

        var text = UnreadableValue.Describe(read.Should().Throw<JsonException>().Which, typeof(Order), Json);
        text.Should().Be(string.Format(expected, Type));
        text.Should().NotContain("secret");
    }

    [Fact]
    public void Spec0161_FR028_AnotherException_IsNamedByNeitherItsMessageNorItsPath() {
        UnreadableValue.Describe(new InvalidOperationException("secret"), typeof(Order), Json).Should().Be($"Cannot be read as '{Type}'.");
        UnreadableValue.Describe(new JsonException("secret", "$.secret[", null, null), typeof(Order), Json).Should().Be($"Cannot be read as '{Type}'.");
        UnreadableValue.Describe(new JsonException("secret", "$.id", null, null), null, Json).Should().Be("What is stored cannot be read by this build.");
        // A layer may wrap it.
        UnreadableValue.Describe(new InvalidOperationException("secret", new JsonException("secret", "$.id", null, null)), typeof(Order), Json)
            .Should().Be($"Cannot be read as '{Type}' at '$.id'.");
    }

    private sealed record Order {
        public required int Id { get; init; }
        public IReadOnlyList<Line> Lines { get; init; } = [];
        public Dictionary<string, Line?> ByCustomer { get; init; } = [];
        public State? State { get; init; }
        public Shape? Shape { get; init; }
    }

    private sealed record Line {
        public required decimal Amount { get; init; }
    }

    [JsonConverter(typeof(JsonStringEnumConverter<State>))]
    private enum State {
        New
    }

    [JsonDerivedType(typeof(Circle), "circle")]
    private abstract record Shape;

    private sealed record Circle(double Radius) : Shape;
}
