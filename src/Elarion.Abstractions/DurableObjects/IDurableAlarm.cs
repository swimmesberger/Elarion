namespace Elarion.Abstractions.DurableObjects;

/// <summary>
/// A durable object that acts by itself (spec 0074, FR-024): when the alarm it set with
/// <see cref="IDurableObjectContext{TKey,TState}.SetAlarm"/> is due, the framework calls <see cref="OnAlarmAsync"/>.
/// </summary>
/// <remarks>
/// The call is a call of the object like any other: one at a time with the others, as a whole or not at all, in the
/// object's tenant and without a user. The alarm runs once; a failure is retried as a message of a queue is, and an alarm
/// that fails for good stays as a dead message an operator can send again (FR-026).
/// </remarks>
public interface IDurableAlarm {
    /// <summary>Runs when the object's alarm is due; it may set the next one.</summary>
    /// <param name="ct">Cancelled when the host stops or the run's lease is lost.</param>
    /// <returns>A success, which saves what the call changed, or an error, which undoes it and retries the alarm.</returns>
    ValueTask<Result> OnAlarmAsync(CancellationToken ct);
}
