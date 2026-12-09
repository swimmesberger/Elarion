using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.Schema;
using Elarion.Tests.Generators;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.JsonRpc;

/// <summary>
/// ADR-0082: a non-nullable request member with a default is optional to send, and the schema says so whichever
/// metadata describes the request — Elarion's generated JSON metadata, a hand-written <c>JsonSerializerContext</c>, or
/// the reflection resolver. A <c>required</c> member makes the serializer build the type through a parameterized
/// creator; the other members' initializers still count.
/// </summary>
public sealed partial class RequestDefaultsSchemaTests {
    public sealed record StarterQuery {
        public required Guid StarterId { get; init; }
        public int Take { get; init; } = 50;
        public bool IncludeConversation { get; init; }
    }

    public sealed record PageRequest(Guid Owner, int Size = 10, PageOrder Order = PageOrder.Newest) {
        public int Extra { get; init; } = 3;
        public required string Name { get; init; }
        public required int Pinned { get; init; } = 7;
    }

    public enum PageOrder {
        Oldest,
        Newest
    }

    public sealed class SettableRequest {
        public int Set { get; set; } = 5;
        public int Init { get; init; } = 5;
        public int Bare { get; set; }
        public int BareInit { get; init; }
    }

    public sealed record Answer(int Count);

    [JsonSerializable(typeof(StarterQuery))]
    [JsonSerializable(typeof(PageRequest))]
    [JsonSerializable(typeof(SettableRequest))]
    [JsonSerializable(typeof(Answer))]
    private sealed partial class DefaultsJsonContext : JsonSerializerContext;

    // The same contracts in a module compiled at test time, so Elarion's generator describes them (ADR-0149).
    private const string ModuleSource =
        """
        #nullable enable
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Dispatch;

        namespace Sample.Defaults {
            [Elarion.Abstractions.Modules.AppModule("Defaults")]
            public static class DefaultsModule;

            public sealed record StarterQuery {
                public required Guid StarterId { get; init; }
                public int Take { get; init; } = 50;
                public bool IncludeConversation { get; init; }
            }

            public sealed record PageRequest(Guid Owner, int Size = 10, PageOrder Order = PageOrder.Newest) {
                public int Extra { get; init; } = 3;
                public required string Name { get; init; }
                public required int Pinned { get; init; } = 7;
            }

            public enum PageOrder { Oldest, Newest }

            public sealed class SettableRequest {
                public int Set { get; set; } = 5;
                public int Init { get; init; } = 5;
                public int Bare { get; set; }
                public int BareInit { get; init; }
            }

            public sealed record Answer(int Count);

            [Handler("starters.list")]
            public sealed class ListStarters : IHandler<StarterQuery, Result<Answer>> {
                public ValueTask<Result<Answer>> HandleAsync(StarterQuery request, CancellationToken ct) => default;
            }

            [Handler("pages.get")]
            public sealed class GetPage : IHandler<PageRequest, Result<Answer>> {
                public ValueTask<Result<Answer>> HandleAsync(PageRequest request, CancellationToken ct) => default;
            }

            [Handler("settable.save")]
            public sealed class SaveSettable : IHandler<SettableRequest, Result<Answer>> {
                public ValueTask<Result<Answer>> HandleAsync(SettableRequest request, CancellationToken ct) => default;
            }

            public static class Export {
                public static HandlerDispatcher Dispatcher() => new HandlerDispatcher()
                    .MapDelegate<StarterQuery, Answer>("starters.list", static (_, _, _) => default, HandlerTransports.Rpc)
                    .MapDelegate<PageRequest, Answer>("pages.get", static (_, _, _) => default, HandlerTransports.Rpc)
                    .MapDelegate<SettableRequest, Answer>("settable.save", static (_, _, _) => default, HandlerTransports.Rpc)
                    .Freeze();
            }
        }
        """;

    private static readonly Lazy<Assembly> Module = new(static () =>
        Assembly.Load(SharedJsonMetadataGeneratorTests.Image(ModuleSource, "RequestDefaultsSchemaTests.Dynamic")));

    public enum Metadata {
        Generated,
        Context,
        Reflection
    }

    [Theory]
    [InlineData(Metadata.Generated)]
    [InlineData(Metadata.Context)]
    [InlineData(Metadata.Reflection)]
    public void ARequiredMember_LeavesTheOtherMembersInitializersOptional(Metadata metadata) {
        Required(metadata, "starters.list").Should().Equal("starterId", "includeConversation");
    }

    [Theory]
    [InlineData(Metadata.Generated)]
    [InlineData(Metadata.Context)]
    [InlineData(Metadata.Reflection)]
    public void APositionalRecord_KeepsItsDefaultedParametersAndInitializersOptional(Metadata metadata) {
        // A required member is required on the wire even with an initializer: the serializer refuses a call without it.
        Required(metadata, "pages.get").Should().Equal("owner", "name", "pinned");
    }

    [Theory]
    [InlineData(Metadata.Generated)]
    [InlineData(Metadata.Context)]
    [InlineData(Metadata.Reflection)]
    public void SetAndInitMembers_AreOptionalWithAnInitializer_AndRequiredWithout(Metadata metadata) {
        Required(metadata, "settable.save").Should().Equal("bare", "bareInit");
    }

    [Theory]
    [InlineData(Metadata.Generated)]
    [InlineData(Metadata.Context)]
    public void TheServer_AcceptsWhatTheSchemaLeavesOptional(Metadata metadata) {
        var (dispatcher, options) = Compose(metadata);
        var request = dispatcher.RoutesFor(HandlerTransports.Rpc).Single(route => route.Name == "starters.list").RequestType;

        var read = JsonSerializer.Deserialize(
            """{"starterId":"0199a1c4-0000-7000-8000-000000000001"}""", options.GetTypeInfo(request))!;

        request.GetProperty("Take")!.GetValue(read).Should().Be(50);
        var missing = () => JsonSerializer.Deserialize("""{"take":5}""", options.GetTypeInfo(request));
        missing.Should().Throw<JsonException>().Which.Message.Should().Contain("starterId");
    }

    private static string[] Required(Metadata metadata, string method) {
        var (dispatcher, options) = Compose(metadata);
        var schema = JsonNode.Parse(OperationSchemaExporter.Generate(dispatcher, options))!;
        return schema["methods"]![method]!["params"]!["required"]!.AsArray()
            .Select(static name => name!.GetValue<string>()).ToArray();
    }

    private static (HandlerDispatcher Dispatcher, JsonSerializerOptions Options) Compose(Metadata metadata) {
        var services = new ServiceCollection();
        if (metadata == Metadata.Generated) {
            Module.Value.GetTypes().Single(type => type.Name == "DefaultsModuleElarionModuleServices")
                .GetMethod("ConfigureDefaultServices", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [services]);
            var dispatcher = (HandlerDispatcher)Module.Value.GetType("Sample.Defaults.Export")!
                .GetMethod("Dispatcher", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, null)!;
            return (dispatcher, Options(services));
        }

        services.AddElarionJson();
        services.ConfigureElarionJson(o => {
            if (metadata == Metadata.Reflection) o.EnableReflectionFallback = true;
            else o.TypeInfoResolvers.Add(DefaultsJsonContext.Default);
        });
        return (new HandlerDispatcher()
            .MapDelegate<StarterQuery, Answer>("starters.list", static (_, _, _) => default, HandlerTransports.Rpc)
            .MapDelegate<PageRequest, Answer>("pages.get", static (_, _, _) => default, HandlerTransports.Rpc)
            .MapDelegate<SettableRequest, Answer>("settable.save", static (_, _, _) => default, HandlerTransports.Rpc)
            .Freeze(), Options(services));
    }

    private static JsonSerializerOptions Options(IServiceCollection services) {
        return services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>().Options;
    }
}
