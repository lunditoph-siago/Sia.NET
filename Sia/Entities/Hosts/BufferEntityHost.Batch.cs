using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CommunityToolkit.HighPerformance;

namespace Sia;

public partial class BufferEntityHost<TEntity, TBuffer>
    where TEntity : struct, IHList
    where TBuffer : notnull, IBuffer<TEntity>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanBatchTransition<TDestination>(
        WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> source,
        WorldEntityHost<TDestination, ArrayEntityHost<TDestination>> target)
        where TDestination : struct, IHList
    {
        var world = source.World;
        return ReferenceEquals(this, source.ManagedHost)
            && ReferenceEquals(world, target.World)
            && target.ManagedHost is { } destination
            && ReferenceEquals(World, world) && ReferenceEquals(destination.World, world)
            && !target.IsClosed
            && !source.HasMigrationObservers && !target.HasMigrationObservers
            && world.Dispatcher.HasNoUntypedListeners
            && _entities.Count == Storage.Count
            && destination._entities.Count == destination.Storage.Count;
    }

    private bool CanMoveAll(EntityOwner source)
    {
        var entities = _entities.AsSpan();
        for (var i = 0; i < entities.Length; i++) {
            ref readonly var entity = ref entities[i];
            if (!ReferenceEquals(entity.Owner, source)) return false;
            var state = entity.GetStateUnchecked();
            if (state.Slot != i || state.IsTransitioning || state.EventSink is not null) return false;
        }
        return true;
    }

    private static class BatchHost<THost> where THost : notnull, IEntityHost<TEntity>
    {
        private static bool Uses(
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods)] Type contract,
            string name, Type declaringType)
        {
            try {
                var map = typeof(THost).GetInterfaceMap(contract);
                for (var i = 0; i < map.InterfaceMethods.Length; i++) {
                    if (map.InterfaceMethods[i].Name == name) return map.TargetMethods[i]?.DeclaringType == declaringType;
                }
            }
            catch (Exception error) when (error is ArgumentException or InvalidCastException or NotSupportedException or TypeLoadException) {}
            return false;
        }

        private static readonly Type s_base = typeof(BufferEntityHost<TEntity, TBuffer>);
        private static readonly bool s_common = Uses(typeof(IEntityHost), nameof(IEntityHost.MoveOut), s_base)
            && Uses(typeof(IEntityHost), nameof(IEntityHost.UnsafeGetEntitySpan), s_base)
            && Uses(typeof(IEntityHost), "get_Count", s_base)
            && Uses(typeof(IEntityHost), "get_Descriptor", s_base)
            && Uses(typeof(IEntityHost), nameof(IEntityHost.GetSiblingHost), typeof(ArrayEntityHost<TEntity>));
        public static readonly bool s_canAdd = s_common && Uses(typeof(IEntityHost), nameof(IEntityHost.Add), s_base);
        public static readonly bool s_canRemove = s_common && Uses(typeof(IEntityHost), nameof(IEntityHost.Remove), s_base);
        public static readonly bool s_defaultAdd = Uses(typeof(IEntityHost), nameof(IEntityHost.TryAddAll), s_base);
        public static readonly bool s_defaultRemove = Uses(typeof(IEntityHost), nameof(IEntityHost.TryRemoveAll), s_base);
    }

    private bool CanBatch<THost>(WorldEntityHost<TEntity, THost> source, scoped ReadOnlySpan<Entity> entities)
        where THost : notnull, IEntityHost<TEntity>, new()
        => ReferenceEquals(this, source.InnerHost) && source.InnerHost.GetType() == typeof(THost)
            && ReferenceEquals(World, source.World) && Storage is ArrayBuffer<TEntity>
            && entities.Length != 0 && entities.SequenceEqual(_entities.AsSpan())
            && _entities.Count == Storage.Count && CanMoveAll(source.Owner);

    internal bool TryAutoBatchAdd<TComponent, THost>(
        WorldEntityHost<TEntity, THost> source, ReadOnlySpan<Entity> entities, in TComponent initial)
        where THost : notnull, IEntityHost<TEntity>, new()
        => RuntimeFeature.IsDynamicCodeSupported && BatchHost<THost>.s_defaultAdd && TryBatchAdd(source, entities, initial);

    internal bool UsesDefaultBatchAdd<THost>() where THost : notnull, IEntityHost<TEntity>
        => RuntimeFeature.IsDynamicCodeSupported && BatchHost<THost>.s_defaultAdd;

    internal bool UsesDefaultBatchRemove<THost>() where THost : notnull, IEntityHost<TEntity>
        => RuntimeFeature.IsDynamicCodeSupported && BatchHost<THost>.s_defaultRemove;

    internal bool TryAutoBatchRemove<TComponent, THost>(
        WorldEntityHost<TEntity, THost> source, ReadOnlySpan<Entity> entities)
        where THost : notnull, IEntityHost<TEntity>, new()
        => RuntimeFeature.IsDynamicCodeSupported && BatchHost<THost>.s_defaultRemove && TryBatchRemove(source, entities, TypeProxy<TComponent>._);

    protected bool TryBatchAdd<TComponent, THost>(
        WorldEntityHost<TEntity, THost> source, ReadOnlySpan<Entity> entities, in TComponent initial)
        where THost : notnull, IEntityHost<TEntity>, new()
    {
        source.World.EnsureOwnerThread();
        if (!RuntimeFeature.IsDynamicCodeSupported || !BatchHost<THost>.s_canAdd || !CanBatch(source, entities)
            || !TEntity.IsStandard || EntityIndexer<TEntity, TComponent>.Offset != -1
            || !source.World.TryGetHost<HList<TComponent, TEntity>, ArrayEntityHost<HList<TComponent, TEntity>>>(out var target)
            || target.ManagedHost is not { } destination
            || !ReferenceEquals(destination.World, source.World)
            || target.IsClosed
            || source.HasMigrationObservers || target.HasMigrationObservers
            || !source.World.Dispatcher.HasNoUntypedListeners
            || !source.World.Dispatcher.HasNoTypedListeners<WorldEvents.Add<TComponent>>()
            || !source.World.Dispatcher.HasNoTypedListeners<WorldEvents.Set<TComponent>>()) return false;
        if (destination._entities.Count != destination.Storage.Count) return false;
        _ = WorldEvents.Add<TComponent>.Instance;
        _ = EventTypeIndexer<WorldEvents.Add<TComponent>>.Index;
        _ = WorldEvents.Set<TComponent>.Instance;
        _ = EventTypeIndexer<WorldEvents.Set<TComponent>>.Index;
        MoveAll(target, new BatchRows<TEntity>.AddHead<TComponent>(initial));
        return true;
    }

    protected bool TryBatchRemove<TComponent, THost>(
        WorldEntityHost<TEntity, THost> source, ReadOnlySpan<Entity> entities, TypeProxy<TComponent> _)
        where THost : notnull, IEntityHost<TEntity>, new()
    {
        source.World.EnsureOwnerThread();
        if (!RuntimeFeature.IsDynamicCodeSupported || !BatchHost<THost>.s_canRemove || !CanBatch(source, entities)) return false;
        var remove = new BatchRemoveHead<TComponent, THost>(this, source);
        TEntity.HandleTailType(_, ref remove);
        return remove.Applied;
    }

    private struct BatchRemoveHead<TComponent, THost>(
        BufferEntityHost<TEntity, TBuffer> host, WorldEntityHost<TEntity, THost> source)
        : IGenericStructTypeHandler<IHList> where THost : notnull, IEntityHost<TEntity>, new()
    {
        public bool Applied;

        public void Handle<TTail>() where TTail : struct, IHList
        {
            var world = source.World;
            if (!world.TryGetHost<TTail, ArrayEntityHost<TTail>>(out var target)) return;

            if (typeof(TEntity) != typeof(HList<TComponent, TTail>)
                || target.ManagedHost is not { } destination
                || target.IsClosed
                || !ReferenceEquals(destination.World, world) || source.HasMigrationObservers || target.HasMigrationObservers
                || !world.Dispatcher.HasNoUntypedListeners
                || !world.Dispatcher.HasNoTypedListeners<WorldEvents.Remove<TComponent>>()
                || destination._entities.Count != destination.Storage.Count) {
                return;
            }
            _ = WorldEvents.Remove<TComponent>.Instance;
            _ = EventTypeIndexer<WorldEvents.Remove<TComponent>>.Index;
            host.MoveAll(target, new BatchRows<TEntity>.RemoveHead<TComponent, TTail>());
            Applied = true;
        }
    }

    private readonly ref struct BatchMove<TDestination, TMap>(
        BufferEntityHost<TEntity, TBuffer> source,
        WorldEntityHost<TDestination, ArrayEntityHost<TDestination>> target,
        int start, int count, TMap map)
        where TDestination : struct, IHList
        where TMap : struct, BatchRows<TEntity>.IRowMap<TDestination>, allows ref struct
    {
        public readonly BufferEntityHost<TEntity, TBuffer> Source = source;
        public readonly WorldEntityHost<TDestination, ArrayEntityHost<TDestination>> Target = target;
        public readonly int Start = start;
        public readonly int Count = count;
        public readonly TMap Map = map;
    }

    private void MoveAll<TDestination, TMap>(
        WorldEntityHost<TDestination, ArrayEntityHost<TDestination>> target, TMap map)
        where TDestination : struct, IHList
        where TMap : struct, BatchRows<TEntity>.IRowMap<TDestination>, allows ref struct
    {
        var sourceBuffer = (ArrayBuffer<TEntity>)(object)Storage;
        var destination = target.InnerHost;
        var count = _entities.Count;
        var world = target.World;
        world.BeginHostOperation();
        Exception? operationFailure = null;
        try {
            var start = destination.Storage.Count;
            var end = checked(start + count);
            destination.EnsureRowCapacity(end);
            destination.Storage.Count = end;
            var move = new BatchMove<TDestination, TMap>(this, target, start, count, map);
            sourceBuffer.HandleRows(destination.Storage, in move, static (
                scoped Span<TEntity> sourceRows, scoped Span<TDestination> targetRows,
                scoped in BatchMove<TDestination, TMap> move) => {
                BatchRows<TEntity>.Copy(sourceRows, targetRows, move.Source._entities.AsSpan(),
                    move.Target.Owner, move.Start, move.Count, move.Map);
                move.Source.FinishMoveAll(move.Target.InnerHost, sourceRows, move.Count);
            });
        }
        catch (Exception error) {
            operationFailure = error;
            throw;
        }
        finally {
            world.EndHostOperation(operationFailure);
        }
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

    internal bool TryBulkAddAll<TComponent, TMap>(
        WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> source,
        WorldEntityHost<HList<TComponent, TEntity>, ArrayEntityHost<HList<TComponent, TEntity>>> target,
        TMap map)
        where TMap : struct, BatchRows<TEntity>.IRowMap<HList<TComponent, TEntity>>, allows ref struct
    {
        var world = source.World;
        if (!CanBatchTransition(source, target) || Storage is not ArrayBuffer<TEntity>
            || !TEntity.IsStandard || EntityIndexer<TEntity, TComponent>.Offset != -1) return false;
        if (_entities.Count == 0) return true;
        if (!world.Dispatcher.HasNoTypedListeners<WorldEvents.Add<TComponent>>()
            || !world.Dispatcher.HasNoTypedListeners<WorldEvents.Set<TComponent>>()) return false;
        if (!CanMoveAll(source.Owner)) return false;
        _ = WorldEvents.Add<TComponent>.Instance;
        _ = EventTypeIndexer<WorldEvents.Add<TComponent>>.Index;
        _ = WorldEvents.Set<TComponent>.Instance;
        _ = EventTypeIndexer<WorldEvents.Set<TComponent>>.Index;
        MoveAll(target, map);
        return true;
    }

    internal bool TryBulkRemoveHeadAll<THead, TTail>(
        WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> source,
        WorldEntityHost<TTail, ArrayEntityHost<TTail>> target)
        where TTail : struct, IHList
    {
        var world = source.World;
        if (typeof(TEntity) != typeof(HList<THead, TTail>)
            || !CanBatchTransition(source, target) || Storage is not ArrayBuffer<TEntity>) return false;
        var count = _entities.Count;
        if (count == 0) return true;
        if (!world.Dispatcher.HasNoTypedListeners<WorldEvents.Remove<THead>>()) return false;
        if (!CanMoveAll(source.Owner)) return false;
        _ = WorldEvents.Remove<THead>.Instance;
        _ = EventTypeIndexer<WorldEvents.Remove<THead>>.Index;
        MoveAll(target, new BatchRows<TEntity>.RemoveHead<THead, TTail>());
        return true;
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
        ref var source = ref MemoryMarshal.GetReference(sourceRows[..count]);
        ref var destination = ref MemoryMarshal.GetReference(targetRows.Slice(start, count));
        for (var i = 0; i < count; i++) {
            Unsafe.Add(ref destination, i) = transform.Map(ref Unsafe.Add(ref source, i), i);
            entities[i].GetStateUnchecked().Publish(target, start + i);
        }
    }
}
