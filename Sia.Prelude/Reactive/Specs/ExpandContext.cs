namespace Sia.Reactive;

public readonly ref struct ExpandContext
{
    public Reconciler Reconciler { get; }
    public World World => Reconciler.World;
    public Entity Cell { get; }

    internal ExpandContext(Reconciler reconciler, Entity cell)
    {
        Reconciler = reconciler;
        Cell = cell;
    }

    public StateRef<TState> UseState<TState>()
        where TState : struct
        => new(Reconciler, Cell);

    public State<T> UseState<T>(in T initial)
        where T : struct
    {
        ref var cellData = ref Cell.GetUnchecked<Cell>();
        var states = cellData.States ??= new StateCells(Reconciler, Cell, cellData);
        return states.NextState(initial);
    }

    public TCtx Use<TCtx>()
        where TCtx : struct
        => ContextLookup.Get<TCtx>(Reconciler, Cell);
}
