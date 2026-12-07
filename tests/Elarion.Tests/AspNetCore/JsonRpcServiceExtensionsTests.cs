using AwesomeAssertions;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore;
using Elarion.JsonRpc;
using Elarion.Abstractions.Dispatch;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>Tests for the JSON-RPC adapter over the host's one dispatcher (ADR-0152).</summary>
public sealed class JsonRpcServiceExtensionsTests {
    private sealed record PingCommand {
        public string? Value { get; init; }
    }

    private sealed record PingResponse(string Value);

    [Fact]
    public void AddJsonRpcDispatcher_AdaptsTheRegisteredDispatcher_ReadingCanonicalOptions() {
        var services = new ServiceCollection();
        var dispatcher = new HandlerDispatcher().Map<PingCommand, PingResponse>("ping").Freeze();
        services.AddSingleton(dispatcher);

        services.AddElarionJsonRpcDispatcher();
        services.AddElarionJsonRpc();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<JsonRpcDispatcher>().MethodNames.Should().Contain("ping");
        provider.GetRequiredService<JsonRpcDispatcher>().JsonOptions
            .Should().BeSameAs(provider.GetRequiredService<IElarionJsonSerialization>().Options);
    }
}
