namespace Sia.Reactive;

public readonly struct StateRef<TState>(
    Reconciler reconciler,
    Entity owner,
    NodeIdentity identity)
    where TState : struct
{
    private readonly Reconciler? _reconciler = reconciler;
    private readonly EntityReference _owner = Capture(reconciler, owner, identity);
    private readonly NodeIdentity _identity = identity;

    private static EntityReference Capture(Reconciler reconciler, Entity owner, NodeIdentity identity)
    {
        var cell = reconciler.GetStateReference(owner, identity);
        if (owner.Descriptor.Components is not [_, var state, ..] || state.Type != typeof(TState)) {
            throw new ArgumentException("The node has a different state type.", nameof(owner));
        }
        return cell;
    }

    public TState Value => GetOwner(out _).GetUnchecked<TState>();

    public void Set(in TState value)
    {
        var owner = GetOwner(out var reconciler);
        reconciler.GuardStateMutation(owner);
        if (EqualityComparer<TState>.Default.Equals(owner.GetUnchecked<TState>(), value)) return;
        // Equality can run user code that releases the owner or moves its row.
        owner.Get<TState>() = value;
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
