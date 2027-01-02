using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia.Reactive;

public readonly record struct Keyed<TKey, TSpec>(TKey Key, TSpec Props)
    where TKey : notnull
    where TSpec : struct, ISpec, IEquatable<TSpec>;

public interface IForEachCleanup
{
    public void CollectChildren(List<Entity> destination);
}

internal interface IRecyclableForEachCleanup : IForEachCleanup, ISlotResource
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

    private int _claim;
    ref int ISlotResource.Claim => ref _claim;

    private readonly List<TKey> _staleKeys = [];
    private readonly HashSet<TKey> _seenKeys = [];
    private object? _updates;
    private Entity _patchOutput;

    public void ValidateKeys<TSpec>(ReadOnlySpan<Keyed<TKey, TSpec>> items)
        where TSpec : struct, ISpec, IEquatable<TSpec>
    {
        try {
            foreach (ref readonly var item in items) {
                if (!_seenKeys.Add(item.Key)) ThrowDuplicateKey(item.Key);
            }
        }
        finally {
            _seenKeys.Clear();
        }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDuplicateKey(TKey key)
        => throw new InvalidOperationException($"Duplicate key '{key}' in Term.ForEach.");

    internal int Upsert<TSpec>(
        ReadOnlySpan<Keyed<TKey, TSpec>> items,
        int slotIndex,
        ref GraphContext context,
        ExpansionChanges? changes = null)
        where TSpec : struct, ISpec, IEquatable<TSpec>
    {
        ValidateKeys(items);
        var stamp = ++Stamp;
        UpsertItems(items, stamp, slotIndex, ref context, changes);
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
            changes?.Record((Index: this, Previous: _patchOutput),
                static (_, saved) => saved.Index._patchOutput = saved.Previous);
            foreach (var entry in ByKey.Values) {
                if (entry.Cell.IsValid) context.TryReuseCell(entry.Cell);
            }
            _patchOutput = context.Output;
        }
        UpsertItems(upserts, ++Stamp, slotIndex, ref context, changes);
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
        changes.Record((Index: this, key, entry),
            static (owner, saved) => saved.Index.Attach(owner, saved.key, saved.entry),
            commit: static (owner, saved) => owner.DestroySlot(saved.entry.Cell));
    }

    private void Attach(Reconciler owner, TKey key, Entry entry)
    {
        try {
            ByKey[key] = entry;
        }
        catch (Exception error) {
            Outcome<Exception>.Failure(error)
                .Attempt((owner, entry.Cell), static (in item) => item.owner.DestroySlot(item.Cell))
                .ThrowFailure();
        }
    }

    void IRecyclableForEachCleanup.Reset()
    {
        ByKey.Clear();
        _staleKeys.Clear();
        _seenKeys.Clear();
        _patchOutput = default;
        Stamp = 0;
    }

    private void UpsertItems<TSpec>(
        ReadOnlySpan<Keyed<TKey, TSpec>> items,
        int stamp,
        int slotIndex,
        ref GraphContext context,
        ExpansionChanges? changes)
        where TSpec : struct, ISpec, IEquatable<TSpec>
    {
        List<(Entity Cell, TSpec Props)>? pending = null;
        foreach (ref readonly var item in items) {
            var key = item.Key;
            ref var entry = ref CollectionsMarshal.GetValueRefOrNullRef(ByKey, key);
            if (!Unsafe.IsNullRef(ref entry) && entry.Cell is { IsValid: true } cell) {
                if (entry.Stamp == stamp) ThrowDuplicateKey(key);
                if (context.TryReuseCell(cell)) {
                    entry.Stamp = stamp;
                    var equal = cell.GetUnchecked<TSpec>().Equals(item.Props);
                    ObjectDisposedException.ThrowIf(context.Reconciler.IsRetired, context.Reconciler);
                    if (!equal) {
                        if (changes == null) context.Reconciler.UpdateMount(cell, item.Props);
                        else {
                            pending ??= BeginUpdates<TSpec>(changes);
                            pending.Add((cell, item.Props));
                        }
                    }
                    continue;
                }
                Remove(context.Reconciler, key, changes);
            }
            MountItem(key, item.Props, stamp, slotIndex, ref context, changes);
        }
    }

    private List<(Entity Cell, TSpec Props)> BeginUpdates<TSpec>(ExpansionChanges changes)
        where TSpec : struct, ISpec
    {
        if (_updates is not List<(Entity Cell, TSpec Props)> pending) _updates = pending = [];
        changes.Record(pending, static (_, items) => items.Clear(), static (owner, items) => {
            try {
                foreach (ref readonly var update in CollectionsMarshal.AsSpan(items)) {
                    owner.UpdateMount(update.Cell, update.Props);
                }
            }
            finally {
                items.Clear();
            }
        });
        return pending;
    }

    private void MountItem<TSpec>(
        TKey key, in TSpec props,
        int stamp,
        int slotIndex,
        ref GraphContext context,
        ExpansionChanges? changes)
        where TSpec : struct, ISpec, IEquatable<TSpec>
    {
        var created = context.Reconciler.MountSub(
            props,
            context.Cell,
            context.Depth + 1,
            slotIndex,
            context.Schedule,
            context.Scope,
            context.Output);
        Attach(context.Reconciler, key, new Entry { Cell = created, Stamp = stamp });
        changes?.Record((ByKey, key, created), static (owner, saved) =>
            Outcome<Exception>.Success
                .Attempt((saved.ByKey, saved.key), static (in item) => item.ByKey.Remove(item.key))
                .Attempt((owner, saved.created), static (in item) => item.owner.DestroySlot(item.created))
                .ThrowIfFailed());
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
        var slotIndex = ctx.GetMountSlot();
        var index = ctx.Reconciler.RentEachIndex<TKey>();
        ctx.AttachSlot(slotIndex, ctx.Reconciler.CreateNode(new EachNode(index)));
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
        var changes = ctx.Changes;
        var stamp = index.Upsert(next.Items.Span, slotIndex, ref ctx, changes);
        if (index.ByKey.Count != next.Items.Length) {
            index.RemoveStale(ctx.Reconciler, stamp, changes);
        }
        ctx.Advance();
    }
}
