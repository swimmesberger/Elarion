using Elarion.Abstractions.DurableObjects;

namespace Elarion.DurableObjects;

/// <summary>
/// The context of one call of one object (spec 0074, FR-016): the key, the state read under the object's lock, and the
/// alarm, with what the method changed. A <c>[ReadsOnly]</c> call's context refuses every change (FR-013).
/// </summary>
internal sealed class DurableObjectContext<TKey, TState>(
    DurableObjectDescriptor descriptor,
    TKey key,
    TState? state,
    DateTimeOffset? alarmAt,
    string? readsOnlyMethod) : IDurableObjectContext<TKey, TState>
    where TKey : notnull
    where TState : class {
    private TState? _state = state;
    private DateTimeOffset? _alarm = alarmAt;
    private bool _ended;

    /// <inheritdoc />
    public TKey Key {
        get {
            ThrowIfEnded();
            return key;
        }
    }

    /// <inheritdoc />
    public TState? State {
        get {
            ThrowIfEnded();
            return _state;
        }
        set {
            ThrowUnlessChangeable("set the state");
            _state = value;
        }
    }

    /// <inheritdoc />
    public DateTimeOffset? AlarmAt {
        get {
            ThrowIfEnded();
            return _alarm;
        }
    }

    /// <summary>Whether the method set or cleared the alarm.</summary>
    public bool AlarmChanged { get; private set; }

    /// <summary>Whether the method called <see cref="SetAlarm"/> and did not clear the alarm afterwards.</summary>
    public bool AlarmSet { get; private set; }

    /// <summary>The state at the end of the call, also after <see cref="End"/>.</summary>
    public TState? FinalState => _state;

    /// <summary>The alarm at the end of the call, also after <see cref="End"/>.</summary>
    public DateTimeOffset? FinalAlarm => _alarm;

    /// <inheritdoc />
    public void Clear() {
        ThrowUnlessChangeable("clear the object");
        _state = null;
        _alarm = null;
        AlarmChanged = true;
        AlarmSet = false;
    }

    /// <inheritdoc />
    public void SetAlarm(DateTimeOffset at) {
        ThrowUnlessChangeable("set the alarm");
        if (!descriptor.HasAlarm)
            throw new InvalidOperationException(DurableObjectCatalog.NoAlarm(descriptor.Name, descriptor.ObjectType));

        _alarm = at.ToUniversalTime();
        AlarmChanged = true;
        AlarmSet = true;
    }

    /// <inheritdoc />
    public void ClearAlarm() {
        ThrowUnlessChangeable("clear the alarm");
        _alarm = null;
        AlarmChanged = true;
        AlarmSet = false;
    }

    /// <summary>Ends the call: the instance's context answers nothing more, so a task it left running cannot change it.</summary>
    public void End() {
        _ended = true;
    }

    private void ThrowUnlessChangeable(string change) {
        ThrowIfEnded();
        if (readsOnlyMethod is not null)
            throw new InvalidOperationException(
                $"The method '{readsOnlyMethod}' of the durable object '{descriptor.Name}' is [ReadsOnly] and cannot {change}: a "
                + "[ReadsOnly] call reads without locking the object, so nothing it changed would be kept. Remove "
                + "[ReadsOnly] from the method, or leave the change to a method that locks the object.");
    }

    private void ThrowIfEnded() {
        if (_ended)
            throw new InvalidOperationException(
                $"The context of the durable object '{descriptor.Name}' was used after its call ended. A call's instance and its context "
                + "serve that one call; work that goes on after it belongs in a job.");
    }
}
