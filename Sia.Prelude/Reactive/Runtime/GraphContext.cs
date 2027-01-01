using System.Runtime.CompilerServices;

namespace Sia.Reactive;

public ref struct GraphContext(
    Reconciler reconciler,
    Entity cell,
    CellSlot[] slots,
    int depth,
    ScheduleRegistry? schedule,
    ContextScope? scope)
{
    public readonly Reconciler Reconciler = reconciler;
    public readonly World World => Reconciler.World;
    public readonly Entity Cell = cell;
    public readonly int Depth = depth;

    public ScheduleRegistry? Schedule = schedule;
    public ContextScope? Scope = scope;
    public Entity Output { readonly get; internal set; }

    private readonly CellSlot[] _slots = slots;
    private int _cursor;
    internal Type? Root { readonly get; private set; }
    internal readonly ExpansionChanges? Changes => Root == null ? null : Reconciler.Changes;

    public readonly int NextSlotIndex {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _cursor;
    }

    internal void MountRoot<TTerm>(in TTerm term) where TTerm : struct, ITerm<TTerm>
    {
        Root = null;
        TTerm.Mount(term, ref this);
    }

    internal void RetireRoot()
    {
        Reconciler.Changes.Record(_slots, commit: static (owner, slots) =>
            ReleaseSlots(owner, slots, 0, slots.Length, Outcome<Exception>.Success).ThrowIfFailed());
        _cursor = _slots.Length;
    }

    internal void Apply<TTree>(in PrevTree<TTree> previous, in TTree next)
        where TTree : struct, ITerm<TTree>
    {
        try {
            if (previous.Mounted) {
                Root = typeof(TTree);
                TTree.Reconcile(previous.Value, next, ref this);
            }
            else {
                MountRoot(next);
            }
        }
        catch (Exception error) {
            Rollback(error);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSlot(Entity entity)
    {
        if (Root == null) _slots[_cursor].Entity = entity;
        else ReplaceSlot(_cursor, entity);
        _cursor++;
    }

    private readonly void ReplaceSlot(int index, Entity next)
    {
        var previous = _slots[index];
        if (previous.Entity == next && !previous.Expired) return;
        Reconciler.Changes.Record((Slots: _slots, index, previous, next),
            static (owner, saved) => {
                saved.Slots[saved.index] = saved.previous;
                if (saved.next.IsValid) owner.DestroySlot(saved.next);
            },
            static (owner, saved) => owner.DestroySlot(saved.previous));
        _slots[index].Entity = next;
    }

    internal void MountEffect<T>(DeferredEffect<T> effect, in T binding)
        where T : struct
    {
        var node = Reconciler.CreateNode(new EffectNode(effect));
        try {
            effect.Update(binding);
            SetSlot(node);
        }
        catch (Exception error) {
            Outcome<Exception>.Failure(error)
                .Attempt((owner: Reconciler, node), static (in item) => item.owner.DestroySlot(item.node))
                .ThrowFailure();
        }
    }

    private readonly void Rollback(Exception error)
    {
        var result = Reconciler.Changes.Finish(Outcome<Exception>.Failure(error));
        if (Root == null) result = ReleaseSlots(Reconciler, _slots, 0, _slots.Length, result);
        result.ThrowFailure();
    }

    private static Outcome<Exception> ReleaseSlots(Reconciler owner, CellSlot[] slots, int start, int end,
        Outcome<Exception> result)
    {
        for (var i = end - 1; i >= start; i--) {
            var slot = slots[i];
            slots[i] = default;
            result = result.Attempt((owner, slot), static (in item) => item.owner.DestroySlot(item.slot));
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Entity PeekSlot() => _slots[_cursor].Entity;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance() => _cursor++;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int count) => _cursor += count;

    internal void RewindTo(int index) => _cursor = index;

    internal readonly bool TryReuseCell(Entity child)
    {
        ref var data = ref Reconciler.ResolveCellUnchecked(child);
        if (Unsafe.IsNullRef(ref data) || !data.Expanded) return false;

        // The inherited event target can change even when the child's props are equal.
        if (data.Output != Output) {
            if (Changes is { } changes) changes.Record((child, Output), commit: Rebind);
            else Rebind(Reconciler, (child, Output));
        }
        else if (data.Rebinding || data.Invalidated) Reconciler.EnqueueDirty(child, ref data);
        return true;

        static void Rebind(Reconciler owner, (Entity child, Entity Output) update)
        {
            ref var data = ref Reconciler.ResolveCell(update.child);
            if (Unsafe.IsNullRef(ref data)) return;
            data.Output = update.Output;
            data.Rebinding = true;
            owner.EnqueueDirty(update.child, ref data);
        }
    }

    internal readonly void UpdateChild<TSpec>(Entity child, in TSpec props)
        where TSpec : struct, ISpec
    {
        if (Changes is { } changes) {
            changes.Record((child, props), commit: static (owner, update) => owner.UpdateMount(update.child, update.props));
        }
        else Reconciler.UpdateMount(child, props);
    }

    public void RemountRange(int count)
    {
        var start = _cursor;
        DestroyRange(count);
        RewindTo(start);
    }

    public void DestroyRange(int count)
    {
        var start = _cursor;
        _cursor += count;
        if (Root == null) {
            ReleaseSlots(Reconciler, _slots, start, _cursor, Outcome<Exception>.Success).ThrowIfFailed();
            return;
        }
        for (var i = _cursor - 1; i >= start; i--) ReplaceSlot(i, default);
    }
}
