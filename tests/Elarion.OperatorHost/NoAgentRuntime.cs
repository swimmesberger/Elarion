using Elarion.Agents;

namespace Elarion.OperatorHost;

/// <summary>Stands in for an agent runtime: this host gives the operations of the agents a schema and runs none.</summary>
internal sealed class NoAgentRuntime : IAgentRuntime {
    /// <inheritdoc />
    public Task RunTurnAsync(AgentTurn turn, CancellationToken ct) {
        throw new NotSupportedException("The operator host runs no agent.");
    }

    /// <inheritdoc />
    public ValueTask ForgetSessionAsync(string sessionId, CancellationToken ct) {
        return ValueTask.CompletedTask;
    }
}
