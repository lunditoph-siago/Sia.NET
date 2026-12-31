using System.Runtime.CompilerServices;

namespace Sia.Reactive;

internal sealed class StateCell<T>(StateCells states, in T value) : IEffectCleanup
    where T : struct
{
    private StateCells? _states = states;

    public T Value = value;
    public StateOwner Owner => (_states ?? throw new ObjectDisposedException(nameof(State<T>))).Owner;

    public void Unmount()
    {
        _states = null;
        Value = default;
    }
}

internal sealed class StateCells
{
    public StateOwner Owner { get; private set; }

    private object[] _cells = [];
    private int _count;
    private int _cursor;
    private bool _initialized;

    public StateCells(Reconciler reconciler, Entity owner, in Cell cell)
    {
        Owner = new(reconciler, owner, cell.Identity);
        _initialized = cell.Expanded;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void BeginExpansion() => _cursor = 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CompleteExpansion()
    {
        if (_cursor != _count) {
            throw HookCountChanged();
        }
        _initialized = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public State<T> NextState<T>(in T initial)
        where T : struct
        => new(Next<StateCell<T>>() ?? Append(new StateCell<T>(this, initial)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T NextRef<T, TArg>(TArg arg, Func<TArg, T> factory) where T : class
        => Next<T>() ?? Append(factory(arg));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private T? Next<T>() where T : class
    {
        var index = _cursor++;
        if (index < _count) {
            return _cells[index] as T
                ?? throw HookTypeChanged(index);
        }
        if (_initialized) throw HookCountChanged();
        return null;
    }

    private T Append<T>(T cell) where T : class
    {
        if (_count == _cells.Length) {
            if (_count == 0) _cells = new object[4];
            else Array.Resize(ref _cells, _count * 2);
        }
        _cells[_count++] = cell;
        return cell;
    }

    public void Unmount()
    {
        Owner = default;
        var result = Outcome<Exception>.Success;
        for (var index = _count - 1; index >= 0; index--) {
            if (_cells[index] is IEffectCleanup cleanup) {
                result = result.Attempt(cleanup, static (in IEffectCleanup item) => item.Unmount());
            }
            _cells[index] = null!;
        }
        _cells = [];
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
    private readonly StateCell<T>? _cell;

    internal State(StateCell<T> cell) => _cell = cell;

    public bool Equals(State<T> other) => ReferenceEquals(_cell, other._cell);

    public override bool Equals(object? obj)
        => obj is State<T> other && Equals(other);

    public override int GetHashCode() => RuntimeHelpers.GetHashCode(_cell);

    private StateCell<T> Cell => _cell ?? throw new ObjectDisposedException(nameof(State<T>));

    public T Value {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get {
            var cell = Cell;
            _ = cell.Owner.Resolve(out _);
            return cell.Value;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(in T value)
    {
        var cell = Cell;
        var owner = cell.Owner.Resolve(out var reconciler);
        reconciler.GuardStateMutation(owner);
        if (EqualityComparer<T>.Default.Equals(cell.Value, value)) {
            return;
        }
        if (!typeof(T).IsPrimitive && !typeof(T).IsEnum) owner = cell.Owner.Resolve(out _);
        cell.Value = value;
        reconciler.EnqueueDirty(owner);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Notify() => Cell.Owner.Notify();

    public void Update(Func<T, T> transform) => Set(transform(Value));
}
