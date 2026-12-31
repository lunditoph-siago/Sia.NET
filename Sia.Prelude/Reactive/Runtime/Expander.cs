namespace Sia.Reactive;

internal abstract class Expander
{
    public abstract void Expand(Reconciler reconciler, Entity cell);
}

internal sealed class Expander<TSpec, TState, TTree> : Expander
    where TSpec : struct, ISpec<TSpec, TState, TTree>
    where TState : struct
    where TTree : struct, ITerm<TTree>
{
    public static readonly Expander<TSpec, TState, TTree> Instance = new();

    public override void Expand(Reconciler reconciler, Entity cell)
    {
        var location = cell.GetStateUnchecked();
        var host = location.Host!;
        ref var row = ref host.GetByteRef(location.Slot);
        var layout = host.Descriptor;
        var props = layout.GetOffsetUnchecked<TSpec>().Get(ref row);
        var state = layout.GetOffsetUnchecked<TState>().Get(ref row);
        var prevTree = layout.GetOffsetUnchecked<PrevTree<TTree>>().Get(ref row);

        reconciler.BeginExpansion(cell, in layout.GetOffsetUnchecked<Cell>().Get(ref row));
        GraphContext ctx;
        TTree next;
        try {
            next = TSpec.Expand(props, state, new ExpandContext(reconciler, cell));
            ctx = reconciler.CompleteExpansion(cell);
        }
        catch {
            reconciler.AbortExpansion();
            throw;
        }

        try {
            if (prevTree.Mounted) {
                ctx.ReconciliationRoot = typeof(TTree);
                TTree.Reconcile(prevTree.Value, next, ref ctx);
            }
            else {
                TTree.Mount(next, ref ctx);
            }
        }
        catch (Exception error) {
            ctx.Rollback(error);
        }
        cell.GetUnchecked<PrevTree<TTree>>() = new() {
            Value = next,
            Mounted = true,
        };
    }
}
