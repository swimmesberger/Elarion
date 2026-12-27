using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Tests.Infrastructure;

namespace Elarion.Tests.Devices;

/// <summary>One exchange of <c>tests/device-protocol/vectors.json</c>.</summary>
internal sealed record DeviceVector(string Name, bool OverALink, bool IsAnonymous, IReadOnlyList<DeviceVectorStep> Steps);

/// <summary>A message of one side, or something that happens on the server.</summary>
internal sealed record DeviceVectorStep {
    public string? From { get; init; }

    public JsonNode? Message { get; init; }

    public string? When { get; init; }

    public string? Name { get; init; }

    public JsonNode? Arguments { get; init; }

    public string? Text { get; init; }
}

/// <summary>The test vectors of the device protocol, which the tests of the server and of the client both play.</summary>
internal static class DeviceVectors {
    public static IReadOnlyList<DeviceVector> Load() {
        var file = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "device-protocol", "vectors.json")))!;
        return [
            .. file["vectors"]!.AsArray().Select(static vector => new DeviceVector(vector!["name"]!.GetValue<string>(),
                vector["way"]!.GetValue<string>() == "link", vector["anonymous"]?.GetValue<bool>() ?? false, [
                    .. vector["steps"]!.AsArray().Select(static step => new DeviceVectorStep {
                        From = step!["from"]?.GetValue<string>(), Message = step["message"], When = step["when"]?.GetValue<string>(),
                        Name = step["name"]?.GetValue<string>(), Arguments = step["arguments"], Text = step["text"]?.GetValue<string>()
                    })
                ]))
        ];
    }

    /// <summary>The message with what the placeholders stand for.</summary>
    public static string Fill(JsonNode message, IReadOnlyDictionary<string, string> known) {
        // Not ToJsonString() alone: it writes < and > as escapes.
        return known.Aggregate(message.ToJsonString(new JsonSerializerOptions {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }), static (text, placeholder) => text.Replace(placeholder.Key, placeholder.Value));
    }

    /// <summary>Fails when <paramref name="actual"/> is not what the vector says.</summary>
    public static void Check(JsonNode expected, JsonNode? actual, IReadOnlyDictionary<string, string> known) {
        var filled = JsonNode.Parse(Fill(expected, known))!;
        actual.Should().NotBeNull();
        Copy(filled, actual!);
        JsonNode.DeepEquals(filled, actual).Should().BeTrue($"{actual!.ToJsonString()} should be {filled.ToJsonString()}");
    }

    // What nobody can know before is taken from the message, when it has the right type.
    private static void Copy(JsonNode expected, JsonNode actual) {
        if (expected is not JsonObject members || actual is not JsonObject others) return;
        foreach (var (name, value) in members.ToArray()) {
            if (others[name] is not { } other || value is null) continue;
            var text = value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
            if ((text == "<time>" && other.GetValueKind() == JsonValueKind.Number)
                || (text == "<text>" && other.GetValueKind() == JsonValueKind.String))
                members[name] = other.DeepClone();
            else Copy(value, other);
        }
    }
}
