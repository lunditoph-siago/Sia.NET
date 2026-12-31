namespace Sia.Reactive;

internal sealed class ExpansionChanges(Reconciler owner)
{
    private interface IChange
    {
        void Finish(Reconciler owner, bool commit);
    }

    private sealed class Change<T> : IChange
    {
        public T State = default!;
        public Action<Reconciler, T> Rollback = null!;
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

    public int Count { get; private set; }

    public void Record<T>(in T state, Action<Reconciler, T> rollback, Action<Reconciler, T>? commit = null)
    {
        if (Count == _entries.Count) _entries.Add(new Change<T>());
        if (_entries[Count] is not Change<T> entry) _entries[Count] = entry = new();
        entry.State = state;
        entry.Rollback = rollback;
        entry.Commit = commit;
        Count++;
    }

    public Outcome<Exception> Finish(Outcome<Exception> result)
    {
        var commit = result.IsSuccess;
        for (var i = 0; i < Count; i++) {
            var entry = _entries[commit ? i : Count - 1 - i];
            result = result.Attempt((owner, entry, commit),
                static (in item) => item.entry.Finish(item.owner, item.commit));
        }
        Count = 0;
        return result;
    }
}
