using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Serialization;
using Elarion.JsonRpc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Elarion.Schema;

namespace Elarion.Tests.JsonRpc;

/// <summary>
/// ADR-0129: an update command that gains a nullable member clears the stored value when a caller that predates the
/// member leaves it out (ADR-0082 binds it <see langword="null"/>); <see cref="PresenceRequiredAttribute"/> refuses
/// such a call instead, at run time and in the exported schema, while an explicit <c>null</c> still clears.
/// </summary>
public sealed partial class PresenceRequiredTests {
    /// <summary>The stored record a full-replace update command writes.</summary>
    public sealed class StoredCylinder {
        public string? Notes { get; set; } = "front door";
        public decimal? LengthMm { get; set; } = 30.5m;
    }

    /// <summary>Version 2 of an update command: <c>LengthMm</c> is new, an older caller sends only id and notes.</summary>
    public sealed record UpdateCylinder(Guid Id, string? Notes, decimal? LengthMm);

    [PresenceRequired]
    public sealed record GuardedUpdateCylinder(Guid Id, string? Notes, decimal? LengthMm, string? Reason = null);

    public sealed record MemberGuardedUpdate(Guid Id, string? Notes, [PresenceRequired] decimal? LengthMm);

    public sealed record PropertyGuardedUpdate(Guid Id, string? Notes, [property: PresenceRequired] decimal? LengthMm);

    [PresenceRequired]
    public sealed record InitGuardedUpdate {
        public required Guid Id { get; init; }
        public required string? Notes { get; init; }
        public string? Comment { get; init; }
    }

    public sealed record Saved(string? Notes, decimal? LengthMm);

    [JsonSerializable(typeof(UpdateCylinder))]
    [JsonSerializable(typeof(GuardedUpdateCylinder))]
    [JsonSerializable(typeof(MemberGuardedUpdate))]
    [JsonSerializable(typeof(PropertyGuardedUpdate))]
    [JsonSerializable(typeof(InitGuardedUpdate))]
    [JsonSerializable(typeof(Saved))]
    private sealed partial class PresenceJsonContext : JsonSerializerContext;

    private const string OldCaller = """{"id":"0197a1b2-0000-7000-8000-000000000001","notes":"back door"}""";

    private static JsonSerializerOptions CanonicalOptions(bool reflection) {
        var services = new ServiceCollection();
        services.AddElarionJson();
        services.ConfigureElarionJson(o => {
            if (reflection) o.EnableReflectionFallback = true;
            else o.TypeInfoResolvers.Add(PresenceJsonContext.Default);
        });
        return services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>().Options;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutTheMarker_AnOldCallerOmittingANewNullableMember_ClearsTheStoredValue(bool reflection) {
        var stored = new StoredCylinder();
        var dispatcher = new JsonRpcDispatcher(CanonicalOptions(reflection))
            .MapDelegate<UpdateCylinder, Saved>("cylinders.update", (command, _, _) => {
                stored.Notes = command.Notes;
                stored.LengthMm = command.LengthMm;
                return ValueTask.FromResult<Result<Saved>>(new Saved(stored.Notes, stored.LengthMm));
            })
            .Freeze();

        var response = await DispatchAsync(dispatcher, OldCaller, "cylinders.update");

        // The ADR-0082 default this record keeps for unmarked commands: the call succeeds and the length is gone.
        response.Error.Should().BeNull();
        stored.Notes.Should().Be("back door");
        stored.LengthMm.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnTheType_AnOmittedNullableMemberIsRefused_AndTheStoredValueStays(bool reflection) {
        var stored = new StoredCylinder();
        var dispatcher = new JsonRpcDispatcher(CanonicalOptions(reflection))
            .MapDelegate<GuardedUpdateCylinder, Saved>("cylinders.update", (command, _, _) => {
                stored.Notes = command.Notes;
                stored.LengthMm = command.LengthMm;
                return ValueTask.FromResult<Result<Saved>>(new Saved(stored.Notes, stored.LengthMm));
            })
            .Freeze();

        var omitted = await DispatchAsync(dispatcher, OldCaller, "cylinders.update");

        omitted.Error!.Code.Should().Be(-32602);
        stored.LengthMm.Should().Be(30.5m);
        stored.Notes.Should().Be("front door");

        // An explicit null still clears, and a member with a default (reason) may still be left out.
        var cleared = await DispatchAsync(dispatcher,
            """{"id":"0197a1b2-0000-7000-8000-000000000001","notes":null,"lengthMm":null}""", "cylinders.update");

        cleared.Error.Should().BeNull();
        stored.LengthMm.Should().BeNull();
        stored.Notes.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnAMember_OnlyThatMemberMustBeSent(bool reflection) {
        var options = CanonicalOptions(reflection);
        const string withoutLength = """{"id":"0197a1b2-0000-7000-8000-000000000001","notes":"n"}""";
        const string withoutNotes = """{"id":"0197a1b2-0000-7000-8000-000000000001","lengthMm":null}""";

        // Marked on the constructor parameter, and on the property through the property: target.
        var onParameter = () => JsonSerializer.Deserialize<MemberGuardedUpdate>(withoutLength, options);
        var onProperty = () => JsonSerializer.Deserialize<PropertyGuardedUpdate>(withoutLength, options);

        onParameter.Should().Throw<JsonException>().Which.Message.Should().Contain("lengthMm");
        onProperty.Should().Throw<JsonException>().Which.Message.Should().Contain("lengthMm");
        JsonSerializer.Deserialize<MemberGuardedUpdate>(withoutNotes, options)!.Notes.Should().BeNull();
        JsonSerializer.Deserialize<PropertyGuardedUpdate>(withoutNotes, options)!.Notes.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnAPropertyRecord_RequiredMembersMustBeSent_AndPlainInitMembersStayOptional(bool reflection) {
        var options = CanonicalOptions(reflection);

        var withoutNotes = () => JsonSerializer.Deserialize<InitGuardedUpdate>(
            """{"id":"0197a1b2-0000-7000-8000-000000000001"}""", options);
        var withNotes = JsonSerializer.Deserialize<InitGuardedUpdate>(
            """{"id":"0197a1b2-0000-7000-8000-000000000001","notes":null}""", options);

        withoutNotes.Should().Throw<JsonException>().Which.Message.Should().Contain("notes");
        withNotes!.Comment.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSchema_ListsMarkedNullableMembersAsRequired_AndKeepsDefaultsOptional(bool reflection) {
        var options = CanonicalOptions(reflection);
        var dispatcher = new JsonRpcDispatcher(options)
            .MapDelegate<UpdateCylinder, Saved>("plain.update", (_, _, _) => Ok())
            .MapDelegate<GuardedUpdateCylinder, Saved>("type.update", (_, _, _) => Ok())
            .MapDelegate<MemberGuardedUpdate, Saved>("parameter.update", (_, _, _) => Ok())
            .MapDelegate<PropertyGuardedUpdate, Saved>("property.update", (_, _, _) => Ok())
            .MapDelegate<InitGuardedUpdate, Saved>("init.update", (_, _, _) => Ok())
            .Freeze();

        var methods = JsonNode.Parse(OperationSchemaExporter.Generate(dispatcher.Registry, options))!["methods"]!;

        Required(methods, "plain.update").Should().Equal("id");
        Required(methods, "type.update").Should().Equal("id", "notes", "lengthMm");
        Required(methods, "parameter.update").Should().Equal("id", "lengthMm");
        Required(methods, "property.update").Should().Equal("id", "lengthMm");
        Required(methods, "init.update").Should().Equal("id", "notes");
        // Required, and still admitting null.
        methods["type.update"]!["params"]!["properties"]!["lengthMm"]!["type"]!.AsArray()
            .Select(n => n!.GetValue<string>()).Should().Contain("null");
        // A result type is never affected: the server omits a null member there.
        methods["type.update"]!["result"]!["required"].Should().BeNull();

        static ValueTask<Result<Saved>> Ok() => ValueTask.FromResult<Result<Saved>>(new Saved(null, null));
    }

    private static string[] Required(JsonNode methods, string method) {
        return methods[method]!["params"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
    }

    private static async Task<JsonRpcResponse> DispatchAsync(JsonRpcDispatcher dispatcher, string paramsJson,
        string method) {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        return await dispatcher.DispatchAsync(
            new JsonRpcRequest {
                Jsonrpc = "2.0", Method = method, Id = "1", Params = JsonDocument.Parse(paramsJson).RootElement
            },
            provider,
            TestContext.Current.CancellationToken);
    }
}
