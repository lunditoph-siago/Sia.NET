namespace Sia.Reactive;

public readonly struct StateRef<TState>
    where TState : struct
{
    private readonly Reconciler? _reconciler;
    private readonly EntityReference _owner;
    private readonly NodeIdentity _identity;

    public StateRef(Reconciler reconciler, Entity owner, NodeIdentity identity)
    {
        _reconciler = reconciler;
        _owner = reconciler.GetStateReference(owner, identity);
        _identity = identity;
        if (owner.Descriptor.Components is not [_, var state, ..] || state.Type != typeof(TState)) {
            throw new ArgumentException("The node has a different state type.", nameof(owner));
        }
    }

    public TState Value => GetOwner(out _).GetUnchecked<TState>();

    public void Set(in TState value)
    {
        var owner = GetOwner(out var reconciler);
        reconciler.GuardStateMutation(owner);
        if (EqualityComparer<TState>.Default.Equals(owner.GetUnchecked<TState>(), value)) return;
        if (!typeof(TState).IsPrimitive && !typeof(TState).IsEnum) owner = GetOwner(out _);
        owner.GetUnchecked<TState>() = value;
        reconciler.EnqueueDirty(owner);
    }

    public void Notify()
    {
        var owner = GetOwner(out var reconciler);
        reconciler.GuardStateMutation(owner);
        reconciler.EnqueueDirty(owner);
    }

    private Entity GetOwner(out Reconciler reconciler)
    {
        reconciler = _reconciler ?? throw new ObjectDisposedException(nameof(StateRef<TState>));
        reconciler.World.EnsureOwnerThread();
        return reconciler.IsCell(_owner, _identity)
            ? _owner.GetUnchecked()
            : throw new ObjectDisposedException(nameof(StateRef<TState>));
    }
}
