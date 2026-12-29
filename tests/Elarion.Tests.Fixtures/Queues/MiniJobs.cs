using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Queues;

/// <summary>
/// A job layer on the queue (ADR-0275, point 12), as small as it can be: a record that outlives the message, and a message
/// with the record's id. It runs the generated <c>[Job]</c> handlers and uses nothing of the queue but its public contracts.
/// </summary>
public sealed class MiniJobs(
    ISqlSession session, IUnitOfWork unitOfWork, IQueueStore queue, IEnumerable<JobDescriptor> jobs, IElarionJsonSerialization json) {
    public const string CreateTable =
        """
        CREATE TABLE IF NOT EXISTS mini_jobs (
            id uuid PRIMARY KEY, name text NOT NULL, command text NOT NULL, state text NOT NULL, attempts integer NOT NULL, error text)
        """;

    // The queue's names are one space, so a layer puts its own in front.
    private const string Prefix = "job:";

    public async Task<Guid> EnqueueAsync(object command, DateTimeOffset? dueAt = null, CancellationToken ct = default) {
        var job = jobs.Single(job => job.CommandType == command.GetType());
        var id = Guid.CreateVersion7();
        var body = job.Serialize(command, json.Options);
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct);
        await session.ExecuteAsync(
            $"""
             INSERT INTO mini_jobs (id, name, command, state, attempts)
             VALUES ({id}, {job.Name}, {body}, 'open', 0)
             """, ct);
        await queue.EnqueueAsync(new StoredMessage { Id = id, Name = Prefix + job.Name, Body = body, DueAt = dueAt }, ct);
        await scope.CommitAsync(ct);
        return id;
    }

    /// <summary>The state a status page shows: the record's once the job ended, the message's before.</summary>
    public async Task<string?> StateAsync(Guid id, CancellationToken ct = default) {
        // The message first: one that ends between the two reads is then found ended in the record.
        var message = (await queue.FindAsync([id], ct)).SingleOrDefault();
        var record = await session.QueryValueOrDefaultAsync<string?>($"SELECT state FROM mini_jobs WHERE id = {id}", ct);
        return record is not "open" ? record : message?.State.ToString().ToLowerInvariant() ?? record;
    }

    public Task<MessageChange> CancelAsync(Guid id, CancellationToken ct = default) {
        return queue.CancelAsync(id, ct).AsTask();
    }

    public async Task<MessageChange> RetryAsync(Guid id, CancellationToken ct = default) {
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct);
        var change = await queue.RetryAsync(id, ct);
        if (change == MessageChange.Made)
            await session.ExecuteAsync($"UPDATE mini_jobs SET state = 'open', error = NULL WHERE id = {id}", ct);
        await scope.CommitAsync(ct);
        return change;
    }

    /// <summary>Makes every registered job the consumer of its messages.</summary>
    public static void Add(IServiceCollection services) {
        foreach (var job in services.Select(static d => d.ImplementationInstance).OfType<JobDescriptor>().ToArray())
            services.AddSingleton(Describe(job));
        services.AddScoped<MiniJobs>();
        services.AddScoped<IJobContext, MiniJobContext>();
    }

    private static QueueHandlerDescriptor Describe(JobDescriptor job) {
        return new QueueHandlerDescriptor {
            Name = Prefix + job.Name,
            Aliases = [.. job.Aliases.Select(static alias => Prefix + alias)],
            MaxAttempts = 3,
            // The message carries the command, though the record has it too: reading it there is a round trip per job.
            OpenAsync = (services, messages, _) => new ValueTask<object>(
                job.Deserialize(messages[0].Body, services.GetRequiredService<IElarionJsonSerialization>().Options)),
            DispatchAsync = job.DispatchAsync,
            EndedAsync = static async (services, end, ct) => {
                var state = end.Outcome switch {
                    MessageOutcome.Done => "succeeded",
                    MessageOutcome.Cancelled => "cancelled",
                    _ => "failed"
                };
                await services.GetRequiredService<ISqlSession>().ExecuteAsync(
                    $"UPDATE mini_jobs SET state = {state}, attempts = {end.Attempts}, error = {end.Error?.Message} WHERE id = {end.Id}", ct);
            }
        };
    }
}

/// <summary>The job's context, read from the message's: one id for both.</summary>
internal sealed class MiniJobContext(IMessageContext message) : IJobContext {
    public bool IsJob => message.MessageId is not null;
    public Guid? JobId => message.MessageId;
    public int Attempt => message.Attempt;
    public DateTimeOffset? PlannedFor => null;
    public Type? CommandType => null;
    public string? ScheduledInEveryStore => null;
    public ValueTask ReportAsync(int? percent, string? text, CancellationToken ct = default) => ValueTask.CompletedTask;
    public ValueTask SaveAsync<T>(T state, CancellationToken ct = default) where T : class => throw new NotSupportedException();
    public ValueTask<T?> LoadAsync<T>(CancellationToken ct = default) where T : class => throw new NotSupportedException();
}
