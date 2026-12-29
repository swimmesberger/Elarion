using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;

namespace Elarion.Jobs.Operations;

/// <summary>Which dead messages a list or a retry by filter takes; the parts are optional and narrow each other.</summary>
public sealed record DeadMessageFilter {
    /// <summary>The messages of one name, as the list shows it: <c>event:orders.mail</c> for the deliveries to a consumer.</summary>
    [Description("The messages of one name, as the list shows it, such as event:orders.mail.")]
    public string? Name { get; init; }

    /// <summary>The messages of one queue; <c>events</c> holds the deliveries of integration events.</summary>
    [Description("The messages of one queue; events holds the deliveries of integration events.")]
    public string? Queue { get; init; }

    /// <summary>Whether no part is set: a filter that takes every dead message.</summary>
    internal bool IsEmpty => Name is null && Queue is null;

    // A job's message is left out: the job is what an operator sees and retries.
    internal MessageFilter ToMessages(int limit, Guid? before = null, Guid? after = null) {
        return new MessageFilter {
            ExceptNamePrefix = JobMessages.Prefix, Names = Name is null ? null : [Name], Queue = Queue, States = [MessageState.Dead],
            Before = before, After = after, Limit = limit
        };
    }

    internal void AddTo(IAuditScope audit) {
        if (!audit.IsActive) return;

        if (Name is not null) audit.AddDetail("filter.name", Name);
        if (Queue is not null) audit.AddDetail("filter.queue", Queue);
    }
}

/// <summary>A dead message as <c>jobs.deadMessages.list</c> answers it.</summary>
public sealed record DeadMessageSummary {
    /// <summary>Its id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The name it was sent under: what its consumer handles.</summary>
    public required string Name { get; init; }

    /// <summary>Its queue.</summary>
    public required string Queue { get; init; }

    /// <summary>Its key, or <see langword="null"/>.</summary>
    public string? Key { get; init; }

    /// <summary>The attempts it took.</summary>
    public required int Attempts { get; init; }

    /// <summary>When it was sent.</summary>
    public required DateTimeOffset EnqueuedAt { get; init; }

    /// <summary>When its last attempt began, or <see langword="null"/> when its queue never tried it.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>What it failed with.</summary>
    public AppError? Error { get; init; }

    internal static DeadMessageSummary Of(MessageInfo message) {
        return new DeadMessageSummary {
            Id = message.Id, Name = message.Name, Queue = message.Queue, Key = message.Key, Attempts = message.Attempts,
            EnqueuedAt = message.EnqueuedAt, StartedAt = message.StartedAt, Error = message.Error
        };
    }
}

/// <summary>Lists the dead messages that match a filter, newest first, a page at a time.</summary>
public sealed record ListDeadMessages : IQuery, IKeysetPageRequest {
    /// <summary>Which messages; <see langword="null"/> for every dead message the caller sees.</summary>
    [Description("Which messages; leave it out for every dead message.")]
    public DeadMessageFilter? Filter { get; init; }

    /// <inheritdoc />
    [Description("The endCursor of the page before, to read the page after it.")]
    public string? After { get; init; }

    /// <inheritdoc />
    [Description("The startCursor of the page after, to read the page before it.")]
    public string? Before { get; init; }

    /// <summary>How many messages a page holds: 20 unless set, at most <see cref="JobsModule.MaxPageSize"/>.</summary>
    [Description("How many messages a page holds: 20 unless set, at most 100.")]
    public int Size { get; init; } = 20;
}

/// <summary>A page of dead messages, newest first.</summary>
public sealed record DeadMessagePage {
    /// <summary>The messages of the page, without their bodies.</summary>
    public required IReadOnlyList<DeadMessageSummary> Items { get; init; }

    /// <summary>The cursor of the first one: send it as <see cref="ListDeadMessages.Before"/> for the page before.</summary>
    public string? StartCursor { get; init; }

    /// <summary>The cursor of the last one: send it as <see cref="ListDeadMessages.After"/> for the page after.</summary>
    public string? EndCursor { get; init; }

    /// <summary>Whether older ones follow this page.</summary>
    public bool HasNext { get; init; }

    /// <summary>Whether newer ones precede this page.</summary>
    public bool HasPrevious { get; init; }
}

/// <summary>
/// Lists the dead messages of every queue the caller sees, newest first (by their ids, which are made when they are sent), a
/// page at a time (spec 0122): messages of the application, deliveries of integration events (<c>event:&lt;consumer&gt;</c>)
/// and entries a consumer of a journal failed with (<c>journal:&lt;consumer&gt;</c>). The messages of jobs are left out:
/// <c>jobs.list</c> shows a failed job.
/// </summary>
[Operation(JobsModule.ListDeadMessages, Transports = JobsModule.Transports)]
[Description("Lists the messages of the queues that failed for good and are not tried again, among them deliveries of events, newest first, a page at a time. Failed jobs are in jobs.list.")]
[ProducesError(JobsErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class ListDeadMessagesHandler(IQueueStore queue, IServiceProvider services)
    : IHandler<ListDeadMessages, Result<DeadMessagePage>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeadMessagePage>> HandleAsync(ListDeadMessages query, CancellationToken ct) {
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;
        if (!ChangeByFilter.TryReadCursor(query.After, out var last) || !ChangeByFilter.TryReadCursor(query.Before, out var first)
                                                                     || last is not null && first is not null)
            return AppError.Validation("The cursor is not one this list answered.", JobsErrors.MalformedCursor);

        var size = Math.Clamp(query.Size, 1, JobsModule.MaxPageSize);
        // One more than the page holds tells whether the list goes on in the direction it is read.
        var found = await queue.ListAsync((query.Filter ?? new DeadMessageFilter()).ToMessages(size + 1, last, first), ct).ConfigureAwait(false);
        var more = found.Count > size;
        DeadMessageSummary[] items = [
            .. (!more ? found : first is null ? found.Take(size) : found.Skip(1)).Select(DeadMessageSummary.Of)
        ];
        return new DeadMessagePage {
            Items = items, HasNext = first is null ? more : true, HasPrevious = first is null ? last is not null : more,
            StartCursor = items.Length > 0 ? ChangeByFilter.Cursor(items[0].Id) : null,
            EndCursor = items.Length > 0 ? ChangeByFilter.Cursor(items[^1].Id) : null
        };
    }
}

/// <summary>Reads one dead message.</summary>
public sealed record GetDeadMessage : IQuery {
    /// <summary>The message's id.</summary>
    [Description("The message's id.")]
    public required Guid Id { get; init; }
}

/// <summary>One dead message as <c>jobs.deadMessages.get</c> answers it.</summary>
public sealed record DeadMessageDetails {
    /// <summary>The message, as the list shows it.</summary>
    public required DeadMessageSummary Message { get; init; }

    /// <summary>
    /// What its handler reads, as it is stored; the delivery of an event holds the event's id and the event. It can hold
    /// personal data, so only this operation answers it.
    /// </summary>
    public required JsonElement Body { get; init; }
}

/// <summary>
/// Reads one dead message with its stored body, so an operator sees what sending it again would do. A message that is not
/// dead, that belongs to a job or to another tenant answers as one that does not exist.
/// </summary>
[Operation(JobsModule.GetDeadMessage, Transports = JobsModule.Transports)]
[Description("Reads one dead message by its id: its queue, attempts, times and error, and the body its handler reads.")]
[ProducesError(JobsErrors.DeadMessageNotFound, ErrorKind.NotFound)]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class GetDeadMessageHandler(IQueueControl control, IServiceProvider services)
    : IHandler<GetDeadMessage, Result<DeadMessageDetails>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeadMessageDetails>> HandleAsync(GetDeadMessage query, CancellationToken ct) {
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;
        if (await control.FindDeadAsync(query.Id, ct).ConfigureAwait(false) is not { } dead || JobMessages.IsJob(dead.Message.Name))
            return AppError.NotFound($"No dead message has the id {query.Id}.", JobsErrors.DeadMessageNotFound);

        return new DeadMessageDetails { Message = DeadMessageSummary.Of(dead.Message), Body = Read(dead.Body) };
    }

    // A layer on the queue may store text that is no JSON: it is shown as a string.
    private static JsonElement Read(string body) {
        try {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.Clone();
        }
        catch (JsonException) {
            using var text = JsonDocument.Parse($"\"{JsonEncodedText.Encode(body)}\"");
            return text.RootElement.Clone();
        }
    }
}

/// <summary>Sends one dead message again.</summary>
public sealed record RetryDeadMessage : ICommand {
    /// <summary>The message's id.</summary>
    [Description("The message's id.")]
    public required Guid Id { get; init; }
}

/// <summary>What <c>jobs.deadMessages.retry</c> did with a message.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeadMessageRetryOutcome>))]
public enum DeadMessageRetryOutcome {
    /// <summary>It waits again, due now, with all its attempts.</summary>
    Waiting,

    /// <summary>It stays dead: a newer message of its key waits, and only one may.</summary>
    AnotherWaits,

    /// <summary>No message of the id is dead: it was sent again or removed meanwhile, or is none the caller sees.</summary>
    NotDead
}

/// <summary>The answer of <c>jobs.deadMessages.retry</c>.</summary>
public sealed record RetriedDeadMessage {
    /// <summary>What became of the message.</summary>
    public required DeadMessageRetryOutcome Outcome { get; init; }
}

/// <summary>
/// Lets a dead message wait again, due now, with all its attempts. The later messages of its key in order go on behind it.
/// </summary>
[Operation(JobsModule.RetryDeadMessage, Transports = JobsModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Sends one dead message again: it waits, due now, with all its attempts. Answers the outcome.")]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class RetryDeadMessageHandler(IQueueStore queue, IAuditScope audit, IServiceProvider services)
    : IHandler<RetryDeadMessage, Result<RetriedDeadMessage>> {
    /// <inheritdoc />
    public async ValueTask<Result<RetriedDeadMessage>> HandleAsync(RetryDeadMessage command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;

        var outcome = await DeadMessages.IsJobAsync(queue, command.Id, ct).ConfigureAwait(false)
            ? DeadMessageRetryOutcome.NotDead
            : await DeadMessages.RetryAsync(queue, command.Id, ct).ConfigureAwait(false);
        audit.AddDetail("outcome", outcome.ToString());
        return new RetriedDeadMessage { Outcome = outcome };
    }
}

/// <summary>Removes one dead message.</summary>
public sealed record RemoveDeadMessage : ICommand {
    /// <summary>The message's id.</summary>
    [Description("The message's id.")]
    public required Guid Id { get; init; }
}

/// <summary>What <c>jobs.deadMessages.remove</c> did with a message.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeadMessageRemoveOutcome>))]
public enum DeadMessageRemoveOutcome {
    /// <summary>It is gone, and nothing runs for it any more.</summary>
    Removed,

    /// <summary>No message of the id is dead: it was sent again or removed meanwhile, or is none the caller sees.</summary>
    NotDead
}

/// <summary>The answer of <c>jobs.deadMessages.remove</c>.</summary>
public sealed record RemovedDeadMessage {
    /// <summary>What became of the message.</summary>
    public required DeadMessageRemoveOutcome Outcome { get; init; }
}

/// <summary>
/// Takes a dead message out of its queue for good; the next one of its key in order goes on. One that somebody has sent again
/// meanwhile stays.
/// </summary>
[Operation(JobsModule.RemoveDeadMessage, Transports = JobsModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Removes one dead message for good, so its work is never done; the next one of its ordered key goes on. Answers the outcome.")]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class RemoveDeadMessageHandler(IQueueStore queue, IAuditScope audit, IServiceProvider services)
    : IHandler<RemoveDeadMessage, Result<RemovedDeadMessage>> {
    /// <inheritdoc />
    public async ValueTask<Result<RemovedDeadMessage>> HandleAsync(RemoveDeadMessage command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;

        var removed = !await DeadMessages.IsJobAsync(queue, command.Id, ct).ConfigureAwait(false)
                      && await queue.CancelDeadAsync(command.Id, ct).ConfigureAwait(false) == MessageChange.Made;
        var outcome = removed ? DeadMessageRemoveOutcome.Removed : DeadMessageRemoveOutcome.NotDead;
        audit.AddDetail("outcome", outcome.ToString());
        return new RemovedDeadMessage { Outcome = outcome };
    }
}

/// <summary>Sends every dead message of a filter again.</summary>
public sealed record RetryDeadMessages : ICommand {
    /// <summary>Which messages, as <c>jobs.deadMessages.list</c> takes it; at least one part set.</summary>
    [Description("Which messages, as jobs.deadMessages.list takes it; at least one part must be set.")]
    public required DeadMessageFilter Filter { get; init; }

    /// <summary>The <see cref="RetriedDeadMessages.Next"/> of the call before, to go on after the messages it looked at.</summary>
    [Description("The next of the call before, to go on after the messages it looked at.")]
    public string? After { get; init; }

    /// <summary>Counts the messages the call would look at, and changes none.</summary>
    [Description("Only count the messages the call would look at, at most 1000, and change none.")]
    public bool CountOnly { get; init; } = false;
}

/// <summary>What <c>jobs.deadMessages.retryMany</c> did, by outcome.</summary>
public sealed record RetriedDeadMessages {
    /// <summary>The messages that wait again.</summary>
    public required int Retried { get; init; }

    /// <summary>The messages that stay dead, because a newer one of their key waits.</summary>
    public required int AnotherWaits { get; init; }

    /// <summary>The messages somebody sent again or removed meanwhile.</summary>
    public required int NotDead { get; init; }

    /// <summary>The messages the call looked at, or with <c>CountOnly</c> would look at.</summary>
    public required int Matched { get; init; }

    /// <summary>Whether more match than the call looked at: at most <see cref="JobsModule.MaxJobsPerChange"/>.</summary>
    public required bool More { get; init; }

    /// <summary>When <see cref="More"/>: what to send as <see cref="RetryDeadMessages.After"/> to go on.</summary>
    public string? Next { get; init; }
}

/// <summary>
/// Sends every dead message of a filter again, newest first, each on its own and at most
/// <see cref="JobsModule.MaxJobsPerChange"/> in one call. An empty filter is refused.
/// </summary>
/// <remarks>It runs without a transaction of its own: a message waits again once its change returned.</remarks>
[Operation(JobsModule.RetryManyDeadMessages, Transports = JobsModule.Transports)]
[NoTransaction]
[Auditable(RequiresTrail = false)]
[Description("Sends every dead message that matches a filter again, at most 1000 in one call, and counts the outcomes.")]
[ProducesError(JobsErrors.EmptyFilter, ErrorKind.Validation)]
[ProducesError(JobsErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class RetryDeadMessagesHandler(IQueueStore queue, IAuditScope audit, IServiceProvider services)
    : IHandler<RetryDeadMessages, Result<RetriedDeadMessages>> {
    /// <inheritdoc />
    public async ValueTask<Result<RetriedDeadMessages>> HandleAsync(RetryDeadMessages command, CancellationToken ct) {
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;
        if (command.Filter.IsEmpty)
            return AppError.Validation("The filter names no part: name a queue or a name, so the call does not send every dead message again.",
                JobsErrors.EmptyFilter);
        if (!ChangeByFilter.TryReadCursor(command.After, out var after))
            return AppError.Validation("The cursor is not one this change answered.", JobsErrors.MalformedCursor);

        command.Filter.AddTo(audit);
        var found = await queue.ListAsync(command.Filter.ToMessages(JobsModule.MaxJobsPerChange + 1, after), ct).ConfigureAwait(false);
        var more = found.Count > JobsModule.MaxJobsPerChange;
        Guid[] ids = [.. found.Take(JobsModule.MaxJobsPerChange).Select(static message => message.Id)];
        if (command.CountOnly) {
            ChangeByFilter.RecordCount(audit, ids.Length, more);
            return new RetriedDeadMessages {
                Retried = 0, AnotherWaits = 0, NotDead = 0, Matched = ids.Length, More = more, Next = more ? ChangeByFilter.Cursor(ids[^1]) : null
            };
        }

        int retried = 0, anotherWaits = 0, notDead = 0;
        var part = await ChangeByFilter.ChangeAsync(audit, ids, more, command.After, async id => {
            switch (await DeadMessages.RetryAsync(queue, id, CancellationToken.None).ConfigureAwait(false)) {
                case DeadMessageRetryOutcome.Waiting: retried++; break;
                case DeadMessageRetryOutcome.AnotherWaits: anotherWaits++; break;
                default: notDead++; break;
            }
        }, () => [("retried", retried), ("anotherWaits", anotherWaits), ("notDead", notDead)], ct).ConfigureAwait(false);

        return new RetriedDeadMessages {
            Retried = retried, AnotherWaits = anotherWaits, NotDead = notDead, Matched = part.Matched, More = part.More, Next = part.Next
        };
    }
}

// What the changes of dead messages share.
internal static class DeadMessages {
    // A job's message has the job's id. Its record would not know what happened to it here.
    public static async ValueTask<bool> IsJobAsync(IQueueStore queue, Guid id, CancellationToken ct) {
        return (await queue.FindAsync([id], ct).ConfigureAwait(false)).Any(static message => JobMessages.IsJob(message.Name));
    }

    public static async ValueTask<DeadMessageRetryOutcome> RetryAsync(IQueueStore queue, Guid id, CancellationToken ct) {
        return await queue.RetryAsync(id, ct).ConfigureAwait(false) switch {
            MessageChange.Made => DeadMessageRetryOutcome.Waiting,
            MessageChange.AnotherWaits => DeadMessageRetryOutcome.AnotherWaits,
            _ => DeadMessageRetryOutcome.NotDead
        };
    }
}
