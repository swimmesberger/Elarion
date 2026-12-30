using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Serialization;
using Elarion.Agents;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Agents;

public sealed class IndependentAgentEventTests {
    /// <summary>
    /// A durable event bus writes the event as JSON in the transaction that ends the task. Without its contract no task of an
    /// application with such a bus ever ended.
    /// </summary>
    [Fact]
    public async Task TheEndOfATask_IsWrittenAsJson_WithoutReflection() {
        var options = new AgentsOptions();
        new AgentsBuilder(options).IndependentAgents(static _ => { });
        await using var services = new ServiceCollection().AddElarionAgents(options, Path.GetTempPath()).BuildServiceProvider();
        var json = services.GetRequiredService<IElarionJsonSerialization>().Options;
        var ended = new AgentTaskEnded {
            ServiceAccountId = Guid.CreateVersion7(), TaskId = Guid.CreateVersion7(), State = AgentTaskState.Failed, ErrorCode = "x"
        };

        var contract = json.GetTypeInfo(typeof(AgentTaskEnded));

        JsonSerializer.Deserialize(JsonSerializer.Serialize(ended, contract), contract).Should().Be(ended);
    }
}
