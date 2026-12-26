using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Jobs;

/// <summary>One attempt of a job, from the opening of its message to the end that is written for it.</summary>
/// <param name="id">The job's id.</param>
/// <param name="job">Its descriptor.</param>
/// <param name="command">Its command, or <see langword="null"/> when the stored one cannot be read.</param>
/// <param name="unreadable">Why it cannot be read.</param>
internal sealed class JobAttempt(Guid id, JobDescriptor job, object? command, AppError? unreadable) : IRequestEnvelope {
    public Guid Id { get; } = id;

    public JobDescriptor Job { get; } = job;

    public object? Command { get; } = command;

    public AppError? Unreadable { get; } = unreadable;

    public long Started { get; } = Stopwatch.GetTimestamp();

    /// <summary>The run, once its handler was called.</summary>
    public JobRun? Run { get; set; }

    /// <summary>Its progress, once its handler was called.</summary>
    public JobProgressReporter? Progress { get; set; }

    /// <summary>What the handler gets: the event of a delivery, and otherwise the command.</summary>
    object IRequestEnvelope.Request => Command switch {
        EventDelivery delivery => delivery.Event,
        null => this,
        _ => Command
    };
}

/// <summary>Where one run keeps its progress and its state: the record of its job (spec 0082).</summary>
/// <remarks>
/// <para>
/// <b>State.</b> Saved and loaded on the scope's session, so in a job that runs in the command transaction the state commits or
/// rolls back with the attempt. A save first makes sure that the message is still this run's, so a run that another node took
/// over changes nothing.
/// </para>
/// <para>
/// <b>Progress.</b> Never in the handler's transaction: it is seen while the job runs and stays when the attempt fails. Each
/// write is one update on a connection of its own. It must never wait for the run's own transaction, which may wait for it: on
/// PostgreSQL it skips a record that transaction holds, after a save, and on SQLite, whose one writer is the open transaction,
/// it writes nothing while there is one. The report then stays held back, for the next try or the end of the attempt.
/// </para>
/// </remarks>
internal sealed class JobRunStore : IJobRunStore, IDisposable {
    private readonly IServiceProvider _services;
    private readonly ISqlSession _session;
    private readonly JobTables _tables;
    private readonly JobAttempt _call;
    private readonly Func<IServiceProvider, Func<IServiceProvider, Task<bool>>, Task<bool>> _apart;
    private readonly JobProgressReporter _progress;
    private readonly Action<JobProgressValue>? _written;

    /// <param name="store">The store the job runs in.</param>
    /// <param name="call">The attempt.</param>
    /// <param name="time">The application's clock, which stamps the reports.</param>
    /// <param name="logger">Told of a report that could not be written.</param>
    /// <param name="apart">Runs a write on another connection to the same store.</param>
    /// <param name="written">Told of a report that was written, or <see langword="null"/>.</param>
    public JobRunStore(JobStoreCall store, JobAttempt call, TimeProvider time, ILogger logger,
        Func<IServiceProvider, Func<IServiceProvider, Task<bool>>, Task<bool>> apart, Action<JobProgressValue>? written) {
        _services = store.Services;
        _session = store.Session;
        _tables = store.Tables;
        _call = call;
        _apart = apart;
        _written = written;
        _progress = new JobProgressReporter(time, IJobContext.ProgressInterval, WriteProgressAsync, logger);
        call.Progress = _progress;
    }

    /// <inheritdoc />
    public ValueTask ReportAsync(int? percent, string? text, CancellationToken ct) {
        return _progress.ReportAsync(percent, text, ct);
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync<T>(T state, CancellationToken ct) where T : class {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, TypeInfo<T>("save"));
        if (bytes.Length > IJobContext.MaxStateBytes)
            throw new ArgumentException(
                $"The state of the job '{_call.Job.Name}' is {bytes.Length.ToString("N0", CultureInfo.InvariantCulture)} bytes "
                + $"as JSON, over the limit of {IJobContext.MaxStateBytes.ToString("N0", CultureInfo.InvariantCulture)} "
                + "bytes (64 KB); nothing was saved. Keep a cursor in the state, such as the last page done, and the "
                + "results in the application's tables.", nameof(state));

        var text = Encoding.UTF8.GetString(bytes);
        await using var unit = await _services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct)
            .ConfigureAwait(false);
        await _services.GetRequiredService<IMessageContext>().EnsureHeldAsync(ct).ConfigureAwait(false);
        await _session.ExecuteAsync($"UPDATE {_tables.Jobs} SET saved_state = {text} WHERE id = {_call.Id}", ct).ConfigureAwait(false);
        await unit.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<T?> LoadAsync<T>(CancellationToken ct) where T : class {
        var info = TypeInfo<T>("load");
        var text = await _session.QueryValueOrDefaultAsync<string?>(
                $"SELECT saved_state FROM {_tables.Jobs} WHERE id = {_call.Id}", ct)
            .ConfigureAwait(false);
        return text is null ? null : JsonSerializer.Deserialize(text, info);
    }

    /// <inheritdoc />
    public void Dispose() {
        _progress.Dispose();
    }

    // The application's metadata, as a command's: no reflection, and an error that names the job when there is none.
    private JsonTypeInfo<T> TypeInfo<T>(string what) {
        try {
            return _services.GetRequiredService<IElarionJsonSerialization>().GetTypeInfo<T>();
        }
        catch (InvalidOperationException ex) {
            throw new InvalidOperationException(
                $"The job '{_call.Job.Name}' cannot {what} its state as '{typeof(T).FullName}': {ex.Message}", ex);
        }
    }

    private async Task<bool> WriteProgressAsync(JobProgressValue progress, CancellationToken ct) {
        var provider = StoreDatabase.PostgreSqlOrSqlite(await _session.GetConnectionAsync(ct).ConfigureAwait(false),
            Migrations.JobsMigrations.StoreName);
        // SQLite has one writer: a write on another connection waits for the run's open transaction, which may be waiting for
        // this write.
        if (provider == StoreProvider.Sqlite && _session.CurrentTransaction is not null) return false;

        // The attempt is part of the condition: a run that lost its job must not write over the reports of the next one.
        var row = provider == StoreProvider.PostgreSql
            ? new SqlStatement($"(SELECT id FROM {_tables.Jobs} WHERE id = {_call.Id} AND state = {JobStates.Open} FOR NO KEY UPDATE SKIP LOCKED)")
            : new SqlStatement($"{_call.Id} AND state = {JobStates.Open}");
        var attempt = _services.GetRequiredService<IMessageContext>().Attempt;
        var written = await _apart(_services, async services => {
            // A run that lost its message must not write over the reports of the next one.
            if (await services.GetRequiredService<IQueueStore>().FindAsync([_call.Id], ct).ConfigureAwait(false)
                    is not [{ State: MessageState.Running } message] || message.Attempts != attempt)
                return false;

            return await services.GetRequiredService<ISqlSession>().ExecuteAsync(
                    $"""
                     UPDATE {_tables.Jobs}
                     SET progress_percent = {progress.Percent}, progress_text = {progress.Text}, progress_on_utc = {progress.ReportedAt}
                     WHERE id = {row}
                     """, ct)
                .ConfigureAwait(false) == 1;
        }).ConfigureAwait(false);
        if (written) _written?.Invoke(progress);
        return written;
    }
}

/// <summary>A progress report of a run (spec 0082).</summary>
/// <param name="Percent">How far the job is.</param>
/// <param name="Text">What it does.</param>
/// <param name="ReportedAt">When the handler reported it, on the application's clock.</param>
internal sealed record JobProgressValue(int? Percent, string? Text, DateTimeOffset ReportedAt);
