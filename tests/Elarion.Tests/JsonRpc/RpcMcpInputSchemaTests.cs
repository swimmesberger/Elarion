using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.JsonRpc.Mcp;
using Xunit;

namespace Elarion.Tests.JsonRpc;

/// <summary>Tests for <see cref="RpcMcpInputSchema"/> — MCP tool input-schema generation + description injection.</summary>
public sealed class RpcMcpInputSchemaTests {
    private sealed record SchemaCommand {
        public required string DisplayName { get; init; }
        public required string Secret { get; init; }
    }

    private sealed record ConstrainedCommand {
        [System.ComponentModel.DataAnnotations.StringLength(50, MinimumLength = 2)]
        public required string DisplayName { get; init; }

        [System.ComponentModel.DataAnnotations.Range(1, 10)]
        public required int Priority { get; init; }

        [System.ComponentModel.DataAnnotations.RegularExpression("^[A-Z]{3}$",
            ErrorMessage = "Code must be three capital letters.")]
        public string? Code { get; init; }
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    [Fact]
    public void Build_InjectsDescriptionByClrName_UnderCamelCasePolicy() {
        var schema = RpcMcpInputSchema.Build(
            typeof(SchemaCommand),
            Options,
            [new RpcMcpParameterDescriptor("DisplayName", "Human-readable client name.")]);

        var properties = schema.GetProperty("properties");

        // The JSON property name is camelCased ("displayName") yet the description — keyed by the CLR name
        // "DisplayName" — still attaches. This is the naming-policy-robustness guarantee.
        properties.GetProperty("displayName").GetProperty("description").GetString()
            .Should().Be("Human-readable client name.");

        // A property with no descriptor carries no description.
        properties.GetProperty("secret").TryGetProperty("description", out _).Should().BeFalse();
    }

    private sealed record UploadCommand {
        public required Elarion.Abstractions.UploadedFile Statement { get; init; }
    }

    [Fact]
    public void Build_UploadedFileMember_IsTheMarkedBlobIdString() {
        var schema = RpcMcpInputSchema.Build(typeof(UploadCommand), Options, []);

        // A tool caller passes the id the upload endpoint answered with, like the JSON-RPC client.
        var statement = schema.GetProperty("properties").GetProperty("statement");
        statement.GetProperty("type").GetString().Should().Be("string");
        statement.GetProperty("x-elarion-upload").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void Build_WithoutDescriptions_ProducesObjectSchema() {
        var schema = RpcMcpInputSchema.Build(typeof(SchemaCommand), Options, []);

        schema.GetProperty("type").GetString().Should().Be("object");
        schema.GetProperty("properties").TryGetProperty("displayName", out _).Should().BeTrue();
    }

    [Fact]
    public void Build_InjectsDataAnnotationConstraints_ComposedWithDescriptions() {
        var schema = RpcMcpInputSchema.Build(
            typeof(ConstrainedCommand),
            Options,
            [new RpcMcpParameterDescriptor("DisplayName", "Shown in the tool list.")]);

        var properties = schema.GetProperty("properties");

        // Constraint keywords compose with (not instead of) the descriptor-supplied description.
        var displayName = properties.GetProperty("displayName");
        displayName.GetProperty("minLength").GetInt32().Should().Be(2);
        displayName.GetProperty("maxLength").GetInt32().Should().Be(50);
        displayName.GetProperty("description").GetString().Should().Be("Shown in the tool list.");

        var priority = properties.GetProperty("priority");
        priority.GetProperty("minimum").GetDecimal().Should().Be(1);
        priority.GetProperty("maximum").GetDecimal().Should().Be(10);
    }

    [Fact]
    public void Build_WithoutDescriptions_StillInjectsDataAnnotationConstraints() {
        var schema = RpcMcpInputSchema.Build(typeof(ConstrainedCommand), Options, []);

        schema.GetProperty("properties").GetProperty("displayName")
            .GetProperty("maxLength").GetInt32().Should().Be(50);
    }

    [Fact]
    public void Build_CarriesExplicitErrorMessages_LikeTheJsonRpcSchema() {
        var schema = RpcMcpInputSchema.Build(typeof(ConstrainedCommand), Options, []);

        schema.GetProperty("properties").GetProperty("code").GetProperty("x-elarion-error-messages")
            .GetProperty("pattern").GetString().Should().Be("Code must be three capital letters.");
    }

    private sealed record DefaultsCommand(string Name, int Size = 10) {
        public int Take { get; init; } = 50;

        public IReadOnlyList<string> Tags { get; init; } = [];
    }

    private sealed record Nested(ConstrainedCommand Inner, IReadOnlyList<ConstrainedCommand> Others, ConstrainedCommand? Spare);

    public static TheoryData<Type> SchemaTypes => [
        typeof(SchemaCommand), typeof(ConstrainedCommand), typeof(UploadCommand), typeof(DefaultsCommand), typeof(Nested)
    ];

    [Theory]
    [MemberData(nameof(SchemaTypes))]
    public void Build_FromTheRequestsMetadata_IsTheSchemaTheTypeOverloadBuilds(Type type) {
        RpcMcpParameterDescriptor[] descriptions = [new("DisplayName", "Human-readable client name.")];

        var fromMetadata = RpcMcpInputSchema.Build(Options.GetTypeInfo(type), descriptions);

        fromMetadata.GetRawText().Should().Be(RpcMcpInputSchema.Build(type, Options, descriptions).GetRawText());
    }

    [Fact]
    public void Build_FromTheRequestsMetadata_LeavesAMemberWithADefaultOptional() {
        var schema = RpcMcpInputSchema.Build(Options.GetTypeInfo(typeof(DefaultsCommand)), []);

        schema.GetProperty("required").EnumerateArray().Select(static name => name.GetString()).Should().Equal("name");
    }
}
