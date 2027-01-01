namespace Sia.Reactive;

internal sealed class ExpansionChanges(Reconciler owner)
{
    private readonly record struct Replacement(CellSlot[] Slots, int Index, CellSlot Previous, CellSlot Next);

    private interface IChange
    {
        void Finish(Reconciler owner, bool commit);
    }

    private sealed class Change<T> : IChange
    {
        public T State = default!;
        public Action<Reconciler, T>? Rollback;
        public Action<Reconciler, T>? Commit;

        public void Finish(Reconciler owner, bool commit)
        {
            var state = State;
            State = default!;
            var apply = commit ? Commit : Rollback;
            apply?.Invoke(owner, state);
        }
    }

    private readonly List<IChange> _entries = [];
    private readonly Dictionary<Type, Stack<IChange>> _spares = [];

    public int Count { get; private set; }

    public bool IsRetiring(Entity entity)
    {
        for (var i = 0; i < Count; ++i) {
            if (_entries[i] is Change<Replacement> change && change.State.Previous.Entity == entity) return true;
        }
        return false;
    }

    public void ReplaceSlot(CellSlot[] slots, int index, CellSlot next)
    {
        var previous = slots[index];
        if (previous.Entity == next.Entity && !previous.Expired) return;
        Record(new Replacement(slots, index, previous, next),
            static (owner, saved) => {
                saved.Slots[saved.Index] = saved.Previous;
                owner.DestroySlot(saved.Next);
            },
            static (owner, saved) => owner.DestroySlot(saved.Previous));
        slots[index] = next;
    }

    public void Record<T>(in T state, Action<Reconciler, T>? rollback = null, Action<Reconciler, T>? commit = null)
    {
        if (Count == _entries.Count) _entries.Add(new Change<T>());
        if (_entries[Count] is not Change<T> entry) entry = Replace<T>(Count);
        entry.State = state;
        entry.Rollback = rollback;
        entry.Commit = commit;
        Count++;
    }

    private Change<T> Replace<T>(int index)
    {
        var previous = _entries[index];
        var type = previous.GetType();
        if (!_spares.TryGetValue(type, out var pool)) _spares.Add(type, pool = []);
        pool.Push(previous);
        var entry = _spares.TryGetValue(typeof(Change<T>), out pool) && pool.TryPop(out var spare)
            ? (Change<T>)spare : new Change<T>();
        _entries[index] = entry;
        return entry;
    }

    public Outcome<Exception> Finish(Outcome<Exception> result)
    {
        var commit = result.IsSuccess;
        for (var i = 0; i < Count; i++) {
            var entry = _entries[commit ? i : Count - 1 - i];
            try {
                entry.Finish(owner, commit);
            }
            catch (Exception error) {
                result = result.Combine(Outcome<Exception>.Failure(error));
            }
        }
        Count = 0;
        return result;
    }
}
