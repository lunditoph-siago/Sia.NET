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
    internal Entity Output;

    private readonly CellSlot[] _slots = slots;
    private int _cursor;

    public readonly int NextSlotIndex {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _cursor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSlot(Entity entity) => _slots[_cursor++].Entity = entity;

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
            Reconciler.EnqueueDirty(child, ref data);
        }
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
