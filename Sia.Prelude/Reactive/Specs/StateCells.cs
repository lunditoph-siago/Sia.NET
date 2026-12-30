using System.Runtime.CompilerServices;

namespace Sia.Reactive;

public sealed class StateCell<T>
    where T : struct
{
    public T Value;
}

public sealed class StateCells
{
    private object[] _cells = new object[4];
    private int _count;
    private int _cursor;
    private bool _initialized;

    public StateCells() {}

    internal StateCells(bool initialized) => _initialized = initialized;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void BeginExpansion() => _cursor = 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CompleteExpansion()
    {
        if (_cursor != _count) {
            throw HookCountChanged();
        }
        _initialized = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal StateCell<T> NextState<T>(in T initial)
        where T : struct
    {
        var index = _cursor++;
        if (index < _count) {
            return _cells[index] as StateCell<T>
                ?? throw HookTypeChanged(index);
        }
        if (_initialized) {
            throw HookCountChanged();
        }
        if (_count == _cells.Length) {
            Array.Resize(ref _cells, _cells.Length * 2);
        }
        var cell = new StateCell<T> { Value = initial };
        _cells[_count++] = cell;
        return cell;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal HookRef<T> NextRef<T>(Func<T> factory)
    {
        var index = _cursor++;
        if (index < _count) {
            return _cells[index] as HookRef<T>
                ?? throw HookTypeChanged(index);
        }
        if (_initialized) {
            throw HookCountChanged();
        }
        if (_count == _cells.Length) {
            Array.Resize(ref _cells, _cells.Length * 2);
        }
        var cell = new HookRef<T>(factory());
        _cells[_count++] = cell;
        return cell;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal StateCell<T> PeekState<T>(int index)
        where T : struct
    {
        if (index < 0 || index >= _count) {
            throw new ArgumentOutOfRangeException(
                nameof(index), index,
                $"State index {index} is out of range. "
                + $"Component has {_count} state cell(s).");
        }
        return _cells[index] as StateCell<T>
            ?? throw HookTypeChanged(index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void NextEffect<TDependencies, TResource>(
        Reconciler reconciler,
        in TDependencies dependencies,
        ReactiveEffectSetup<TDependencies, TResource> setup,
        ReactiveEffectCleanup<TResource> cleanup)
        where TDependencies : struct, IEquatable<TDependencies>
    {
        var index = _cursor++;
        if (index < _count) {
            if (_cells[index] is not EffectLifetime<
                    TDependencies, TResource> effect) {
                throw HookTypeChanged(index);
            }
            effect.Reconcile(dependencies, setup, cleanup);
            return;
        }
        if (_initialized) {
            throw HookCountChanged();
        }
        if (_count == _cells.Length) {
            Array.Resize(ref _cells, _cells.Length * 2);
        }
        var created = new EffectLifetime<TDependencies, TResource>(
            reconciler,
            dependencies,
            setup,
            cleanup);
        _cells[_count++] = created;
        created.ScheduleSetup();
    }

    internal void Unmount()
    {
        var result = Outcome<Exception>.Success;
        for (var index = _count - 1; index >= 0; index--) {
            if (_cells[index] is IEffectCleanup cleanup) {
                result = result.Attempt(cleanup.Unmount);
            }
            _cells[index] = null!;
        }
        _count = 0;
        _cursor = 0;
        _initialized = false;
        result.ThrowIfFailed();
    }

    private InvalidOperationException HookCountChanged()
        => new($"Hook count changed from {_count} to {_cursor}; " +
            "hooks must be called unconditionally in the same order.");

    private static InvalidOperationException HookTypeChanged(int index)
        => new($"Hook #{index} was previously a different type; " +
            "hooks must be called in the same order on every expansion.");
}

public readonly struct State<T> : IEquatable<State<T>>
    where T : struct
{
    private readonly StateCell<T> _cell;
    private readonly object _binding;
    private readonly EntityReference _owner;
    private readonly NodeIdentity _identity;

    public State(StateCell<T> cell, Reconciler reconciler, Entity owner, NodeIdentity identity)
    {
        _cell = cell;
        _identity = identity;
        // Capture authority once. A plain entity may acquire a Cell after construction.
        if (owner.Contains<Cell>()) {
            _owner = reconciler.GetStateReference(owner, identity);
            _binding = reconciler;
        }
        else {
            _owner = new(owner);
            _binding = reconciler.StateIdentity;
        }
    }

    // A round trip through a non-graph host can change access, but not handle identity.
    private static object BindingIdentity(object binding)
        => binding is Reconciler owner ? owner.StateIdentity : binding;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(State<T> other)
        => ReferenceEquals(_cell, other._cell)
            && (ReferenceEquals(_binding, other._binding) || SameReconciler(_binding, other._binding))
            && _owner.Equals(other._owner)
            && _identity == other._identity;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool SameReconciler(object first, object second)
        => ReferenceEquals(BindingIdentity(first), BindingIdentity(second));

    public override bool Equals(object? obj)
        => obj is State<T> other && Equals(other);

    public override int GetHashCode()
        => HashCode.Combine(_cell, RuntimeHelpers.GetHashCode(BindingIdentity(_binding)), _owner, _identity);

    public T Value {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get {
            _ = GetOwner(out _);
            return _cell.Value;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(in T value)
    {
        var owner = GetOwner(out var reconciler);
        reconciler.GuardStateMutation(owner);
        if (EqualityComparer<T>.Default.Equals(_cell.Value, value)) {
            return;
        }
        if (!owner.IsValid) throw new ObjectDisposedException(nameof(State<T>));
        _cell.Value = value;
        reconciler.EnqueueDirty(owner);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Notify()
    {
        var owner = GetOwner(out var reconciler);
        reconciler.GuardStateMutation(owner);
        reconciler.EnqueueDirty(owner);
    }

    public void Update(Func<T, T> transform) => Set(transform(Value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity GetOwner(out Reconciler reconciler)
    {
        reconciler = _binding as Reconciler ?? throw new ObjectDisposedException(nameof(State<T>));
        reconciler.World.EnsureOwnerThread();
        return reconciler.IsCell(_owner, _identity)
            ? _owner.GetUnchecked()
            : throw new ObjectDisposedException(nameof(State<T>));
    }
}
