using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions.Serialization;
using Xunit;

namespace Elarion.Tests.Serialization;

/// <summary>
/// Spec 0161, FR-016: what a log and a stored error say of a payload this build cannot read has nothing of the payload.
/// </summary>
public sealed class UnreadablePayloadExceptionTests {
    private const string Type = "Elarion.Tests.Serialization.UnreadablePayloadExceptionTests+Order";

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
    public void Spec0161_FR016_TheTypeAndTheMember_AndNothingOfTheContent(string stored, string? expected) {
        var unreadable = Read(stored, typeof(Order));

        if (expected is null) {
            unreadable.Should().BeNull("this build reads it");
            return;
        }

        unreadable!.Message.Should().Be(string.Format(expected, Type));
        // What a logger prints of it.
        unreadable.ToString().Should().NotContain("secret").And.Contain("System.Text.Json.JsonException:").And.Contain("   at System.Text.Json.");
    }

    [Fact]
    public void Spec0161_FR016_ATypeThatRefusesAValue_SaysWhatItThrewAndWhere_AndNotTheValue() {
        var unreadable = Read("""{"value":"secret"}""", typeof(Address))!;

        unreadable.Message.Should().Be($"Cannot be read as '{Type.Replace("Order", "Address")}', which throws System.ArgumentException.");
        unreadable.ToString().Should().Contain("Address..ctor").And.NotContain("secret");
        unreadable.InnerException.Should().BeNull("a logger prints it too");
    }

    [Fact]
    public void Spec0161_FR016_AnotherException_IsNamedByNeitherItsMessageNorItsPath() {
        Of(new InvalidOperationException("secret"), typeof(Order)).Should()
            .Be($"Cannot be read as '{Type}', which throws System.InvalidOperationException.");
        Of(new JsonException("secret", "$.secret[", null, null), typeof(Order)).Should().Be($"Cannot be read as '{Type}'.");
        Of(new JsonException("secret", "$.id", null, null), null).Should().Be("What is stored cannot be read by this build.");
        // A layer may wrap it.
        Of(new InvalidOperationException("secret", new JsonException("secret", "$.id", null, null)), typeof(Order))
            .Should().Be($"Cannot be read as '{Type}' at '$.id'.");
        // One that says it already is answered as it is.
        Of(new UnreadablePayloadException("The journal has no such entry."), typeof(Order)).Should().Be("The journal has no such entry.");

        static string Of(Exception cause, Type? type) => UnreadablePayloadException.Of(cause, type, Json).Message;
    }

    private static UnreadablePayloadException? Read(string stored, Type type) {
        try {
            JsonSerializer.Deserialize(stored, Json.GetTypeInfo(type));
            return null;
        }
        catch (Exception ex) {
            return UnreadablePayloadException.Of(ex, type, Json);
        }
    }

    private sealed record Address {
        public Address(string value) {
            Value = value.Contains('@') ? value : throw new ArgumentException($"'{value}' is no address.");
        }

        public string Value { get; }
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
