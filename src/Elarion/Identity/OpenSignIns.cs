using System.Security.Claims;
using System.Threading.Channels;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Identity;

/// <summary>
/// The list of what this node holds open for signed-in principals, and the service that asks the sign-in checks about it:
/// when something opens, when an id arrives, and about everything at an interval, because an id can be lost and most changes
/// are never announced (spec 0141, ADR-0290).
/// </summary>
/// <remarks>
/// What opens is entered first and asked about after that, so a change that commits after the checks have read finds it in the
/// list. Without a registered check nothing is entered, and while nothing is open no timer runs and no check is asked. The node
/// listens for hints from the first time something opens, once the host has started: without its loops nobody would read
/// what it hears, and with several nodes listening costs a database connection.
/// </remarks>
internal sealed class OpenSignIns(
    IServiceProvider services,
    IServiceScopeFactory scopeFactory,
    IEnumerable<SignInCheckDescriptor> checks,
    TimeProvider? timeProvider = null,
    ClaimsCurrentUserOptions? currentUser = null,
    INodeHints? hints = null,
    ILogger<OpenSignIns>? logger = null) : BackgroundService, IOpenSignIns, INodeHintListener {
    /// <summary>The channel of the hints, each the id of a user whose sign-in changed.</summary>
    internal const string Channel = "elarion_sign_ins";

    /// <summary>How often everything is asked about. The spec allows 60 seconds, the reads and the end included.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(50);

    // The principals of so many ids go into one question, so that a check that reads them one by one can answer in time.
    private const int IdsPerQuestion = 100;
    private const int QuestionsAtOnce = 4;

    private readonly SignInCheckDescriptor[] _checks = [.. checks];
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger<OpenSignIns>.Instance;
    private readonly Lock _gate = new();
    private readonly HashSet<Entry> _open = [];
    private ITimer? _timer;
    private IAsyncDisposable? _listening;
    private bool _running;
    private volatile bool _isEntering;

    private readonly Channel<string> _changed = System.Threading.Channels.Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true });

    // One waiting round is enough: it looks at everything.
    private readonly Channel<bool> _rounds = System.Threading.Channels.Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>
    /// How long a check may take to answer, on the real clock whatever the host's: it guards against a database that hangs.
    /// </summary>
    internal TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How many entries there are, for the tests.</summary>
    internal int Count {
        get {
            lock (_gate) return _open.Count;
        }
    }

    /// <inheritdoc />
    public async ValueTask<IOpenSignIn?> OpenAsync(ClaimsPrincipal principal, string what,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentException.ThrowIfNullOrEmpty(what);
        if (_checks.Length == 0 || !principal.Identities.Any(static identity => identity.IsAuthenticated))
            return Unchecked.Instance;

        var entry = new Entry(this, principal, what, IdsOf(principal));
        Enter(entry);
        try {
            await AskAsync([entry], cancellationToken).ConfigureAwait(false);
        }
        catch {
            entry.Dispose();
            throw;
        }

        return entry.TryStart() ? entry : null;
    }

    /// <inheritdoc />
    public void AskAgain(string userId) {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        // A hint reaches this node as well, once it listens.
        if (hints is not null) hints.Send(Channel, userId);
        else Received(userId);
    }

    /// <inheritdoc />
    public void Received(string text) {
        _changed.Writer.TryWrite(text);
    }

    /// <inheritdoc />
    public void Listening() {
        // Heard from before anything was asked about: what is opening is entered already and asked about next.
        if (!_isEntering) AskAll();
    }

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken) {
        lock (_gate) {
            _running = true;
            // Something may have opened before.
            if (_open.Count > 0) Watch();
        }

        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        // Two loops, so that a round over everything does not keep an id waiting.
        try {
            await Task.WhenAll(AskChangedAsync(stoppingToken), AskAllAsync(stoppingToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // The host stops, and what is open ends with it.
        }
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken) {
        ITimer? timer;
        IAsyncDisposable? listening;
        lock (_gate) {
            _running = false;
            (timer, _timer) = (_timer, null);
            (listening, _listening) = (_listening, null);
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (timer is not null) await timer.DisposeAsync().ConfigureAwait(false);
        if (listening is not null) await listening.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override void Dispose() {
        lock (_gate) {
            _running = false;
            _timer?.Dispose();
            _timer = null;
        }

        base.Dispose();
    }

    private void AskAll() {
        _rounds.Writer.TryWrite(true);
    }

    private async Task AskChangedAsync(CancellationToken stoppingToken) {
        while (await _changed.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false)) {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            while (_changed.Reader.TryRead(out var id)) ids.Add(id);
            await AskAsync(Entries(entry => Array.Exists(entry.Ids, ids.Contains)), stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task AskAllAsync(CancellationToken stoppingToken) {
        while (await _rounds.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false)) {
            _rounds.Reader.TryRead(out _);
            await AskAsync(Entries(static _ => true), stoppingToken).ConfigureAwait(false);
        }
    }

    private List<Entry> Entries(Predicate<Entry> which) {
        lock (_gate) return [.. _open.Where(entry => which(entry))];
    }

    private void Enter(Entry entry) {
        lock (_gate) {
            _open.Add(entry);
            if (!_running || _open.Count != 1) return;

            _isEntering = true;
            Watch();
            _isEntering = false;
        }
    }

    // Under the gate, when the list is no longer empty.
    private void Watch() {
        _timer ??= OwnFlow.Start(this, static self => self._time.CreateTimer(
            static state => ((OpenSignIns)state!).AskAll(), self, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));
        _timer.Change(Interval, Interval);
        _listening ??= hints?.Listen(Channel, this);
    }

    private void Leave(Entry entry) {
        lock (_gate) {
            if (_open.Remove(entry) && _open.Count == 0) _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    // Asks every check about the entries and ends those whose sign-in one of them no longer accepts. Throws only when the
    // caller's token is cancelled.
    private async Task AskAsync(List<Entry> entries, CancellationToken cancellationToken) {
        if (entries.Count == 0) return;
        await FindTenantsAsync(entries, cancellationToken).ConfigureAwait(false);

        var questions =
            from tenant in entries.Where(static entry => entry.HasTenant).GroupBy(static entry => entry.TenantId, StringComparer.Ordinal)
            // The entries of one id stay together, so a check that reads person by person reads each once.
            from ids in tenant.GroupBy(static entry => entry.Ids.FirstOrDefault(), StringComparer.Ordinal).Chunk(IdsPerQuestion)
            from check in _checks
            select (Check: check, Tenant: tenant.Key, Entries: ids.SelectMany(static id => id).ToList());

        await Parallel.ForEachAsync(questions,
            new ParallelOptions { MaxDegreeOfParallelism = QuestionsAtOnce, CancellationToken = cancellationToken },
            async (question, ct) => await AskAsync(question.Check, question.Tenant, question.Entries, ct)
                .ConfigureAwait(false)).ConfigureAwait(false);
    }

    private async Task AskAsync(SignInCheckDescriptor check, string? tenant, List<Entry> entries,
        CancellationToken cancellationToken) {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waiting.CancelAfter(AnswerTimeout);
        IReadOnlyCollection<ClaimsPrincipal> ended;
        var answer = AnswerAsync(check, tenant, entries, waiting.Token);
        try {
            // Not awaited past the timeout, should the check not look at its token. It keeps its scope until it returns.
            ended = await answer.WaitAsync(waiting.Token).ConfigureAwait(false);
        }
        catch (Exception ex) {
            // One that still runs may fail later: that it did not answer is said here already.
            _ = answer.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            cancellationToken.ThrowIfCancellationRequested();
            SignInTelemetry.RecordFailed(check.Name);
            _logger.LogWarning(ex,
                "The sign-in check {Check} did not answer about {Count} open connections and streams; none of them ends, and it "
                + "is asked again within {Interval}.", check.Name, entries.Count, Interval);
            return;
        }

        if (ended.Count == 0) return;
        var named = new HashSet<ClaimsPrincipal>(ended, ReferenceEqualityComparer.Instance);
        foreach (var entry in entries)
            if (named.Contains(entry.Principal))
                entry.End(() => {
                    SignInTelemetry.RecordEnded(check.Name);
                    _logger.LogInformation("Ending {What} of {UserId}: {Check} says that its sign-in no longer holds.",
                        entry.What, entry.Ids.FirstOrDefault(), check.Name);
                });
    }

    // Found when it is asked and not when it is entered: a resolver of the application that fails must not keep an entry out of the
    // list. It is tried again with the next question.
    private async Task FindTenantsAsync(List<Entry> entries, CancellationToken cancellationToken) {
        foreach (var entry in entries) {
            if (entry.HasTenant) continue;
            cancellationToken.ThrowIfCancellationRequested();
            try {
                entry.SetTenant(await TenantOfAsync(entry.Principal).ConfigureAwait(false));
            }
            catch (Exception ex) {
                _logger.LogWarning(ex, "The tenant of {What} of {UserId} could not be found; its sign-in is checked again within "
                    + "{Interval}.", entry.What, entry.Ids.FirstOrDefault(), Interval);
            }
        }
    }

    // On the pool, so that a check that blocks its thread cannot keep the caller past the timeout either.
    private Task<IReadOnlyCollection<ClaimsPrincipal>> AnswerAsync(SignInCheckDescriptor check, string? tenant,
        List<Entry> entries, CancellationToken cancellationToken) {
        return Task.Run(async () => {
            await using var scope = scopeFactory.CreateAsyncScope();
            using var entered = tenant is null
                ? null
                : scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenant);
            return await check.Create(scope.ServiceProvider)
                .FindEndedAsync(entries.ConvertAll(static entry => entry.Principal), cancellationToken)
                .ConfigureAwait(false);
        }, cancellationToken);
    }

    // The tenant a request of the principal has: resolved in a scope that is seeded with it, as a dispatch is.
    private async ValueTask<string?> TenantOfAsync(ClaimsPrincipal principal) {
        var context = new DispatchScopeContext();
        context.Set(principal);
        await using var scope = services.CreateDispatchScope(context);
        return scope.ServiceProvider.GetService<ITenantContext>()?.TenantId;
    }

    // Every id the principal may be meant by: what ICurrentUser reads, and the two claim types an id usually has. An id too
    // many costs a read, because the checks decide.
    private string[] IdsOf(ClaimsPrincipal principal) {
        var ids = new List<string>(1);
        foreach (var type in (ReadOnlySpan<string>)
                 [currentUser?.UserIdClaimType ?? "sub", "sub", ClaimTypes.NameIdentifier])
            foreach (var claim in principal.FindAll(type))
                if (!ids.Contains(claim.Value)) ids.Add(claim.Value);
        return [.. ids];
    }

    private sealed class Entry(OpenSignIns owner, ClaimsPrincipal principal, string what, string[] ids)
        : IOpenSignIn {
        // Never disposed: it has no timer, and an end that comes with the disposal of the entry must not throw.
        private readonly CancellationTokenSource _ended = new();
        private int _state; // 0 = opening, 1 = open, 2 = over
        private volatile bool _hasTenant;

        public ClaimsPrincipal Principal { get; } = principal;
        public string What { get; } = what;
        public string[] Ids { get; } = ids;
        public string? TenantId { get; private set; }
        public bool HasTenant => _hasTenant;
        public CancellationToken Ended => _ended.Token;

        public void SetTenant(string? tenantId) {
            TenantId = tenantId;
            _hasTenant = true;
        }

        /// <summary>It is open from now on, unless its sign-in ended while it was opening.</summary>
        public bool TryStart() {
            return Interlocked.CompareExchange(ref _state, 1, 0) == 0;
        }

        /// <summary>Ends it after <paramref name="telling"/> it; nothing happens when it is over already.</summary>
        public void End(Action telling) {
            var before = Interlocked.Exchange(ref _state, 2);
            if (before == 2) return;
            owner.Leave(this);
            telling();
            // While it opens, OpenAsync says so. Not on this thread: what ends may run code of the application.
            if (before == 1) _ = CancelAsync();
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref _state, 2) != 2) owner.Leave(this);
        }

        private async Task CancelAsync() {
            try {
                await _ended.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex) {
                owner._logger.LogWarning(ex, "Ending {What} failed.", What);
            }
        }
    }

    /// <summary>What nobody asks about: no check is registered, or nobody signed in.</summary>
    private sealed class Unchecked : IOpenSignIn {
        public static readonly Unchecked Instance = new();

        public CancellationToken Ended => CancellationToken.None;

        public void Dispose() {
        }
    }
}
