using System.Text.Json;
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
/// ADR-0082 through a reference: System.Text.Json writes the schema of a member it reaches a second time — a type
/// nested twice in one graph, or a recursive type — as a <c>$ref</c> to the first one, a node without a <c>type</c> of
/// its own. The member is exactly as optional there as at its first occurrence, so the generated client types both the
/// same.
/// </summary>
public sealed partial class RepeatedMemberSchemaTests {
    public sealed record StepTipDto(string Text);

    public sealed record StepGuideDto(string Title, StepTipDto? Tip = null);

    public sealed record GuideDto(StepGuideDto First, StepGuideDto Second);

    public sealed record GuideRequest(StepGuideDto First, StepGuideDto Second);

    public sealed record TreeNode(string Name, TreeNode? Parent);

    public sealed record TreeRequest(TreeNode Node);

    [PresenceRequired]
    public sealed record TipPatch(StepTipDto? Tip);

    public sealed record PatchBatch(TipPatch First, TipPatch Second);

    [JsonSerializable(typeof(GuideDto))]
    [JsonSerializable(typeof(GuideRequest))]
    [JsonSerializable(typeof(TreeRequest))]
    [JsonSerializable(typeof(PatchBatch))]
    private sealed partial class RepeatedJsonContext : JsonSerializerContext;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANullableMemberReachedTwice_IsOptionalInBothPlaces(bool reflection) {
        var method = Export(reflection)["methods"]!["guides.get"]!;

        foreach (var direction in new[] { "params", "result" }) {
            var first = method[direction]!["properties"]!["first"]!;
            var second = method[direction]!["properties"]!["second"]!;

            // The second occurrence is a reference to the first, which admits null.
            second["properties"]!["tip"]!["$ref"]!.GetValue<string>().Should().Be("#/properties/first/properties/tip");
            first["properties"]!["tip"]!["type"]!.AsArray().Select(static t => t!.GetValue<string>())
                .Should().Contain("null");

            Names(first["required"]).Should().Equal("title");
            Names(second["required"]).Should().Equal("title");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARecursiveNullableMember_IsOptionalAtEveryDepth(bool reflection) {
        var node = Export(reflection)["methods"]!["trees.save"]!["params"]!["properties"]!["node"]!;
        var parent = node["properties"]!["parent"]!;

        parent["properties"]!["parent"]!["$ref"].Should().NotBeNull();
        Names(node["required"]).Should().Equal("name");
        Names(parent["required"]).Should().Equal("name");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APresenceRequiredMemberReachedTwice_StaysRequiredInBothPlaces(bool reflection) {
        var properties = Export(reflection)["methods"]!["patches.apply"]!["params"]!["properties"]!;

        properties["second"]!["properties"]!["tip"]!["$ref"].Should().NotBeNull();
        Names(properties["first"]!["required"]).Should().Equal("tip");
        Names(properties["second"]!["required"]).Should().Equal("tip");
    }

    private static JsonNode Export(bool reflection) {
        var services = new ServiceCollection();
        services.AddElarionJson();
        services.ConfigureElarionJson(o => {
            if (reflection) o.EnableReflectionFallback = true;
            else o.TypeInfoResolvers.Add(RepeatedJsonContext.Default);
        });
        var options = services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>().Options;
        var dispatcher = new OperationDispatcher()
            .MapDelegate<GuideRequest, GuideDto>("guides.get", static (_, _, _) => default, OperationTransports.Rpc)
            .MapDelegate<TreeRequest, TreeRequest>("trees.save", static (_, _, _) => default, OperationTransports.Rpc)
            .MapDelegate<PatchBatch, PatchBatch>("patches.apply", static (_, _, _) => default, OperationTransports.Rpc)
            .Freeze();
        return JsonNode.Parse(OperationSchemaExporter.Generate(dispatcher, options))!;
    }

    private static string[] Names(JsonNode? required) {
        return required?.AsArray().Select(static n => n!.GetValue<string>()).ToArray() ?? [];
    }
}
