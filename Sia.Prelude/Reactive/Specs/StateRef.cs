using System.Runtime.CompilerServices;

namespace Sia.Reactive;

public readonly struct StateRef<TState> : IEquatable<StateRef<TState>>
    where TState : struct
{
    private readonly StateCells? _states;
    private StateCells Binding => _states ?? throw new ObjectDisposedException(nameof(StateRef<TState>));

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
