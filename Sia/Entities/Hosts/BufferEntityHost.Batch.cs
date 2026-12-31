using System.Runtime.CompilerServices;

namespace Sia;

public partial class BufferEntityHost<TEntity, TBuffer>
    where TEntity : struct, IHList
    where TBuffer : notnull, IBuffer<TEntity>
{
    protected bool TryBatchAdd<TComponent, THost>(
        WorldEntityHost<TEntity, THost> source, ReadOnlySpan<Entity> entities, in TComponent initial)
        where THost : notnull, IEntityHost<TEntity>, new()
        => source.TryBatchAdd(this, entities, initial);

    protected bool TryBatchRemove<TComponent, THost>(
        WorldEntityHost<TEntity, THost> source, ReadOnlySpan<Entity> entities, TypeProxy<TComponent> _)
        where THost : notnull, IEntityHost<TEntity>, new()
        => source.TryBatchRemove(this, entities, _);

    private readonly ref struct BatchMove<TDestination, TMap>(
        BufferEntityHost<TEntity, ArrayBuffer<TEntity>> source,
        BufferEntityHost<TDestination, ArrayBuffer<TDestination>> destination,
        EntityOwner owner, int start, int count, TMap map)
        where TDestination : struct, IHList
        where TMap : struct, BatchRows<TEntity>.IRowMap<TDestination>, allows ref struct
    {
        public readonly BufferEntityHost<TEntity, ArrayBuffer<TEntity>> Source = source;
        public readonly BufferEntityHost<TDestination, ArrayBuffer<TDestination>> Destination = destination;
        public readonly EntityOwner Owner = owner;
        public readonly int Start = start;
        public readonly int Count = count;
        public readonly TMap Map = map;
    }

    internal static void MoveAll<TDestination, TMap>(
        BufferEntityHost<TEntity, ArrayBuffer<TEntity>> source,
        BufferEntityHost<TDestination, ArrayBuffer<TDestination>> destination,
        EntityOwner owner, TMap map)
        where TDestination : struct, IHList
        where TMap : struct, BatchRows<TEntity>.IRowMap<TDestination>, allows ref struct
    {
        var count = source._entities.Count;
        var start = destination.Storage.Count;
        var end = checked(start + count);
        destination.ReserveRowCapacity(end);
        destination.Storage.Count = end;
        var move = new BatchMove<TDestination, TMap>(source, destination, owner, start, count, map);
        source.Storage.HandleRows(destination.Storage, in move, static (
            scoped Span<TEntity> sourceRows, scoped Span<TDestination> targetRows,
            scoped in BatchMove<TDestination, TMap> move) => {
            BatchRows<TEntity>.Copy(sourceRows, targetRows, move.Source._entities.AsSpan(),
                move.Owner, move.Start, move.Count, move.Map);
            move.Source.FinishMoveAll(move.Destination, sourceRows, move.Count);
        });
    }

    private void FinishMoveAll<TDestination>(
        BufferEntityHost<TDestination, ArrayBuffer<TDestination>> destination, scoped Span<TEntity> sourceRows, int count)
        where TDestination : struct, IHList
    {
        destination._entities.AddRangeWithinCapacity(_entities);
        Version += count;
        destination.Version += count;
        sourceRows[..count].Clear();
        _entities.Clear();
        Storage.Count = 0;
    }
}

internal static class BatchRows<TEntity> where TEntity : struct, IHList
{
    public interface IRowMap<TDestination>
    {
        TDestination Map(ref TEntity row, int index);
    }

    public readonly struct AddHead<TComponent>(TComponent initial) : IRowMap<HList<TComponent, TEntity>>
    {
        public HList<TComponent, TEntity> Map(ref TEntity row, int index) => HList.Cons(initial, row);
    }

    public readonly ref struct AddHeads<TComponent>(ReadOnlySpan<TComponent> values)
        : IRowMap<HList<TComponent, TEntity>>
    {
        private readonly ReadOnlySpan<TComponent> _values = values;

        public HList<TComponent, TEntity> Map(ref TEntity row, int index)
            => HList.Cons(_values[index], row);
    }

    public readonly struct RemoveHead<THead, TTail> : IRowMap<TTail>
        where TTail : struct, IHList
    {
        public TTail Map(ref TEntity row, int index)
            => Unsafe.As<TEntity, HList<THead, TTail>>(ref row).Tail;
    }

    public static void Copy<TDestination, TMap>(scoped Span<TEntity> sourceRows,
        scoped Span<TDestination> targetRows, scoped ReadOnlySpan<Entity> entities,
        EntityOwner target, int start, int count, TMap transform)
        where TDestination : struct, IHList
        where TMap : struct, IRowMap<TDestination>, allows ref struct
    {
        var source = sourceRows[..count];
        var destination = targetRows.Slice(start, count);
        entities = entities[..count];
        for (var i = 0; i < count; i++) {
            destination[i] = transform.Map(ref source[i], i);
            entities[i].GetStateUnchecked().Publish(target, start + i);
        }
    }
}
