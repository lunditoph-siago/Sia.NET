using System.Buffers;

namespace Sia.Reactive;

public readonly record struct Keyed<TKey, TSpec>(TKey Key, TSpec Props)
    where TKey : notnull
    where TSpec : struct, ISpec, IEquatable<TSpec>;

public interface IForEachCleanup
{
    public void CollectChildren(List<Entity> destination);
}

internal interface IRecyclableForEachCleanup : IForEachCleanup
{
    public void CopyChildren(List<Entity> destination);
    public CellSlot[] RentChildren(out int count);
    public void Reset();
}

public readonly record struct EachNode(IForEachCleanup Cleanup);

public sealed class EachIndex<TKey> : IRecyclableForEachCleanup
    where TKey : notnull
{
    public struct Entry
    {
        public Entity Cell;
        public int Stamp;
    }

    public readonly Dictionary<TKey, Entry> ByKey = [];
    public int Stamp;

    private readonly List<TKey> _staleKeys = [];
    private readonly HashSet<TKey> _seenKeys = [];
    private Entity _patchOutput;

    public void ValidateKeys<TSpec>(ReadOnlySpan<Keyed<TKey, TSpec>> items)
        where TSpec : struct, ISpec, IEquatable<TSpec>
    {
        try {
            foreach (ref readonly var item in items) {
                if (!_seenKeys.Add(item.Key)) {
                    throw new InvalidOperationException(
                        $"Duplicate key '{item.Key}' in Term.ForEach.");
                }
            }
        }
        finally {
            _seenKeys.Clear();
        }
    }

    internal int Upsert<TSpec>(
        ReadOnlySpan<Keyed<TKey, TSpec>> items,
        int slotIndex,
        ref GraphContext context,
        ExpansionChanges? changes = null)
        where TSpec : struct, ISpec, IEquatable<TSpec>
    {
        ValidateKeys(items);
        var stamp = ++Stamp;
        foreach (ref readonly var item in items) {
            UpsertItem(item, stamp, slotIndex, ref context, changes);
        }
        return stamp;
    }

    internal void Patch<TSpec>(
        ReadOnlySpan<Keyed<TKey, TSpec>> upserts,
        ReadOnlySpan<TKey> removals,
        int slotIndex,
        ref GraphContext context,
        ExpansionChanges? changes = null)
        where TSpec : struct, ISpec, IEquatable<TSpec>
    {
        ValidateKeys(upserts);
        foreach (ref readonly var key in removals) {
            Remove(context.Reconciler, key, changes);
        }
        if (_patchOutput != context.Output) {
            foreach (var entry in ByKey.Values) {
                if (entry.Cell.IsValid) context.TryReuseCell(entry.Cell);
            }
            _patchOutput = context.Output;
        }
        foreach (ref readonly var item in upserts) {
            UpsertItem(item, Stamp, slotIndex, ref context, changes);
        }
    }

    public void CollectChildren(List<Entity> destination)
    {
        CopyChildren(destination);
        ByKey.Clear();
    }

    void IRecyclableForEachCleanup.CopyChildren(List<Entity> destination) => CopyChildren(destination);

    private void CopyChildren(List<Entity> destination)
    {
        foreach (var entry in ByKey.Values) {
            if (entry.Cell.IsValid) {
                destination.Add(entry.Cell);
            }
        }
    }

    CellSlot[] IRecyclableForEachCleanup.RentChildren(out int count)
    {
        count = 0;
        if (ByKey.Count == 0) {
            return [];
        }
        var children = ArrayPool<CellSlot>.Shared.Rent(ByKey.Count);
        try {
            foreach (var (_, entry) in ByKey) {
                if (entry.Cell.IsValid) {
                    children[count++] = new CellSlot(entry.Cell);
                }
            }
            ByKey.Clear();
            return children;
        }
        catch {
            children.AsSpan(0, count).Clear();
            ArrayPool<CellSlot>.Shared.Return(children);
            throw;
        }
    }

    public void RemoveStale(Reconciler reconciler, int stamp)
        => RemoveStale(reconciler, stamp, null);

    internal void RemoveStale(Reconciler reconciler, int stamp, ExpansionChanges? changes)
    {
        var staleKeys = _staleKeys;
        foreach (var (key, entry) in ByKey) {
            if (entry.Stamp != stamp) {
                staleKeys.Add(key);
            }
        }
        var result = Outcome<Exception>.Success;
        try {
            foreach (var key in staleKeys) {
                result = result.Attempt((Index: this, reconciler, key, changes),
                    static (in item) => item.Index.Remove(item.reconciler, item.key, item.changes));
            }
        }
        finally {
            staleKeys.Clear();
        }
        result.ThrowIfFailed();
    }

    private void Remove(Reconciler reconciler, TKey key, ExpansionChanges? changes)
    {
        if (!ByKey.Remove(key, out var entry) || !entry.Cell.IsValid) return;
        if (changes == null) {
            reconciler.DestroySlot(entry.Cell);
            return;
        }
        changes.Record((ByKey, key, entry),
            static (_, saved) => saved.ByKey[saved.key] = saved.entry,
            commit: static (owner, saved) => owner.DestroySlot(saved.entry.Cell));
    }

    void IRecyclableForEachCleanup.Reset()
    {
        ByKey.Clear();
        _staleKeys.Clear();
        _seenKeys.Clear();
        _patchOutput = default;
        Stamp = 0;
    }

    private void UpsertItem<TSpec>(
        in Keyed<TKey, TSpec> item,
        int stamp,
        int slotIndex,
        ref GraphContext context,
        ExpansionChanges? changes)
        where TSpec : struct, ISpec, IEquatable<TSpec>
    {
        if (ByKey.TryGetValue(item.Key, out var entry)
            && entry.Cell is { IsValid: true } cell) {
            if (context.TryReuseCell(cell)) {
                ref var previous = ref cell.GetUnchecked<TSpec>();
                if (!previous.Equals(item.Props)) {
                    if (changes != null) {
                        changes.Record((cell, previous, cell.GetUnchecked<Cell>().InDirty),
                            static (_, saved) => {
                                saved.cell.GetUnchecked<TSpec>() = saved.previous;
                                saved.cell.GetUnchecked<Cell>().InDirty = saved.InDirty;
                            });
                    }
                    context.Reconciler.UpdateMount(cell, item.Props);
                }
                entry.Stamp = stamp;
                ByKey[item.Key] = entry;
                return;
            }
            context.Reconciler.DestroySlot(cell);
        }

        var created = context.Reconciler.MountSub(
            item.Props,
            context.Cell,
            context.Depth + 1,
            slotIndex,
            context.Schedule,
            context.Scope,
            context.Output);
        entry.Cell = created;
        entry.Stamp = stamp;
        if (changes != null) {
            changes.Record((ByKey, item.Key, created), static (owner, saved) => {
                saved.ByKey.Remove(saved.Key);
                owner.DestroySlot(saved.created);
            });
        }
        ByKey[item.Key] = entry;
    }
}

public readonly record struct ForEachTerm<TKey, TSpec>(ReadOnlyMemory<Keyed<TKey, TSpec>> Items)
    : ITerm<ForEachTerm<TKey, TSpec>>
    where TKey : notnull
    where TSpec : struct, ISpec, IEquatable<TSpec>
{
    public static int SlotCount => 1;

    public static void Mount(in ForEachTerm<TKey, TSpec> self, ref GraphContext ctx)
    {
        var slotIndex = ctx.NextSlotIndex;
        var index = ctx.Reconciler.RentEachIndex<TKey>();
        ctx.SetSlot(ctx.Reconciler.CreateNode(new EachNode(index)));
        index.Upsert(self.Items.Span, slotIndex, ref ctx);
    }

    public static void Reconcile(
        in ForEachTerm<TKey, TSpec> prev, in ForEachTerm<TKey, TSpec> next,
        ref GraphContext ctx)
    {
        var slot = ctx.PeekSlot();
        if (slot is not { IsValid: true } eachNode) {
            Mount(next, ref ctx);
            return;
        }

        var slotIndex = ctx.NextSlotIndex;
        var index = (EachIndex<TKey>)eachNode.GetUnchecked<EachNode>().Cleanup;
        var changes = ctx.ChangesFor<ForEachTerm<TKey, TSpec>>();
        var stamp = index.Upsert(next.Items.Span, slotIndex, ref ctx, changes);
        if (index.ByKey.Count != next.Items.Length) {
            index.RemoveStale(ctx.Reconciler, stamp, changes);
        }
        ctx.Advance();
    }
}
