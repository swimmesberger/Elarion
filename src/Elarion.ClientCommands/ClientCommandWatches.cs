using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Elarion.AmbientTenant;
using Elarion.StoreLoop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.ClientCommands;

/// <summary>
/// Who watches for commands on this node (spec 0144, FR-016). A hint wakes a watcher when a change commits; every 30 seconds all
/// of them are compared with the queue, because a hint can be lost between nodes. The only node loses none and compares every few
/// minutes (ADR-0322). Commands that ended long ago are deleted here too.
/// </summary>
internal sealed class ClientCommandWatches : BackgroundService, INodeHintListener {
    /// <summary>How often the watchers are compared with the queue where another node may have changed it.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>The same on the only node.</summary>
    internal static readonly TimeSpan OnlyNodeInterval = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    // Until the queue has found a command that nothing announces, or ended one that is over.
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(1);

    private readonly INodeHints _hints;
    private readonly ILogger<ClientCommandWatches> _logger;
    private readonly ClientCommandsOptions _options;
    private readonly Channel<byte> _rounds = NewSignal();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IStoreLoop? _stores;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, List<Watcher>> _watchers = new(StringComparer.Ordinal);
    private IAsyncDisposable? _listening;
    private DateTimeOffset _nextPurge;

    public ClientCommandWatches(IServiceScopeFactory scopeFactory, INodeHints hints, ClientCommandsOptions options,
        TimeProvider time, ILogger<ClientCommandWatches> logger, IStoreLoop? stores = null) {
        (_scopeFactory, _options, _time, _logger, _stores, _hints) = (scopeFactory, options, time, logger, stores, hints);
    }

    /// <summary>The commands of a principal, each once per call, outside any unit of work.</summary>
    public async IAsyncEnumerable<ClientCommandToRun> WatchAsync(CommandPrincipal principal,
        [EnumeratorCancellation] CancellationToken cancellationToken) {
        // Before the first look, so that nothing is lost between the two.
        var watcher = new Watcher(principal);
        Add(watcher);
        try {
            var failures = 0;
            while (true) {
                cancellationToken.ThrowIfCancellationRequested();
                watcher.Signals.Reader.TryRead(out _);
                var now = CommandTimes.Now(_time);
                ClientCommandToRun? command = null;
                DateTimeOffset? again;
                try {
                    var next = await LookAsync(principal, now, cancellationToken).ConfigureAwait(false);
                    failures = 0;
                    again = next.Command?.OverdueAt ?? next.ComesAt;
                    // Whoever sends to the principal in this moment keeps its overdue command from ending.
                    if (again <= now) again = now + Soon;
                    // In its last seconds only an outcome is waited for.
                    if (next.Command is { } found && found.Id != watcher.Last && now < found.ExpiresAt) command = found.ToRun();
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
                    var pause = TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures++, 5)));
                    again = now + pause;
                    _logger.LogWarning(ex, "The next command of client {PrincipalId} could not be read; it is tried again in {Pause}.",
                        principal.Id, pause);
                }

                if (command is not null) {
                    watcher.Last = command.Id;
                    yield return command;
                }

                await WaitAsync(watcher, again, cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            Remove(watcher);
        }
    }

    /// <inheritdoc />
    public void Received(string name) {
        lock (_watchers)
            if (_watchers.TryGetValue(name, out var watchers))
                foreach (var watcher in watchers)
                    watcher.Signal();
    }

    /// <inheritdoc />
    public void Listening() {
        _rounds.Writer.TryWrite(0);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        var timer = _time.CreateTimer(static state => ((ClientCommandWatches)state!).Listening(), this, TimeSpan.Zero,
            _hints.ReachesOtherNodes ? Interval : OnlyNodeInterval);
        try {
            await foreach (var _ in _rounds.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // The host stops, and its connections end with it.
        }
        finally {
            await timer.DisposeAsync().ConfigureAwait(false);
            IAsyncDisposable? listening;
            lock (_watchers) (listening, _listening) = (_listening, null);
            if (listening is not null) await listening.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>One round.</summary>
    internal async Task RunOnceAsync(CancellationToken cancellationToken) {
        Watcher[] watchers;
        lock (_watchers) watchers = [.. _watchers.Values.SelectMany(static same => same)];
        if (watchers.Length > 0)
            await TryAsync(token => FindMissedAsync(watchers, token), "The next commands of clients could not be read",
                cancellationToken).ConfigureAwait(false);

        var now = CommandTimes.Now(_time);
        if (now < _nextPurge) return;
        _nextPurge = now + PurgeInterval;
        await TryAsync(token => EveryStore.RunAsync(_stores, _scopeFactory, async (scopes, ct) => {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ICommandLedger<ClientCommandLayer>>()
                .DeleteEndedAsync(now - _options.Retention, ct).ConfigureAwait(false);
        }, _logger, "Deleting old client commands", token), "Old client commands could not be deleted", cancellationToken)
            .ConfigureAwait(false);
    }

    private Task FindMissedAsync(Watcher[] watchers, CancellationToken cancellationToken) {
        return EveryStore.RunAsync(_stores, _scopeFactory, async (scopes, token) => {
            await using var scope = scopes.CreateAsyncScope();
            var tenant = _stores is null ? null : scope.ServiceProvider.GetRequiredService<ITenantContext>().TenantId;
            var here = watchers.Where(watcher => _stores is null || watcher.Principal.TenantId == tenant).ToArray();
            if (here.Length == 0) return;

            var next = await scope.ServiceProvider.GetRequiredService<ICommandLedger<ClientCommandLayer>>()
                .PeekAsync([.. here.Select(static watcher => watcher.Principal).Distinct()], token).ConfigureAwait(false);
            foreach (var watcher in here)
                if (next.TryGetValue(watcher.Principal, out var id) && id != watcher.Last)
                    watcher.Signal();
        }, _logger, "Reading the next commands of clients", cancellationToken);
    }

    private async Task TryAsync(Func<CancellationToken, Task> work, string failure, CancellationToken cancellationToken) {
        try {
            await work(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            _logger.LogWarning(ex, "{Failure}; it is tried again.", failure);
        }
        catch (Exception) {
            // The host stops, whatever the database makes of that.
        }
    }

    private async ValueTask<NextCommand> LookAsync(CommandPrincipal principal, DateTimeOffset now, CancellationToken cancellationToken) {
        await using var scope = _scopeFactory.CreateAsyncScope();
        using var tenant = TenantLabel.Enter(scope.ServiceProvider, principal.TenantId);
        return await scope.ServiceProvider.GetRequiredService<ICommandLedger<ClientCommandLayer>>()
            .TakeAsync(principal, now, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask WaitAsync(Watcher watcher, DateTimeOffset? until, CancellationToken cancellationToken) {
        if (until is not { } at) {
            await watcher.Signals.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var delay = at - _time.GetUtcNow();
        if (delay <= TimeSpan.Zero) return;
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var signalled = watcher.Signals.Reader.WaitToReadAsync(either.Token).AsTask();
        await Task.WhenAny(signalled, Task.Delay(delay, _time, either.Token)).ConfigureAwait(false);
        await either.CancelAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private void Add(Watcher watcher) {
        var key = ClientCommandLayer.Key(watcher.Principal);
        bool isFirst;
        lock (_watchers) {
            isFirst = _watchers.Count == 0;
            if (!_watchers.TryGetValue(key, out var same)) _watchers[key] = same = [];
            same.Add(watcher);
            // From the first watcher on: with several nodes, one on which nobody watches holds no connection for it. Once the node
            // listens it looks again, so a change since the watcher's first look is found.
            _listening ??= _hints.Listen(ClientCommandWakes.Channel, this);
        }

        if (isFirst) Listening();
    }

    private void Remove(Watcher watcher) {
        var key = ClientCommandLayer.Key(watcher.Principal);
        lock (_watchers)
            if (_watchers.TryGetValue(key, out var same) && same.Remove(watcher) && same.Count == 0)
                _watchers.Remove(key);
    }

    private static Channel<byte> NewSignal() {
        return Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    }

    private sealed class Watcher(CommandPrincipal principal) {
        private StrongBox<Guid>? _last;

        public CommandPrincipal Principal => principal;

        public Channel<byte> Signals { get; } = NewSignal();

        /// <summary>The command it was last given; a round reads it on another thread.</summary>
        public Guid? Last {
            get => Volatile.Read(ref _last)?.Value;
            set => Volatile.Write(ref _last, value is { } id ? new StrongBox<Guid>(id) : null);
        }

        public void Signal() {
            Signals.Writer.TryWrite(0);
        }
    }
}
