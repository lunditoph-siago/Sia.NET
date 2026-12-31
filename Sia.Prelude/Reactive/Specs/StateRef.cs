using System.Runtime.CompilerServices;

namespace Sia.Reactive;

internal readonly struct StateOwner
{
    private readonly Reconciler? _reconciler;
    private readonly EntityReference _owner;
    private readonly NodeIdentity _identity;

    public StateOwner(Reconciler reconciler, Entity owner, NodeIdentity identity)
    {
        _reconciler = reconciler;
        _owner = new(owner);
        _identity = identity;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity Resolve(out Reconciler reconciler)
    {
        reconciler = _reconciler ?? throw new ObjectDisposedException(nameof(StateOwner));
        if (!reconciler.World.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        return reconciler.IsCell(_owner, _identity)
            ? _owner.GetUnchecked()
            : throw new ObjectDisposedException(nameof(StateOwner));
    }

    public void Notify()
    {
        var owner = Resolve(out var reconciler);
        reconciler.GuardStateMutation(owner);
        reconciler.EnqueueDirty(owner);
    }
}

public readonly struct StateRef<TState> : IEquatable<StateRef<TState>>
    where TState : struct
{
    private readonly StateCells? _states;
    private StateOwner Binding => (_states ?? throw new ObjectDisposedException(nameof(StateRef<TState>))).Owner;

    internal StateRef(Reconciler reconciler, Entity owner)
    {
        if (owner.Descriptor.Components is not [_, var state, ..] || state.Type != typeof(TState)) {
            throw new ArgumentException("The node has a different state type.", nameof(owner));
        }
        ref var cell = ref owner.GetUnchecked<Cell>();
        _states = cell.States ??= new StateCells(reconciler, owner, cell);
    }

    public bool Equals(StateRef<TState> other) => ReferenceEquals(_states, other._states);

    public override bool Equals(object? obj)
        => obj is StateRef<TState> other && Equals(other);

    public override int GetHashCode() => RuntimeHelpers.GetHashCode(_states);

    public TState Value => Binding.Resolve(out _).GetUnchecked<TState>();

    public void Set(in TState value)
    {
        var owner = Binding.Resolve(out var reconciler);
        reconciler.GuardStateMutation(owner);
        if (EqualityComparer<TState>.Default.Equals(owner.GetUnchecked<TState>(), value)) return;
        if (!typeof(TState).IsPrimitive && !typeof(TState).IsEnum) owner = Binding.Resolve(out _);
        owner.GetUnchecked<TState>() = value;
        reconciler.EnqueueDirty(owner);
    }

    public void Notify() => Binding.Notify();
}
