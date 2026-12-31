using System.Runtime.CompilerServices;

namespace Sia.Reactive;

public ref struct Hooks
{
    private readonly Reconciler _reconciler;
    private readonly Entity _cell;
    private StateCells? _states;

    public readonly World World => _reconciler.World;

    internal Hooks(in ExpandContext context)
    {
        _reconciler = context.Reconciler;
        _cell = context.Cell;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly TContext UseContext<TContext>()
        where TContext : struct
        => ContextLookup.Get<TContext>(_reconciler, _cell);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly TContext UseContextOrDefault<TContext>(
        scoped in TContext fallback = default)
        where TContext : struct
        => ContextLookup.GetOrDefault(_reconciler, _cell, fallback);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public State<T> UseState<T>(in T initial)
        where T : struct
    {
        ref var cellData = ref _cell.GetUnchecked<Cell>();
        var states = _states ??= cellData.States ??=
            new StateCells(cellData.Expanded);
        return new State<T>(states.NextState(initial), _reconciler, _cell, cellData.Identity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public HookRef<T> UseRef<T>(Func<T> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ref var cellData = ref _cell.GetUnchecked<Cell>();
        var states = _states ??= cellData.States ??=
            new StateCells(cellData.Expanded);
        return states.NextRef(factory, static create => new HookRef<T>(create()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal T UseSubscription<T>(Func<Reconciler, T> factory)
        where T : class, IEffectCleanup
    {
        ref var cellData = ref _cell.GetUnchecked<Cell>();
        var states = _states ??= cellData.States ??= new StateCells(cellData.Expanded);
        return states.NextRef(_reconciler, factory);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void UseEffect<TDependencies, TResource>(
        scoped in TDependencies dependencies,
        [NestedCallback] ReactiveEffectSetup<TDependencies, TResource> setup,
        [NestedCallback] ReactiveEffectCleanup<TResource> cleanup)
        where TDependencies : struct, IEquatable<TDependencies>
    {
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(cleanup);
        ref var cellData = ref _cell.GetUnchecked<Cell>();
        var states = _states ??= cellData.States ??=
            new StateCells(cellData.Expanded);
        states.NextEffect(_reconciler, dependencies, setup, cleanup);
    }
}
