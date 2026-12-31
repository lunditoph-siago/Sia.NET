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
        => States.NextState(initial);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public HookRef<T> UseRef<T>(Func<T> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return States.NextRef(factory, static create => new HookRef<T>(create()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal T NextEffect<T>(Func<Reconciler, T> factory)
        where T : class, IDeferredEffect
        => States.NextRef(_reconciler, factory);

    private StateCells States {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get {
            if (_states != null) return _states;
            ref var cell = ref _cell.GetUnchecked<Cell>();
            return _states = cell.States ??= new StateCells(_reconciler, _cell, cell);
        }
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
        var effect = NextEffect(static owner => new EffectLifetime<TDependencies, TResource>(owner));
        effect.Reconcile(new(dependencies, setup, cleanup));
    }
}
