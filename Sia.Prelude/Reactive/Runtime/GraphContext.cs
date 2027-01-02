using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia.Reactive;

public ref struct GraphContext : IRowReceiver
{
    public readonly Reconciler Reconciler;
    public readonly World World => Reconciler.World;
    public readonly Entity Cell;
    public readonly int Depth;

    public ScheduleRegistry? Schedule;
    public ContextScope? Scope;
    public Entity Output { readonly get; internal set; }

    private readonly CellSlot[] _slots;
    private Reconciler.SlotLayout _layout;
    private int _cursor;
    internal Type? Root { readonly get; private set; }
    internal readonly bool IsUpdating => Reconciler.Applying == Reconciler.Expansion.Update;
    internal readonly ExpansionChanges? Changes => IsUpdating ? Reconciler.Changes : null;

    public GraphContext(Reconciler reconciler, Entity cell, CellSlot[] slots, int depth,
        ScheduleRegistry? schedule, ContextScope? scope)
    {
        if (!reconciler.IsApplying(cell, slots)) {
            throw new InvalidOperationException("A graph context must belong to the tree being applied.");
        }
        Reconciler = reconciler;
        Cell = cell;
        _slots = slots;
        Depth = depth;
        Schedule = schedule;
        Scope = scope;
    }

    internal GraphContext(Reconciler reconciler, Entity cell, in Cell data)
    {
        Reconciler = reconciler;
        Cell = cell;
        _slots = data.Slots;
        Depth = data.Depth;
        Schedule = data.Schedule;
        Scope = data.Scope;
        Output = data.Output;
    }

    public readonly int NextSlotIndex {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _cursor;
    }

    internal void MountRoot<TTerm>(in TTerm term) where TTerm : struct, ITerm<TTerm>
    {
        Root = null;
        Reconciler.Applying = Reconciler.Expansion.Mount;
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
                Reconciler.Applying = Reconciler.Expansion.Update;
                TTree.Reconcile(previous.Value, next, ref this);
            }
            else {
                MountRoot(next);
            }
            ObjectDisposedException.ThrowIf(Reconciler.IsRetired, Reconciler);
        }
        catch (Exception error) {
            var mounting = !IsUpdating;
            Reconciler.Applying = Reconciler.Expansion.None;
            var result = Reconciler.Changes.Finish(Outcome<Exception>.Failure(error));
            if (mounting) result = ReleaseSlots(Reconciler, _slots, 0, _slots.Length, result);
            result.ThrowFailure();
        }
        Reconciler.Applying = Reconciler.Expansion.None;
    }

    public void CreateSlots<TList>(scoped ReadOnlySpan<TList> rows) where TList : struct, IHList
    {
        if (rows.IsEmpty) return;
        ObjectDisposedException.ThrowIf(Reconciler.IsRetired, Reconciler);
        var slots = _slots.AsSpan(_cursor, rows.Length);
        var host = World.GetArrayHost<TList>();
        if (host.ManagedHost == null) {
            throw new NotSupportedException("Use SetSlot for entities created by a custom host.");
        }
        ObjectDisposedException.ThrowIf(Reconciler.IsRetired, Reconciler);
        if (!IsUpdating) {
            foreach (ref readonly var slot in slots) {
                if (slot.Occupied) throw new InvalidOperationException("The reactive slot is already occupied.");
            }
        }
        _layout = new(host.Owner, World);
        if (host.TryCreateMany(rows, ref this)) return;
        foreach (ref readonly var row in rows) {
            GetMountSlot();
            host.CreateOwned(row, ref this);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void IRowReceiver.Receive<TEntity>(Entity entity, scoped in TEntity row)
    {
        var state = entity.GetStateUnchecked();
        state.IsClaimed = true;
        WriteSlot(_cursor, new CellSlot(state, Reconciler.RegisterRow(_layout, row)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSlot(Entity entity)
    {
        var index = GetMountSlot();
        CellSlot slot = default;
        if (entity.IsValid) {
            if (IsUpdating && _slots[index].Entity == entity) {
                _cursor++;
                return;
            }
            if (!Reconciler.TryClaimSlot(entity, ref _layout, out slot)) {
                throw new InvalidOperationException("The entity is already owned or being released.");
            }
        }
        WriteSlot(index, slot);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly int GetMountSlot()
    {
        ObjectDisposedException.ThrowIf(Reconciler.IsRetired, Reconciler);
        ref var slot = ref _slots[_cursor];
        if (!IsUpdating && slot.Occupied) {
            throw new InvalidOperationException("The reactive slot is already occupied.");
        }
        return _cursor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AttachSlot(int index, Entity entity, bool isOutput = false)
    {
        var slot = new CellSlot(entity) { CleanupIndex = isOutput ? CellSlot.Output : 0 };
        if (!IsUpdating && _slots[index].Occupied) ThrowSlotClaimed(slot);
        WriteSlot(index, slot);
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly void ThrowSlotClaimed(CellSlot slot)
        => Outcome<Exception>.Failure(new InvalidOperationException("The reactive slot was claimed during mounting."))
            .Attempt((owner: Reconciler, slot), static (in item) => item.owner.DestroySlot(item.slot))
            .ThrowFailure();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteSlot(int index, CellSlot slot)
    {
        if (IsUpdating) Reconciler.Changes.ReplaceSlot(_slots, index, slot);
        else _slots[index] = slot;
        _cursor = index + 1;
    }

    internal void MountChild<TSpec>(in TSpec props)
        where TSpec : struct, ISpec
    {
        var index = GetMountSlot();
        var child = Reconciler.MountSub(props, Cell, Depth + 1, index, Schedule, Scope, Output);
        AttachSlot(index, child);
    }

    internal void MountEffect<T>(DeferredEffect<T> effect, in T binding)
        where T : struct
    {
        var index = GetMountSlot();
        AttachSlot(index, Reconciler.CreateNode(new EffectNode(effect)));
        effect.Update(binding);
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
        if (!IsUpdating) {
            ReleaseSlots(Reconciler, _slots, start, _cursor, Outcome<Exception>.Success).ThrowIfFailed();
            return;
        }
        for (var i = _cursor - 1; i >= start; i--) Reconciler.Changes.ReplaceSlot(_slots, i, default);
    }
}
