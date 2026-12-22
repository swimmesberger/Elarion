using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Elarion.Testing.Sql;

/// <summary>
/// The durable jobs of the host under test (spec 0068, FR-049): <see cref="EnqueuedAsync{TCommand}"/> lists what was
/// enqueued and committed, and <see cref="RunDueAsync(CancellationToken)"/> runs what is due on the calling test,
/// without waiting for a worker. <see cref="ElarionTestFixture.Jobs"/>, or <see cref="TenantStoreTestFixture.JobsIn"/>
/// for one tenant's store.
/// </summary>
/// <remarks>
/// <para>
/// The jobs are those of the job store of the package <c>Elarion.Jobs</c>, which the host under test composes; without
/// it every call throws and says so. The host's own worker must be off (<c>Elarion:Jobs:RunWorker</c> set to
/// <see langword="false"/>), or it would race the test for the jobs.
/// </para>
/// <para>
/// Both calls see what committed. A job enqueued in a <see cref="ElarionTestFixture.BeginScopeAsync">test scope</see>
/// is in the scope's transaction, which no worker sees: list it with <see cref="ElarionTestScope.Jobs"/>. To run it,
/// let the test commit (<see cref="ElarionTestFixture.RunInScopeAsync(Func{IServiceProvider, CancellationToken, Task}, System.Security.Claims.ClaimsPrincipal, CancellationToken)"/>,
/// an HTTP request) and call <see cref="RunDueAsync(CancellationToken)"/>, which commits too: the next test scope
/// starts from a reset, as after <see cref="ElarionTestFixture.ResetAsync"/>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Fact]
/// public async Task PlacingAnOrder_SendsTheConfirmation() {
///     await host.ResetAsync();
///     await host.RunInScopeAsync((services, ct) =&gt; services.GetRequiredService&lt;IHandlerSender&gt;()
///         .SendAsync(new PlaceOrder.Command("book"), ct).AsTask(), admin);   // a caller the operation admits
///
///     var mails = await host.Jobs.EnqueuedAsync&lt;SendConfirmation.Command&gt;();
///     mails.Should().ContainSingle(job =&gt; job.Command.Title == "book");
///
///     var runs = await host.Jobs.RunDueAsync();
///     runs.Should().OnlyContain(run =&gt; run.Succeeded);
/// }
/// </code>
/// </example>
public sealed class ElarionTestJobs {
    /// <summary>
    /// How many runs <see cref="RunDueAsync(CancellationToken)"/> makes before it gives up on a job that keeps
    /// enqueueing itself.
    /// </summary>
    public const int DefaultMaxRuns = 1000;

    private readonly ElarionTestFixture _fixture;
    private readonly string? _tenantId;

    internal ElarionTestJobs(ElarionTestFixture fixture, string? tenantId) {
        _fixture = fixture;
        _tenantId = tenantId;
    }

    /// <summary>
    /// The committed jobs of <typeparamref name="TCommand"/>, oldest first, whatever their state, each with its command
    /// read back as the worker would dispatch it. Jobs enqueued under a former name of the job are among them.
    /// </summary>
    /// <typeparam name="TCommand">The command of a job.</typeparam>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">
    /// The host composes no job store, or no composed job takes <typeparamref name="TCommand"/>.
    /// </exception>
    public async Task<IReadOnlyList<TestJob<TCommand>>> EnqueuedAsync<TCommand>(CancellationToken cancellationToken = default)
        where TCommand : class {
        var support = Support(_fixture.Services);
        await using var scope = _fixture.CreateScope(null, _tenantId);
        return TestJob<TCommand>.From(await support.ListAsync(scope.ServiceProvider, typeof(TCommand), cancellationToken));
    }

    /// <summary>
    /// The state the job <paramref name="jobId"/> saved last and committed (<see cref="IJobContext.SaveAsync{T}"/>), read
    /// back as <typeparamref name="TState"/>; <see langword="null"/> when it saved none or no such job is stored. Its
    /// progress is <see cref="JobInfo.Progress"/> of <see cref="TestJob{TCommand}.Info"/> and <see cref="TestJobRun.Job"/>.
    /// </summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <typeparam name="TState">The type the job saved its state as.</typeparam>
    /// <exception cref="InvalidOperationException">
    /// The host composes no job store, or <typeparamref name="TState"/> has no JSON metadata in the host's resolvers.
    /// </exception>
    public async Task<TState?> SavedStateAsync<TState>(Guid jobId, CancellationToken cancellationToken = default)
        where TState : class {
        var support = Support(_fixture.Services);
        await using var scope = _fixture.CreateScope(null, _tenantId);
        var json = await support.ReadStateAsync(scope.ServiceProvider, jobId, cancellationToken);
        return json is null
            ? null
            : System.Text.Json.JsonSerializer.Deserialize(json,
                scope.ServiceProvider.GetRequiredService<IElarionJsonSerialization>().GetTypeInfo<TState>());
    }

    /// <summary>
    /// Runs the due jobs on the calling test until none is due, one at a time in the order the job worker's claim takes
    /// them: the queue of the highest priority that has a due job first (<c>JobQueueOptions.Priority</c>, spec 0084), and
    /// inside it, and between queues of one priority, the job due first. Each runs through the job worker's own claim,
    /// scope, tenant, pipeline and end, and the call returns every attempt with how it ended. A
    /// handler's failure does not throw: it is an attempt with an <see cref="TestJobRun.Error"/>, and its job waits for a
    /// retry or ended as failed by its retry rules. Due is by the host's <see cref="TimeProvider"/>: a test that moves
    /// that clock makes a delayed job or a retry due, and a retry ten seconds away is not due before. So it is with a job
    /// that <see cref="JobError.RetryAfter"/> postponed and with the queue it holds.
    /// <para>
    /// A workflow run is a job: each run is an advance of it (spec 0083, FR-040). After each advance the run's method is
    /// replayed from its start against the run's record, and a method that asks for steps that differ from the record
    /// fails the test: the call throws, naming the step (FR-041).
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the claims, and the token of a running handler: its job then waits again and has used up no attempt, or
    /// ends as interrupted under <c>OnInterrupted.Fail</c>. Pass the test's own token, so a handler that hangs ends with
    /// the test's timeout.
    /// </param>
    /// <returns>Every attempt the call made, in order.</returns>
    /// <exception cref="InvalidOperationException">
    /// The host composes no job store; or it runs its own job worker; or <see cref="DefaultMaxRuns"/> runs were made and
    /// a job is still due, such as one that enqueues itself again whenever it runs. The message names the job. Or a
    /// workflow's method asked for steps that differ from its run's record; the message names the step.
    /// </exception>
    public Task<IReadOnlyList<TestJobRun>> RunDueAsync(CancellationToken cancellationToken = default) {
        return RunDueAsync(DefaultMaxRuns, cancellationToken);
    }

    /// <summary>Runs the due jobs as <see cref="RunDueAsync(CancellationToken)"/> does, with a limit of its own.</summary>
    /// <param name="maxRuns">How many runs the call makes before it gives up, at least one.</param>
    /// <param name="cancellationToken">Cancels the claims, and the token of a running handler.</param>
    /// <inheritdoc cref="RunDueAsync(CancellationToken)"/>
    public async Task<IReadOnlyList<TestJobRun>> RunDueAsync(int maxRuns, CancellationToken cancellationToken = default) {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRuns, 1);
        var services = _fixture.Services;
        var support = Support(services);
        // The runs commit: the next test scope starts from a reset.
        _fixture.MarkCommitted();
        var reports = await support.RunDueAsync(Scopes(services), maxRuns, cancellationToken);
        // Spec 0083, FR-041: a method that does not replay its record fails the test, not only its run.
        if (reports.FirstOrDefault(static report => report.Error?.Code == WorkflowErrors.ReplayDiffers) is { } differs)
            throw new InvalidOperationException(
                $"The workflow run {differs.Job.Id} ('{differs.Job.Name}') does not replay: {differs.Error!.Message}");

        return [.. reports.Select(static report => new TestJobRun {
            Job = report.Job, Command = report.Command, Attempt = report.Attempt, Error = report.Error,
            Postponed = report.Postponed
        })];
    }

    /// <summary>
    /// Moves the host's clock by <paramref name="by"/>, starts the schedules whose time came due (spec 0069, FR-031) and
    /// runs the due jobs as <see cref="RunDueAsync(CancellationToken)"/> does. A schedule starts only so in a test: the
    /// host's worker is off, and <see cref="RunDueAsync(CancellationToken)"/> leaves schedules alone, so a test of one
    /// command does not run the application's nightly work.
    /// </summary>
    /// <param name="by">How far the clock moves; zero starts what is due now.</param>
    /// <param name="cancellationToken">Cancels the claims, and the token of a running handler.</param>
    /// <returns>Every attempt the call made, in order.</returns>
    /// <remarks>
    /// The clock moves in one step: a schedule whose times passed more than once in it runs once, planned for the last of
    /// them, as after a downtime (<see cref="IJobContext.PlannedFor"/>). Move it in steps to see each run. The first call
    /// on a schedule that never ran creates its row: an interval starts at once, a cron expression at its next time after
    /// the clock.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The host's <see cref="TimeProvider"/> is not a <see cref="FakeTimeProvider"/>; or as for
    /// <see cref="RunDueAsync(CancellationToken)"/>.
    /// </exception>
    public async Task<IReadOnlyList<TestJobRun>> AdvanceAsync(TimeSpan by, CancellationToken cancellationToken = default) {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        var services = _fixture.Services;
        var support = Support(services);
        if (services.GetService<TimeProvider>() is not FakeTimeProvider clock)
            throw new InvalidOperationException(
                "The host's clock cannot be moved: register a FakeTimeProvider (Microsoft.Extensions.TimeProvider.Testing) "
                + "as the host's TimeProvider, started at a whole microsecond for PostgreSQL.");

        if (by > TimeSpan.Zero) clock.Advance(by);
        _fixture.MarkCommitted();
        await support.StartDueSchedulesAsync(Scopes(services), cancellationToken);
        return await RunDueAsync(DefaultMaxRuns, cancellationToken);
    }

    private IServiceScopeFactory Scopes(IServiceProvider services) {
        return _tenantId is null
            ? services.GetRequiredService<IServiceScopeFactory>()
            : new TenantScopes(services, _tenantId);
    }

    internal static IJobTestSupport Support(IServiceProvider services) {
        return services.GetService<IJobTestSupport>()
               ?? throw new InvalidOperationException(
                   "The host under test composes no job store, so it has no jobs to list or run. Reference the package "
                   + "Elarion.Jobs in the application (a host with a SQL database then registers it), or call "
                   + "AddElarionJobs in the host.");
    }

    // The scopes of one tenant's store, as the job worker gets them from the loop across stores.
    private sealed class TenantScopes(IServiceProvider root, string tenantId) : IServiceScopeFactory {
        public IServiceScope CreateScope() {
            var scope = root.CreateAsyncScope();
            try {
                var entered = scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenantId);
                return new TenantScope(scope, entered);
            }
            catch {
                scope.Dispose();
                throw;
            }
        }

        private sealed class TenantScope(AsyncServiceScope scope, IDisposable entered) : IServiceScope, IAsyncDisposable {
            public IServiceProvider ServiceProvider => scope.ServiceProvider;

            public void Dispose() {
                entered.Dispose();
                scope.Dispose();
            }

            public ValueTask DisposeAsync() {
                entered.Dispose();
                return scope.DisposeAsync();
            }
        }
    }
}

/// <summary>
/// The enqueued jobs a test scope sees on its own session (<see cref="ElarionTestScope.Jobs"/>): those its transaction
/// enqueued, before they are rolled back, and those that committed. Running them is not offered here: a worker reads
/// committed rows only, and would not see the scope's.
/// </summary>
public sealed class ElarionTestScopeJobs {
    private readonly IServiceProvider _services;

    internal ElarionTestScopeJobs(IServiceProvider services) {
        _services = services;
    }

    /// <summary>
    /// The jobs of <typeparamref name="TCommand"/> as the scope's session sees them, oldest first, each with its command
    /// read back as the worker would dispatch it.
    /// </summary>
    /// <typeparam name="TCommand">The command of a job.</typeparam>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">
    /// The host composes no job store, or no composed job takes <typeparamref name="TCommand"/>.
    /// </exception>
    public async Task<IReadOnlyList<TestJob<TCommand>>> EnqueuedAsync<TCommand>(CancellationToken cancellationToken = default)
        where TCommand : class {
        var support = ElarionTestJobs.Support(_services);
        return TestJob<TCommand>.From(await support.ListAsync(_services, typeof(TCommand), cancellationToken));
    }
}

/// <summary>An enqueued job, as <see cref="ElarionTestJobs.EnqueuedAsync{TCommand}"/> lists it.</summary>
/// <typeparam name="TCommand">The job's command.</typeparam>
public sealed record TestJob<TCommand> where TCommand : class {
    /// <summary>The job's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The command, read back from the store.</summary>
    public required TCommand Command { get; init; }

    /// <summary>Where the job stands.</summary>
    public required JobState State { get; init; }

    /// <summary>The time before which the job does not start, or did not start.</summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>Everything the store holds about the job, as <see cref="IJobs.GetAsync"/> answers it.</summary>
    public required JobInfo Info { get; init; }

    internal static IReadOnlyList<TestJob<TCommand>> From(IReadOnlyList<JobListing> listings) {
        return [.. listings.Select(static listing => new TestJob<TCommand> {
            Id = listing.Job.Id, Command = (TCommand)listing.Command, State = listing.Job.State, DueAt = listing.Job.DueAt,
            Info = listing.Job
        })];
    }
}

/// <summary>One attempt <see cref="ElarionTestJobs.RunDueAsync(CancellationToken)"/> made, and how it ended.</summary>
public sealed record TestJobRun {
    /// <summary>The job after the attempt: succeeded, failed, waiting for a retry, or another end.</summary>
    public required JobInfo Job { get; init; }

    /// <summary>The command the attempt ran; <see langword="null"/> when the stored command could not be read.</summary>
    public object? Command { get; init; }

    /// <summary>The attempt, starting at 1.</summary>
    public required int Attempt { get; init; }

    /// <summary>
    /// The error the attempt ended with: the one its handler answered, or an internal error that names the exception it
    /// threw. <see langword="null"/> when the handler succeeded.
    /// </summary>
    public AppError? Error { get; init; }

    /// <summary>
    /// Whether the attempt postponed its job: its handler answered <see cref="JobError.RetryAfter"/>, which is the
    /// <see cref="Error"/>, and the job waits for the delay without having used up an attempt
    /// (<see cref="JobInfo.Postponement"/>). An attempt that would have postponed the job past its
    /// <see cref="JobAttribute.MaxPostponed"/> is not: its job ended as failed.
    /// </summary>
    public bool Postponed { get; init; }

    /// <summary>Whether the handler succeeded and the job ended so.</summary>
    public bool Succeeded => Error is null && Job.State == JobState.Succeeded;
}
