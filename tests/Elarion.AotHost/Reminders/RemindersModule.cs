using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Modules;

namespace Elarion.AotHost.Reminders;

/// <summary>A durable object with an alarm, and the operations the smoke test calls it with.</summary>
[AppModule("Reminders")]
public static partial class RemindersModule;

/// <summary>What a reminder keeps.</summary>
/// <param name="Set">How often it was set.</param>
/// <param name="Rung">Whether it rang since.</param>
public sealed record ReminderState(int Set, bool Rung);

/// <summary>
/// An object per key, whose calls, state and alarm run in a native binary (spec 0074): the build writes its interface, its
/// handle and its descriptor, and a job of the job store wakes it.
/// </summary>
[DurableObject("reminders.reminder")]
public sealed class Reminder(IDurableObjectContext<string, ReminderState> self, TimeProvider time) : IDurableAlarm {
    /// <summary>Sets the reminder to ring after a time, and answers how often it was set.</summary>
    public ValueTask<Result<int>> SetAsync(int milliseconds, CancellationToken ct) {
        var set = (self.State?.Set ?? 0) + 1;
        self.State = new ReminderState(set, Rung: false);
        self.SetAlarm(time.GetUtcNow().AddMilliseconds(milliseconds));
        return new(set);
    }

    /// <summary>What the reminder keeps, or nothing for one that was never set.</summary>
    [ReadsOnly]
    public ValueTask<Result<ReminderState?>> ReadAsync(CancellationToken ct) {
        return new(self.State);
    }

    /// <summary>It rings.</summary>
    public ValueTask<Result> OnAlarmAsync(CancellationToken ct) {
        if (self.State is { } state) self.State = state with { Rung = true };
        return new(Result.Success());
    }
}

/// <summary>Sets a reminder.</summary>
[Operation("reminders.set")]
[HttpEndpoint("reminders")]
public sealed class SetReminder(IDurableObjects objects) : IHandler<SetReminder.Command, Result<int>> {
    public sealed record Command(string Id, int Milliseconds) : ICommand;

    public ValueTask<Result<int>> HandleAsync(Command command, CancellationToken ct) {
        return objects.Get<IReminder>(command.Id).SetAsync(command.Milliseconds, ct);
    }
}

/// <summary>Reads a reminder.</summary>
[Operation("reminders.get")]
[HttpEndpoint("reminders/{id}")]
public sealed class GetReminder(IDurableObjects objects) : IHandler<GetReminder.Query, Result<ReminderState>> {
    public sealed record Query(string Id) : IQuery;

    public async ValueTask<Result<ReminderState>> HandleAsync(Query query, CancellationToken ct) {
        var read = await objects.Get<IReminder>(query.Id).ReadAsync(ct);
        if (!read.IsSuccess) return read.Error;
        return read.Value is { } state ? state : AppError.NotFound("The reminder was never set.");
    }
}
