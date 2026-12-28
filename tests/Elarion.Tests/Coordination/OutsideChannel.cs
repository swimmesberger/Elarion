using System.Threading.Channels;
using Elarion.Abstractions.Coordination;

namespace Elarion.Tests.Coordination;

/// <summary>
/// A channel outside the application's database, as one on Redis would be: the nodes of a test share it, it keeps the order of what
/// is sent, delivers on a thread of its own, can be interrupted per node, and catches up with an id of its own.
/// </summary>
internal sealed class OutsideChannel {
    private readonly Lock _gate = new();
    private readonly List<Node> _nodes = [];

    /// <summary>The hints of one node.</summary>
    public Node AddNode() {
        var node = new Node(this);
        lock (_gate) _nodes.Add(node);
        return node;
    }

    private void Publish(string channel, string text) {
        lock (_gate)
            foreach (var node in _nodes) node.Arrive(channel, text);
    }

    internal sealed class Node : INodeHints, IAsyncDisposable {
        private const string EchoChannel = "echo";

        private readonly OutsideChannel _owner;
        private readonly Channel<(string Channel, string Text)> _arrived = Channel.CreateUnbounded<(string, string)>();
        private readonly Lock _gate = new();
        private readonly List<Subscription> _subscriptions = [];
        private readonly Dictionary<string, TaskCompletionSource> _echoes = new(StringComparer.Ordinal);
        private readonly HashSet<Task> _underWay = [];
        private readonly Task _loop;
        private volatile bool _isInterrupted;
        private int _sent;

        public Node(OutsideChannel owner) {
            _owner = owner;
            _loop = Task.Run(RunAsync);
        }

        public bool ReachesOtherNodes => true;

        /// <summary>How many texts this node sent.</summary>
        public int Sent => Volatile.Read(ref _sent);

        /// <summary>Whether something of this node listens.</summary>
        public bool IsListening => Subscriptions().Length > 0;

        /// <summary>While set, the node hears nothing.</summary>
        public bool IsInterrupted {
            get => _isInterrupted;
            set {
                if (_isInterrupted == value) return;

                _isInterrupted = value;
                foreach (var subscription in Subscriptions())
                    if (value) subscription.Listener.Interrupted();
                    else subscription.Listener.Listening();
            }
        }

        public void Send(string channel, string text) {
            NodeHint.Check(channel, text);
            Interlocked.Increment(ref _sent);
            _owner.Publish(channel, text);
        }

        public Task SendAsync(string channel, string text, Task<bool>? commit = null) {
            NodeHint.Check(channel, text);
            if (commit is null) {
                Send(channel, text);
                return Task.CompletedTask;
            }

            var sending = FollowAsync(channel, text, commit);
            lock (_underWay) _underWay.Add(sending);
            return sending;
        }

        public IAsyncDisposable Listen(string channel, INodeHintListener listener) {
            var subscription = new Subscription(this, channel, listener);
            lock (_gate) _subscriptions.Add(subscription);
            if (!_isInterrupted) listener.Listening();
            return subscription;
        }

        public async ValueTask<bool> CatchUpAsync(CancellationToken cancellationToken = default) {
            if (_isInterrupted) return false;

            Task[] underWay;
            lock (_underWay) underWay = [.. _underWay];
            var id = Guid.NewGuid().ToString("N");
            var echo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try {
                await Task.WhenAll(underWay).WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
                lock (_echoes) _echoes[id] = echo;
                _owner.Publish(EchoChannel, id);
                await echo.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
                return true;
            }
            catch (TimeoutException) {
                return false;
            }
        }

        public void Arrive(string channel, string text) {
            if (!_isInterrupted) _arrived.Writer.TryWrite((channel, text));
        }

        public async ValueTask DisposeAsync() {
            lock (_owner._gate) _owner._nodes.Remove(this);
            _arrived.Writer.TryComplete();
            await _loop;
        }

        private async Task FollowAsync(string channel, string text, Task<bool> commit) {
            if (await commit) Send(channel, text);
        }

        private Subscription[] Subscriptions() {
            lock (_gate) return [.. _subscriptions];
        }

        private async Task RunAsync() {
            await foreach (var (channel, text) in _arrived.Reader.ReadAllAsync()) {
                if (channel == EchoChannel) {
                    TaskCompletionSource? echo;
                    lock (_echoes) _echoes.Remove(text, out echo);
                    echo?.TrySetResult();
                    continue;
                }

                foreach (var subscription in Subscriptions())
                    if (subscription.Channel == channel)
                        try {
                            subscription.Listener.Received(text);
                        }
                        catch (InvalidOperationException) {
                            // One listener's mistake does not keep the text from the others.
                        }
            }
        }

        private sealed class Subscription(Node node, string channel, INodeHintListener listener) : IAsyncDisposable {
            public string Channel => channel;

            public INodeHintListener Listener => listener;

            public ValueTask DisposeAsync() {
                lock (node._gate) node._subscriptions.Remove(this);
                return ValueTask.CompletedTask;
            }
        }
    }
}
