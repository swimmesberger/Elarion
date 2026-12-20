using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Serialization;
using Elarion.JsonRpc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.JsonRpc;

/// <summary>
/// ADR-0130: a request body the canonical serializer refuses is answered with the refused members and the reason, and
/// an enum member never reaches a handler holding a value that is no declared member.
/// </summary>
public sealed partial class RequestBodyRefusalTests {
    public enum PaymentKind {
        Transfer,
        Card,
        Cash
    }

    [Flags]
    public enum Channels {
        None = 0,
        Mail = 1,
        Phone = 2
    }

    public sealed record MethodInput(string Name, PaymentKind Kind, PaymentKind? Fallback = null);

    public sealed record SaveMethods(
        IReadOnlyList<MethodInput> Items, Channels Notify = Channels.None, IReadOnlyList<PaymentKind>? Allowed = null);

    public sealed record InitRequest {
        public required string Title { get; init; }
        public PaymentKind Kind { get; init; }
    }

    public sealed record Saved(int Count);

    [JsonSourceGenerationOptions(UseStringEnumConverter = true)]
    [JsonSerializable(typeof(SaveMethods))]
    [JsonSerializable(typeof(InitRequest))]
    [JsonSerializable(typeof(Saved))]
    private sealed partial class RefusalJsonContext : JsonSerializerContext;

    private static JsonSerializerOptions CanonicalOptions(bool reflection) {
        var services = new ServiceCollection();
        services.AddElarionJson();
        services.ConfigureElarionJson(o => {
            if (reflection) {
                o.EnableReflectionFallback = true;
                o.PostConfigure = options => options.Converters.Add(new JsonStringEnumConverter());
            }
            else {
                o.TypeInfoResolvers.Add(RefusalJsonContext.Default);
            }
        });
        return services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>().Options;
    }

    private static string Item(string kind) {
        return $$"""{"items":[{"name":"first","kind":"Card"},{"name":"second","kind":{{kind}}}]}""";
    }

    [Theory]
    [InlineData(false, "{}")]
    [InlineData(true, "{}")]
    [InlineData(false, null)]
    [InlineData(true, null)]
    public async Task AnOmittedRequiredMember_IsNamedAsRequired(bool reflection, string? body) {
        var (error, reached) = await SaveAsync(reflection, body);

        reached.Should().BeFalse();
        error!.Code.Should().Be(-32602);
        error.Data.Code.Should().Be(RpcErrorCodes.InvalidParams);
        error.Message.Should().Be("Invalid params: items: A value is required.");
        Fields(error).Should().ContainKey("items").WhoseValue.Should().Equal(RequestBodyRefusal.Required);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NullForAMemberThatDoesNotAdmitIt_IsNamed(bool reflection) {
        var (error, reached) = await SaveAsync(reflection, """{"items":null}""");

        reached.Should().BeFalse();
        Fields(error!).Should().ContainKey("items").WhoseValue.Should().Equal(RequestBodyRefusal.NullNotAllowed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MembersOfAListItem_AreNamedAtTheirIndexedPath(bool reflection) {
        var (error, reached) = await SaveAsync(reflection, """{"items":[{"name":"first","kind":"Card"},{"name":null}]}""");

        reached.Should().BeFalse();
        Fields(error!).Should().BeEquivalentTo(new Dictionary<string, string[]> {
            ["items[1].kind"] = [RequestBodyRefusal.Required],
            ["items[1].name"] = [RequestBodyRefusal.NullNotAllowed]
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnknownEnumName_IsNamedAtItsPath_WithoutClrTypeNames(bool reflection) {
        var (error, reached) = await SaveAsync(reflection, Item("\"Bogus\""));

        reached.Should().BeFalse();
        Fields(error!).Should().ContainKey("items[1].kind").WhoseValue.Should().Equal(RequestBodyRefusal.InvalidValue);
        error!.Message.Should().NotContain(nameof(PaymentKind)).And.NotContain("System.");
    }

    [Theory]
    [InlineData(false, "99")]
    [InlineData(true, "99")]
    [InlineData(false, "\"99\"")]
    [InlineData(true, "\"99\"")]
    [InlineData(false, "\"Card, Cash\"")]
    [InlineData(true, "\"Card, Cash\"")]
    public async Task AnEnumValueThatIsNoDeclaredMember_NeverReachesTheHandler(bool reflection, string kind) {
        var (error, reached) = await SaveAsync(reflection, Item(kind));

        reached.Should().BeFalse();
        error!.Code.Should().Be(-32602);
        Fields(error).Should().ContainKey("items[1].kind").WhoseValue.Should().Equal(RequestBodyRefusal.InvalidValue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndeclaredValuesInANullableMember_AList_AndFlags_AreRefused(bool reflection) {
        var nullable = await SaveAsync(reflection, """{"items":[{"name":"n","kind":"Card","fallback":7}]}""");
        var list = await SaveAsync(reflection, """{"items":[],"allowed":["Cash",12]}""");
        var flags = await SaveAsync(reflection, """{"items":[],"notify":8}""");

        Fields(nullable.Error!).Should().ContainKey("items[0].fallback");
        Fields(list.Error!).Should().ContainKey("allowed");
        Fields(flags.Error!).Should().ContainKey("notify");
        new[] { nullable.Reached, list.Reached, flags.Reached }.Should().AllBeEquivalentTo(false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeclaredValues_StayAccepted_HoweverTheyAreWritten(bool reflection) {
        // A number and another case of a name read as the declared member; a flags combination of declared members too.
        var (error, reached) = await SaveAsync(reflection,
            """{"items":[{"name":"n","kind":2,"fallback":"cash"}],"notify":"Mail, Phone","allowed":["Card"]}""");

        error.Should().BeNull();
        reached.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APropertyRecord_IsCheckedLikeAPositionalOne(bool reflection) {
        var options = CanonicalOptions(reflection);
        var typeInfo = options.GetTypeInfo(typeof(InitRequest));

        var undeclared = Refused("""{"title":"t","kind":42}""");
        var missing = Refused("{}");

        undeclared.FieldErrors.Should().ContainKey("kind").WhoseValue.Should().Equal(RequestBodyRefusal.InvalidValue);
        missing.FieldErrors.Should().ContainKey("title").WhoseValue.Should().Equal(RequestBodyRefusal.Required);

        ValidationErrorData Refused(string json) {
            using var document = JsonDocument.Parse(json);
            var body = document.RootElement.Clone();
            var read = () => body.Deserialize(typeInfo);
            return RequestBodyRefusal.Describe(body, typeInfo, read.Should().Throw<JsonException>().Which);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnMcpToolCall_AnswersTheSameMembers_AndNoSerializerMessage(bool reflection) {
        var dispatcher = new JsonRpcDispatcher(CanonicalOptions(reflection))
            .MapDelegate<SaveMethods, Saved>("methods.save",
                (command, _, _) => ValueTask.FromResult<Result<Saved>>(new Saved(command.Items.Count)))
            .Freeze();
        await using var provider = new ServiceCollection().BuildServiceProvider();

        var result = await Elarion.JsonRpc.Mcp.RpcToolInvoker.InvokeAsync(
            dispatcher.Registry, OperationTransports.All, "methods.save", JsonDocument.Parse(Item("99")).RootElement, provider,
            CanonicalOptions(reflection), ct: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        result.ErrorCode.Should().Be(-32602);
        result.Text.Should().Be("Invalid params: items[1].kind: The value is not valid for this member.");
        result.ErrorData!.Data.Should().BeOfType<ValidationErrorData>()
            .Which.FieldErrors.Should().ContainKey("items[1].kind");
    }

    [Fact]
    public async Task TheRefusal_IsWrittenLikeAValidationFailure_UnderTheInvalidParamsCode() {
        var (error, _) = await SaveAsync(false, "{}");
        var services = new ServiceCollection();
        services.AddElarionJson();
        services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(JsonRpcJsonContext.Default));
        var options = services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>().Options;

        var json = JsonSerializer.Serialize(error!.Data, options.GetTypeInfo(typeof(RpcErrorData)));

        json.Should().Be(
            """{"code":"invalid_params","data":{"errors":["A value is required."],"fieldErrors":{"items":["A value is required."]}}}""");
    }

    private static IReadOnlyDictionary<string, string[]> Fields(RpcErrorResponse error) {
        return error.Data.Data.Should().BeOfType<ValidationErrorData>().Which.FieldErrors!;
    }

    private static async Task<(RpcErrorResponse? Error, bool Reached)> SaveAsync(bool reflection, string? body) {
        var reached = false;
        var dispatcher = new JsonRpcDispatcher(CanonicalOptions(reflection))
            .MapDelegate<SaveMethods, Saved>("methods.save", (command, _, _) => {
                reached = true;
                return ValueTask.FromResult<Result<Saved>>(new Saved(command.Items.Count));
            })
            .Freeze();

        JsonElement? @params = body is null ? null : JsonDocument.Parse(body).RootElement;
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var response = await dispatcher.DispatchAsync(
            new JsonRpcRequest { Jsonrpc = "2.0", Method = "methods.save", Id = "1", Params = @params },
            provider,
            TestContext.Current.CancellationToken);
        return (response.Error, reached);
    }
}
