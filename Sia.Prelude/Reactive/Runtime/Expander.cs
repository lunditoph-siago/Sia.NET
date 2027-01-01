namespace Sia.Reactive;

internal abstract class Expander
{
    public abstract void Expand(Reconciler reconciler, Entity cell);
}

public sealed partial class Reconciler
{
    private sealed class CellExpander<TSpec, TState, TTree> : Expander
        where TSpec : struct, ISpec<TSpec, TState, TTree>
        where TState : struct
        where TTree : struct, ITerm<TTree>
    {
        public static readonly CellExpander<TSpec, TState, TTree> Instance = new();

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
            bool hasDependencies;
            TTree next;
            try {
                next = TSpec.Expand(props, state, new ExpandContext(reconciler, cell));
                ref var data = ref cell.GetUnchecked<Cell>();
                data.States?.CompleteExpansion();
                hasDependencies = data.ContextDependencies != null || data.PendingContextDependencies != null;
                ctx = new GraphContext(reconciler, cell, data.Slots, data.Depth, data.Schedule, data.Scope) {
                    Output = data.Output,
                };
            }
            finally {
                reconciler._expandingCell = default;
            }

            ctx.Apply(prevTree, next);
            if (hasDependencies) CommitDependencies(cell);
            cell.GetUnchecked<PrevTree<TTree>>() = new() {
                Value = next,
                Mounted = true,
            };
        }
    }
}
