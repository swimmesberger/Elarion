namespace Elarion.Abstractions.DurableObjects;

/// <summary>
/// What a durable object knows of itself during a call (spec 0074, FR-016): its key, its state and its alarm. The
/// framework gives each instance its own context; it is valid for the one call the instance serves.
/// </summary>
/// <typeparam name="TKey">The key: a <see cref="string"/>, a <see cref="Guid"/> or an integral value.</typeparam>
/// <typeparam name="TState">The state, a class stored as JSON.</typeparam>
/// <remarks>
/// <para>
/// A change of <see cref="State"/> or of the alarm is saved when the method succeeds and undone with everything else the
/// call did when it answers an error or throws (FR-009). A state and an alarm that are both empty leave nothing in the
/// database (FR-018).
/// </para>
/// <para>
/// A <see cref="ReadsOnlyAttribute"/> method that sets or clears either throws <see cref="InvalidOperationException"/>.
/// </para>
/// </remarks>
public interface IDurableObjectContext<TKey, TState> where TKey : notnull where TState : class {
    /// <summary>The object's key.</summary>
    TKey Key { get; }

    /// <summary>
    /// The object's state; <see langword="null"/> while nothing was saved. Set it to change what the object keeps; a
    /// state that is changed in place must be set again, or its change may not be noticed by a reader of the code.
    /// </summary>
    TState? State { get; set; }

    /// <summary>
    /// When the object's alarm will call it, or <see langword="null"/> when no alarm will (FR-023): none was set, it was
    /// cleared, it failed for good, or an operator cancelled it. Inside <see cref="IDurableAlarm.OnAlarmAsync"/> it is
    /// <see langword="null"/>, unless the method set the next one.
    /// </summary>
    DateTimeOffset? AlarmAt { get; }

    /// <summary>Empties the state and clears the alarm, so nothing of the object is left once the call succeeds.</summary>
    void Clear();

    /// <summary>
    /// Sets the object's one alarm to <paramref name="at"/>, replacing an earlier one (FR-022). The class implements
    /// <see cref="IDurableAlarm"/>; a time in the past makes the alarm due at once.
    /// </summary>
    /// <param name="at">When the alarm calls the object.</param>
    void SetAlarm(DateTimeOffset at);

    /// <summary>Clears the object's alarm, so it does not run.</summary>
    void ClearAlarm();
}
