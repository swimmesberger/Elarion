namespace Elarion.Connections;

/// <summary>
/// The principals that may hold one connection per scope, and the turn in which a new connection takes the place of the
/// older one. A slot exists while it has a holder or somebody waits for its turn.
/// </summary>
/// <typeparam name="THolder">What the registry keeps per connection.</typeparam>
internal sealed class SingleConnectionSlots<THolder> where THolder : class {
    private readonly Lock _gate = new();
    private readonly Dictionary<(object Scope, string PrincipalId), Slot> _slots = [];

    /// <summary>Waits for the turn of <paramref name="principalId"/> in <paramref name="scope"/>.</summary>
    public async ValueTask<Turn> EnterAsync(object scope, string principalId, CancellationToken ct) {
        var key = (scope, principalId);
        Slot? slot;
        lock (_gate) {
            if (!_slots.TryGetValue(key, out slot)) _slots[key] = slot = new Slot(key);

            slot.Users++;
        }

        try {
            await slot.Semaphore.WaitAsync(ct);
        }
        catch {
            Leave(slot);
            throw;
        }

        return new Turn(this, slot);
    }

    private void Leave(Slot slot) {
        lock (_gate) {
            slot.Users--;
            RemoveUnusedLocked(slot);
        }
    }

    private void RemoveUnusedLocked(Slot slot) {
        if (slot.Users == 0 && slot.Holder is null) _slots.Remove(slot.Key);
    }

    internal sealed class Slot((object Scope, string PrincipalId) key) {
        public (object Scope, string PrincipalId) Key { get; } = key;
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users { get; set; }
        public THolder? Holder { get; set; }
    }

    /// <summary>The exclusive right to change who holds the slot, given back by <see cref="Dispose"/>.</summary>
    internal readonly struct Turn(SingleConnectionSlots<THolder> owner, Slot slot) : IDisposable {
        /// <summary>The connection that has the slot; <see langword="null"/> when there is none.</summary>
        public THolder? Holder {
            get {
                lock (owner._gate) {
                    return slot.Holder;
                }
            }
        }

        /// <summary>Gives the slot to <paramref name="holder"/> and returns how it is given up again.</summary>
        public Action Take(THolder holder) {
            var (slots, taken) = (owner, slot);
            lock (slots._gate) {
                taken.Holder = holder;
            }

            return () => {
                lock (slots._gate) {
                    if (!ReferenceEquals(taken.Holder, holder)) return;

                    taken.Holder = null;
                    slots.RemoveUnusedLocked(taken);
                }
            };
        }

        public void Dispose() {
            slot.Semaphore.Release();
            owner.Leave(slot);
        }
    }
}
