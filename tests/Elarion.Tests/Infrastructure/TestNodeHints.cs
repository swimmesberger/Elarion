using System.Collections.Concurrent;
using Elarion.Abstractions.Coordination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Tests.Infrastructure;

internal static class NodeHintsTestExtensions {
    /// <summary>The host of the test is one of several nodes, which is not the default (ADR-0300).</summary>
    public static IServiceCollection AddSeveralNodes(this IServiceCollection services) {
        return services.AddElarionNodeHints(static options => options.SeveralNodes = true);
    }

    /// <summary>The channel of the test instead of the framework's, whichever was registered first.</summary>
    public static IServiceCollection ReplaceNodeHints(this IServiceCollection services, INodeHints hints) {
        services.RemoveAll<INodeHints>();
        return services.AddSingleton(hints);
    }

    /// <summary>Waits until the node listens on <paramref name="channel"/>.</summary>
    public static async Task ListeningAsync(this INodeHints hints, string channel, CancellationToken ct) {
        var listening = new ListeningProbe();
        await using var probe = hints.Listen(channel, listening);
        await listening.Heard.WaitAsync(TimeSpan.FromSeconds(30), ct);
    }
}

/// <summary>Says when the node listens.</summary>
internal sealed class ListeningProbe : INodeHintListener {
    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Heard => _listening.Task;

    public void Received(string text) {
    }

    public void Listening() {
        _listening.TrySetResult();
    }
}

/// <summary>
/// The hints of a host of several nodes that nobody receives. Only <see cref="ListeningProbe"/> is told that it listens, since
/// everything else would look at everything, which would find the change without the hint.
/// </summary>
internal sealed class LostHints : INodeHints {
    private readonly ConcurrentQueue<string> _sent = new();

    /// <summary>What was sent, as <c>channel:text</c>.</summary>
    public IReadOnlyList<string> Sent => [.. _sent];

    public bool ReachesOtherNodes => true;

    public void Send(string channel, string text) {
        _sent.Enqueue(channel + ":" + text);
    }

    public async Task SendAsync(string channel, string text, Task<bool>? commit = null) {
        if (commit is null || await commit) Send(channel, text);
    }

    public IAsyncDisposable Listen(string channel, INodeHintListener listener) {
        if (listener is ListeningProbe) listener.Listening();
        return new Nothing();
    }

    public ValueTask<bool> CatchUpAsync(CancellationToken cancellationToken = default) {
        return ValueTask.FromResult(false);
    }

    private sealed class Nothing : IAsyncDisposable {
        public ValueTask DisposeAsync() {
            return ValueTask.CompletedTask;
        }
    }
}
