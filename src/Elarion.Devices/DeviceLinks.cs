using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Elarion.AmbientTenant;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices;

/// <summary>
/// The links of this node, each with a loop that sends its device what is open (spec 0121, ADR-0280). A hint wakes a loop when
/// a change commits; every 30 seconds all of them are compared with the rows, because a hint can be lost between nodes. The only
/// node loses none and compares every few minutes (ADR-0322). Commands whose time is over are ended by the store.
/// </summary>
internal sealed class DeviceLinks : BackgroundService, IDeviceLinks, INodeHintListener {
    /// <summary>The channel of the hints: <c>w:{device}</c> wakes its link, <c>l:{number}:{device}</c> names its newest one.</summary>
    internal const string Channel = "elarion_device_links";

    /// <summary>How often the links are compared with the rows where another node may have changed them.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>The same on the only node.</summary>
    internal static readonly TimeSpan OnlyNodeInterval = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    // After a read that failed: the database was away, or another node sent the same device something.
    private static readonly TimeSpan ReadRetry = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, Link> _links = new(StringComparer.Ordinal);
    private readonly Channel<byte> _rounds = System.Threading.Channels.Channel.CreateBounded<byte>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private readonly INodeHints _hints;
    private readonly ILogger<DeviceLinks> _logger;
    private readonly DeviceOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private DateTimeOffset _nextPurge;

    public DeviceLinks(IServiceProvider services, IServiceScopeFactory scopeFactory, INodeHints hints,
        DeviceOptions options, TimeProvider time, ILogger<DeviceLinks> logger) {
        (_services, _scopeFactory, _options, _time, _logger, _hints) = (services, scopeFactory, options, time, logger, hints);
    }

    // Not a constructor parameter: the host creates this service before its start checks run, and a store that cannot be
    // created would then hide what they say about the host.
    private IDeviceLinkStore Store => _services.GetRequiredService<IDeviceLinkStore>();

    private TimeSpan Between => _hints.ReachesOtherNodes ? Interval : OnlyNodeInterval;

    /// <summary>The hint that wakes the link of a device.</summary>
    public static string WakeHint(string deviceId) {
        return "w:" + deviceId;
    }

    /// <inheritdoc />
    public async ValueTask<IDeviceLink> OpenAsync(DeviceIdentity device, IDeviceLinkTarget target,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(target);
        var number = await Store.NextLinkAsync(device.Id, cancellationToken).ConfigureAwait(false);
        var link = new Link(this, device, target, number);
        while (!_links.TryAdd(device.Id, link)) {
            if (!_links.TryGetValue(device.Id, out var other)) continue;
            if (other.Number > number) {
                link.Replace();
                return link;
            }

            if (!_links.TryUpdate(device.Id, link, other)) continue;
            other.Replace();
            break;
        }

        if (_hints.ReachesOtherNodes) _hints.Send(Channel, string.Create(CultureInfo.InvariantCulture, $"l:{number}:{device.Id}"));
        return link;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CanServeAsync(DeviceIdentity device, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(device);
        if (device.TenantId is null || _services.GetService<IStoreLoop>() is null) return true;

        await using var scope = _scopeFactory.CreateAsyncScope();
        try {
            using var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(device.TenantId);
            await scope.ServiceProvider.GetRequiredService<IDeviceOpenWorkStore>()
                .FindConfigurationAsync(device.Id, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            _logger.LogWarning(ex, "Device {DeviceId} is asked to come back: the store of its tenant is not available.", device.Id);
            return false;
        }
    }

    /// <inheritdoc />
    public void Received(string name) {
        if (name.StartsWith("w:", StringComparison.Ordinal)) {
            Wake(name[2..]);
            return;
        }

        var parts = name.Split(':', 3);
        if (parts is ["l", var text, var deviceId]
            && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && _links.TryGetValue(deviceId, out var link) && link.Number < number)
            link.Replace();
    }

    /// <inheritdoc />
    public void Listening() {
        _rounds.Writer.TryWrite(0);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        _ = Store; // a missing database registration stops the host here instead of being logged at each round
        var listening = _hints.Listen(Channel, this);
        var timer = _time.CreateTimer(static state => ((DeviceLinks)state!).Listening(), this, TimeSpan.Zero, Between);
        try {
            await foreach (var _ in _rounds.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // The host stops, and its connections end with it.
        }
        finally {
            await timer.DisposeAsync().ConfigureAwait(false);
            await listening.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>One round.</summary>
    internal async Task RunOnceAsync(CancellationToken cancellationToken) {
        var now = DeviceTimes.Now(_time);
        var links = _links.Values.ToArray();
        if (links.Length > 0) {
            await TryAsync(token => FindReplacedAsync(links, token), "The numbers of device links could not be read",
                cancellationToken).ConfigureAwait(false);
            await TryAsync(token => FindMissedAsync(links, token), "What is open for linked devices could not be read",
                cancellationToken).ConfigureAwait(false);
        }

        if (now < _nextPurge) return;
        _nextPurge = now + PurgeInterval;
        await TryAsync(token => Store.DeleteEndedAsync(now - _options.HistoryRetention, token),
            "Old device commands could not be deleted", cancellationToken).ConfigureAwait(false);
    }

    private void Wake(string deviceId) {
        if (_links.TryGetValue(deviceId, out var link)) link.Signal();
    }

    private async ValueTask FindReplacedAsync(Link[] links, CancellationToken cancellationToken) {
        var numbers = await Store.FindLinksAsync([.. links.Select(static link => link.Device.Id)], cancellationToken)
            .ConfigureAwait(false);
        foreach (var link in links)
            if (numbers.TryGetValue(link.Device.Id, out var newest) && newest > link.Number)
                link.Replace();
    }

    private async ValueTask FindMissedAsync(Link[] links, CancellationToken cancellationToken) {
        var open = (await Store.PeekAsync([.. links.Select(static link => link.Device)], cancellationToken)
            .ConfigureAwait(false)).ToDictionary(static peek => peek.DeviceId, StringComparer.Ordinal);
        foreach (var link in links)
            if (open.TryGetValue(link.Device.Id, out var peek) && link.IsMissing(peek))
                link.Signal();
    }

    private async ValueTask TryAsync(Func<CancellationToken, ValueTask> work, string failure,
        CancellationToken cancellationToken) {
        try {
            await work(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            _logger.LogWarning(ex, "{Failure}; it is tried again in {Interval}.", failure, Between);
        }
        catch (Exception) {
            // The host stops, whatever the database makes of that.
        }
    }

    private async ValueTask<(DeviceOpenWork Work, DateTimeOffset? LookAgainAt)> ReadAsync(DeviceIdentity device, long known,
        Guid? sent, CancellationToken cancellationToken) {
        await using var scope = _scopeFactory.CreateAsyncScope();
        using var tenant = TenantLabel.Enter(scope.ServiceProvider, device.TenantId);
        return await scope.ServiceProvider.GetRequiredService<DeviceOpenWorkReader>()
            .ReadAsync(device, known, sent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One link: whatever happens signals it, and its loop reads the rows and sends what it did not send yet.</summary>
    private sealed class Link : IDeviceLink {
        private readonly Channel<byte> _signals = System.Threading.Channels.Channel.CreateBounded<byte>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

        private readonly Task _loop;
        private readonly DeviceLinks _owner;
        private readonly CancellationTokenSource _stop = new();
        private readonly IDeviceLinkTarget _target;
        private int _disposed;
        private volatile bool _replaced;
        private volatile Sent? _sent;
        private Sent? _start;

        public Link(DeviceLinks owner, DeviceIdentity device, IDeviceLinkTarget target, long number) {
            (_owner, Device, _target, Number) = (owner, device, target, number);
            _loop = RunAsync(_stop.Token);
        }

        public DeviceIdentity Device { get; }

        public long Number { get; }

        public void Start(long? appliedConfiguration) {
            Volatile.Write(ref _start, new Sent(appliedConfiguration ?? 0, null));
            Signal();
        }

        public void Signal() {
            _signals.Writer.TryWrite(0);
        }

        public void Replace() {
            _replaced = true;
            Signal();
        }

        /// <summary>Whether something is open that was not sent here. A kind without a configuration wants version 1 too, for
        /// which the loop then finds nothing.</summary>
        public bool IsMissing(DeviceLinkPeek peek) {
            return _sent is { } sent && ((peek.Wanted > sent.Version && peek.Wanted > 1)
                                         || (peek.NextCommand is not null && peek.NextCommand != sent.Command));
        }

        public async ValueTask DisposeAsync() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _owner._links.TryRemove(KeyValuePair.Create(Device.Id, this));
            await _stop.CancelAsync().ConfigureAwait(false);
            await _loop.ConfigureAwait(false);
            _stop.Dispose();
        }

        private async Task RunAsync(CancellationToken cancellationToken) {
            try {
                DateTimeOffset? again = null;
                while (await WaitAsync(again, cancellationToken).ConfigureAwait(false)) {
                    if (_replaced) {
                        await _target.ReplacedAsync(cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (Interlocked.Exchange(ref _start, null) is { } start) _sent = start;
                    if (_sent is not { } sent) continue;
                    DeviceOpenWork work;
                    try {
                        (work, again) = await _owner.ReadAsync(Device, sent.Version, sent.Command, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
                        again = _owner._time.GetUtcNow() + ReadRetry;
                        _owner._logger.LogWarning(ex, "What is open for device {DeviceId} could not be read; it is tried again.",
                            Device.Id);
                        continue;
                    }

                    if (work.IsEmpty) continue;
                    await _target.SendAsync(work, cancellationToken).ConfigureAwait(false);
                    _sent = new Sent(work.Configuration?.Version ?? sent.Version, work.Command?.Id ?? sent.Command);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                // The connection ended.
            }
            catch (Exception ex) {
                // What was not reported back is sent again when the device says hello.
                _owner._logger.LogInformation(ex, "Link {Number} of device {DeviceId} cannot be sent to any more.", Number,
                    Device.Id);
            }
        }

        private async ValueTask<bool> WaitAsync(DateTimeOffset? until, CancellationToken cancellationToken) {
            if (until is not { } at) {
                await _signals.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }

            var delay = at - _owner._time.GetUtcNow();
            if (delay > TimeSpan.Zero) {
                using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var signalled = _signals.Reader.WaitToReadAsync(either.Token).AsTask();
                await Task.WhenAny(signalled, Task.Delay(delay, _owner._time, either.Token)).ConfigureAwait(false);
                await either.CancelAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            _signals.Reader.TryRead(out _);
            return true;
        }

        /// <summary>The configuration version the device has or was sent, and the command it was last sent.</summary>
        private sealed record Sent(long Version, Guid? Command);
    }
}
