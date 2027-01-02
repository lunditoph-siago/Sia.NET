namespace Sia.Reactive;

internal abstract class Expander
{
    public abstract void Expand(Reconciler reconciler, Entity cell);
}

public sealed partial class Reconciler
{
    private abstract class CellFactory<TSpec> : Expander
        where TSpec : struct, ISpec
    {
        public abstract Entity Create(Reconciler owner, in TSpec props, EntityReference parent,
            int depth, int slotInParent, ScheduleRegistry? schedule, ContextScope? scope, Entity output);
    }

    private sealed class CellExpander<TSpec, TState, TTree> : CellFactory<TSpec>
        where TSpec : struct, ISpec<TSpec, TState, TTree>
        where TState : struct
        where TTree : struct, ITerm<TTree>
    {
        public static readonly CellExpander<TSpec, TState, TTree> Instance = new();

        public override Entity Create(Reconciler owner, in TSpec props, EntityReference parent,
            int depth, int slotInParent, ScheduleRegistry? schedule, ContextScope? scope, Entity output)
        {
            var state = TSpec.InitialState(props);
            ObjectDisposedException.ThrowIf(owner.IsRetired, owner);
            var identity = new NodeIdentity(++owner._nextIdentity);
            var cell = owner.CreateGraphEntity(HList.From(
                props,
                state,
                new PrevTree<TTree>(),
                new Cell {
                    Identity = identity,
                    Parent = parent.GetOrDefault(),
                    Depth = depth,
                    SlotInParent = slotInParent,
                    Slots = owner.RentCellSlots(TTree.SlotCount),
                    Expander = this,
                    Schedule = schedule,
                    Scope = scope,
                    Output = output,
                }));
            cell.GetUnchecked<Cell>().Bind(cell);
            owner._pendingWork.Add(new(new(cell), identity));
            return cell;
        }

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
                ObjectDisposedException.ThrowIf(reconciler.IsRetired, reconciler);
                ref var data = ref cell.GetUnchecked<Cell>();
                data.States?.CompleteExpansion();
                hasDependencies = data.ContextDependencies != null || data.PendingContextDependencies != null;
                ctx = new GraphContext(reconciler, cell, data);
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
