using System.Buffers;
using System.Runtime.CompilerServices;

namespace Sia;

public static class WorldEntityHostBatchExtensions
{
    public static void AddComponentToAll<TEntity, TInnerHost, TComponent>(
        this WorldEntityHost<TEntity, TInnerHost> source,
        ReadOnlySpan<TComponent> values)
        where TEntity : struct, IHList
        where TInnerHost : notnull, IEntityHost<TEntity>, new()
    {
        var world = source.World;
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        var count = source.Count;
        if (values.Length != count) throw new ArgumentException("A value is required for each entity.", nameof(values));
        if (count == 0) return;

        var copiedValues = ArrayPool<TComponent>.Shared.Rent(count);
        try {
            values.CopyTo(copiedValues);
            if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
            if (source is WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> arraySource
                && arraySource.ManagedHost is { } managed && managed.Count == count
                && world.TryGetHost<HList<TComponent, TEntity>, ArrayEntityHost<HList<TComponent, TEntity>>>(out var target)) {
                var rows = new BatchRows<TEntity>.AddHeads<TComponent>(copiedValues.AsSpan(0, count));
                if (arraySource.TryBulkAddAll(target, rows)) return;
            }
            var entities = ArrayPool<Entity>.Shared.Rent(count);
            try {
                EntityBatch.CopyTo(source, entities.AsSpan(0, count));
                for (var i = 0; i < count; i++) entities[i].Add(copiedValues[i]);
            }
            finally { ArrayPool<Entity>.Shared.Return(entities, clearArray: true); }
        }
        finally {
            ArrayPool<TComponent>.Shared.Return(copiedValues,
                clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<TComponent>());
        }
    }

    public static void RemoveHeadComponentFromAll<THead, TTail, TInnerHost>(
        this WorldEntityHost<HList<THead, TTail>, TInnerHost> source)
        where TTail : struct, IHList
        where TInnerHost : notnull, IEntityHost<HList<THead, TTail>>, new()
    {
        var world = source.World;
        if (!world.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        var count = source.Count;
        if (count == 0) return;
        if (source is WorldEntityHost<HList<THead, TTail>, ArrayEntityHost<HList<THead, TTail>>> arraySource
            && arraySource.ManagedHost is not null
            && world.TryGetHost<TTail, ArrayEntityHost<TTail>>(out var target)) {
            if (arraySource.TryBulkRemoveHeadAll<THead, TTail>(target)) return;
        }
        var entities = ArrayPool<Entity>.Shared.Rent(count);
        try {
            EntityBatch.CopyTo(source, entities.AsSpan(0, count));
            for (var i = 0; i < count; i++) entities[i].Remove<THead>();
        }
        finally { ArrayPool<Entity>.Shared.Return(entities, clearArray: true); }
    }
}
