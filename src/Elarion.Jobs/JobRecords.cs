using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Jobs;

/// <summary>The reads of a job's record together with what the queue knows of its message.</summary>
internal static class JobRecords {
    /// <summary>
    /// The job with the id, if a caller with the label sees it (spec 0068, FR-051): a job of another label, or of none,
    /// does not exist for a caller with one (ADR-0224).
    /// </summary>
    public static Task<JobRow?> FindAsync(JobStoreCall store, Guid id, string? tenant, CancellationToken ct,
        SqlStatement? forUpdate = null) {
        return store.Session.QueryFirstOrDefaultAsync<JobRow>(
            $"""
             SELECT {JobTables.Columns} FROM {store.Tables.Jobs}
             WHERE id = {id}{TenantLabel.Matches(tenant)}{forUpdate ?? SqlStatement.Empty}
             """, ct);
    }

    /// <summary>The jobs as a caller sees them, in the order of <paramref name="rows"/>.</summary>
    public static async Task<JobInfo[]> DescribeAsync(JobStoreCall store, JobCatalog catalog, IReadOnlyList<JobRow> rows,
        CancellationToken ct) {
        var messages = await MessagesAsync(store, [.. rows.Where(static row => row.IsOpen).Select(static row => row.Id)], ct)
            .ConfigureAwait(false);
        // A job that ended between the two reads has no message any more, and its record says how.
        Guid[] ended = [.. rows.Where(row => row.IsOpen && !messages.ContainsKey(row.Id)).Select(static row => row.Id)];
        var again = ended.Length == 0
            ? []
            : (await store.Session.QueryAsync<JobRow>(
                    $"SELECT {JobTables.Columns} FROM {store.Tables.Jobs} WHERE id IN {ended}", ct)
                .ConfigureAwait(false)).ToDictionary(static row => row.Id);
        return [
            .. rows.Select(row => again.GetValueOrDefault(row.Id, row).ToInfo(catalog, messages.GetValueOrDefault(row.Id)))
        ];
    }

    /// <summary>The messages of open jobs, by id.</summary>
    public static async Task<Dictionary<Guid, MessageInfo>> MessagesAsync(JobStoreCall store, IReadOnlyCollection<Guid> ids,
        CancellationToken ct) {
        if (ids.Count == 0) return [];

        var found = await store.Queue.FindAsync(ids, ct).ConfigureAwait(false);
        return found.ToDictionary(static message => message.Id);
    }

    /// <summary>
    /// The waiting jobs of a key and exactly one label, under the job's name and its former ones: one at most, where the
    /// job lets one of a key wait.
    /// </summary>
    public static async Task<IReadOnlyList<(JobRow Row, MessageInfo Message)>> WaitingAsync(JobStoreCall store, JobDescriptor job,
        string? key, string? tenant, CancellationToken ct) {
        var stored = JobMessages.KeyOf(key);
        var messages = stored is not null
            ? await store.Queue.FindAsync(JobMessages.NameOf(job.Name), stored, ct).ConfigureAwait(false)
            : await store.Queue.ListAsync(new MessageFilter {
                Names = [.. JobMessages.NamesOf(job)], States = [MessageState.Waiting], Limit = 1000
            }, ct).ConfigureAwait(false);
        var waiting = messages.Where(static message => message.State == MessageState.Waiting)
            .ToDictionary(static message => message.Id);
        if (waiting.Count == 0) return [];

        var rows = await store.Session.QueryAsync<JobRow>(
                $"""
                 SELECT {JobTables.Columns} FROM {store.Tables.Jobs}
                 WHERE id IN {waiting.Keys.ToArray()} AND coalesce(tenant_id, '') = {tenant ?? ""}
                 """, ct)
            .ConfigureAwait(false);
        return [.. rows.Select(row => (row, waiting[row.Id])).OrderBy(static job => job.Item2.DueAt).ThenBy(static job => job.row.Id)];
    }

    /// <summary>The job's name and its former ones, or only <paramref name="stored"/> for a job this build does not know.</summary>
    public static IReadOnlyCollection<string> NamesOf(JobDescriptor? job, string stored) {
        return job is null ? [stored] : [job.Name, .. job.Aliases];
    }
}

/// <summary>How a job is written as a message of the queue (ADR-0275, point 12).</summary>
internal static class JobMessages {
    /// <summary>What the names and keys of jobs begin with, so they meet no other consumer's.</summary>
    public const string Prefix = "job:";

    public static string NameOf(string job) => Prefix + job;

    /// <summary>Whether a message of the name <paramref name="message"/> is a job.</summary>
    public static bool IsJob(string message) => message.StartsWith(Prefix, StringComparison.Ordinal);

    public static IEnumerable<string> NamesOf(JobDescriptor job) => job.Aliases.Prepend(job.Name).Select(NameOf);

    public static string? KeyOf(string? key) => key is null ? null : Prefix + key;

    /// <summary>The job's name a message carries.</summary>
    public static string JobOf(string message) {
        return IsJob(message) ? message[Prefix.Length..] : message;
    }

    /// <summary>The message of the job of <paramref name="row"/>.</summary>
    /// <param name="job">Its descriptor, or <see langword="null"/> for a job this build does not know.</param>
    /// <param name="row">Its record.</param>
    /// <param name="dueAt">When it is due.</param>
    public static StoredMessage Of(JobDescriptor? job, JobRow row, DateTimeOffset dueAt) {
        return new StoredMessage {
            Id = row.Id,
            Name = NameOf(row.Name),
            Queue = row.Queue,
            Role = row.Role,
            Body = row.Command,
            DueAt = dueAt,
            Key = KeyOf(row.JobKey),
            InOrder = job?.InOrder == true,
            ContinueAfterFailure = job?.ContinueAfterFailure == true,
            OneWaiting = job is null ? OneWaiting.No : RuleOf(job)
        };
    }

    public static OneWaiting RuleOf(JobDescriptor job) {
        return job.WhenWaiting switch {
            WhenWaiting.Add => OneWaiting.No,
            WhenWaiting.Keep => OneWaiting.Keep,
            _ => OneWaiting.Replace
        };
    }
}
