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
    private ulong _created;
    private List<int>? _overflow;
    private Type? _reconciliationRoot;

    public readonly int NextSlotIndex {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _cursor;
    }

    internal void Apply<TTree>(in PrevTree<TTree> previous, in TTree next)
        where TTree : struct, ITerm<TTree>
    {
        try {
            if (previous.Mounted) {
                _reconciliationRoot = typeof(TTree);
                TTree.Reconcile(previous.Value, next, ref this);
            }
            else {
                TTree.Mount(next, ref this);
            }
        }
        catch (Exception error) {
            Rollback(error);
        }
    }

    internal readonly ExpansionChanges? ChangesFor<TStandalone>()
        => _reconciliationRoot == null || _reconciliationRoot == typeof(TStandalone) ? null : Reconciler.Changes;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSlot(Entity entity)
    {
        _slots[_cursor].Entity = entity;
        if (_cursor < 64) _created |= 1UL << _cursor;
        else (_overflow ??= []).Add(_cursor);
        _cursor++;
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
        var slots = _slots;
        var owner = Reconciler;
        if (_overflow is { } indices) {
            for (var i = indices.Count - 1; i >= 0; i--) Release(indices[i]);
        }
        for (var bits = _created; bits != 0;) {
            var index = System.Numerics.BitOperations.Log2(bits);
            bits ^= 1UL << index;
            Release(index);
        }
        result.ThrowFailure();

        void Release(int index)
        {
            var slot = slots[index];
            slots[index] = default;
            result = result.Attempt((owner, slot), static (in item) => item.owner.DestroySlot(item.slot));
        }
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
            data.Output = Output;
            data.Rebinding = true;
        }
        if (data.Rebinding || data.Invalidated) Reconciler.EnqueueDirty(child, ref data);
        return true;
    }

    public void RemountRange(int count)
    {
        var start = _cursor;
        DestroyRange(count);
        RewindTo(start);
    }

    public void DestroyRange(int count)
    {
        var slots = _slots;
        var start = _cursor;
        var end = start + count;
        var result = Outcome<Exception>.Success;
        var reconciler = Reconciler;
        for (var i = end - 1; i >= start; i--) {
            var slot = slots[i];
            slots[i] = default;
            var operation = (Owner: reconciler, Slot: slot);
            result = result.Attempt(
                operation,
                static (in (Reconciler Owner, CellSlot Slot) value)
                    => value.Owner.DestroySlot(value.Slot));
        }
        _cursor = end;
        result.ThrowIfFailed();
    }
}
