using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia;

public sealed partial class WorldEntityHost<TEntity, TInnerHost>
    where TEntity : struct, IHList
    where TInnerHost : notnull, IEntityHost<TEntity>, new()
{
    private bool CanMoveTo<TDestination>(WorldEntityHost<TDestination, ArrayEntityHost<TDestination>> target)
        where TDestination : struct, IHList
        => ReferenceEquals(World, target.World)
            && target.ManagedHost is { } destination
            && ReferenceEquals(destination.World, World)
            && !target.IsClosed
            && !HasMigrationObservers && !target.HasMigrationObservers
            && World.Dispatcher.HasNoUntypedListeners
            && destination.EntityHandles.Length == destination.Storage.Count;

    private bool CanMoveAll(scoped ReadOnlySpan<Entity> entities)
    {
        var owner = Owner;
        for (var i = 0; i < entities.Length; i++) {
            ref readonly var entity = ref entities[i];
            if (!ReferenceEquals(entity.Owner, owner)) return false;
            var state = entity.GetStateUnchecked();
            if (state.Slot != i || state.IsTransitioning || state.EventSink is not null) return false;
        }
        return true;
    }

    private bool HasNoAddListeners<TComponent>()
        => World.Dispatcher.HasNoTypedListeners<WorldEvents.Add<TComponent>>()
            && World.Dispatcher.HasNoTypedListeners<WorldEvents.Set<TComponent>>();

    internal bool TryBulkAddAll<TComponent, TMap>(
        WorldEntityHost<HList<TComponent, TEntity>, ArrayEntityHost<HList<TComponent, TEntity>>> target,
        TMap map)
        where TMap : struct, BatchRows<TEntity>.IRowMap<HList<TComponent, TEntity>>, allows ref struct
    {
        if (ManagedHost is not { } source || !ReferenceEquals(source.World, World) || !CanMoveTo(target)
            || source.EntityHandles.Length != source.Storage.Count
            || !TEntity.IsStandard || EntityIndexer<TEntity, TComponent>.Offset != -1) return false;
        if (source.EntityHandles.IsEmpty) return true;
        if (!HasNoAddListeners<TComponent>() || !CanMoveAll(source.EntityHandles)) return false;
        MoveAddedRows(source, target, map);
        return true;
    }

    internal bool TryBulkRemoveHeadAll<THead, TTail>(WorldEntityHost<TTail, ArrayEntityHost<TTail>> target)
        where TTail : struct, IHList
    {
        if (typeof(TEntity) != typeof(HList<THead, TTail>)
            || ManagedHost is not { } source || !ReferenceEquals(source.World, World) || !CanMoveTo(target)
            || source.EntityHandles.Length != source.Storage.Count) return false;
        if (source.EntityHandles.IsEmpty) return true;
        if (!World.Dispatcher.HasNoTypedListeners<WorldEvents.Remove<THead>>() || !CanMoveAll(source.EntityHandles)) return false;
        MoveRemovedRows<THead, TTail>(source, target);
        return true;
    }

    private void MoveAddedRows<TComponent, TMap>(
        BufferEntityHost<TEntity, ArrayBuffer<TEntity>> source,
        WorldEntityHost<HList<TComponent, TEntity>, ArrayEntityHost<HList<TComponent, TEntity>>> target,
        TMap map)
        where TMap : struct, BatchRows<TEntity>.IRowMap<HList<TComponent, TEntity>>, allows ref struct
    {
        _ = WorldEvents.Add<TComponent>.Instance;
        _ = EventTypeIndexer<WorldEvents.Add<TComponent>>.Index;
        _ = WorldEvents.Set<TComponent>.Instance;
        _ = EventTypeIndexer<WorldEvents.Set<TComponent>>.Index;
        MoveAll(source, target, map);
    }

    private void MoveRemovedRows<THead, TTail>(
        BufferEntityHost<TEntity, ArrayBuffer<TEntity>> source,
        WorldEntityHost<TTail, ArrayEntityHost<TTail>> target)
        where TTail : struct, IHList
    {
        _ = WorldEvents.Remove<THead>.Instance;
        _ = EventTypeIndexer<WorldEvents.Remove<THead>>.Index;
        MoveAll(source, target, new BatchRows<TEntity>.RemoveHead<THead, TTail>());
    }

    private void MoveAll<TDestination, TMap>(
        BufferEntityHost<TEntity, ArrayBuffer<TEntity>> source,
        WorldEntityHost<TDestination, ArrayEntityHost<TDestination>> target, TMap map)
        where TDestination : struct, IHList
        where TMap : struct, BatchRows<TEntity>.IRowMap<TDestination>, allows ref struct
    {
        World.BeginHostOperation();
        Exception? operationFailure = null;
        try {
            BufferEntityHost<TEntity, ArrayBuffer<TEntity>>.MoveAll(source, target.InnerHost, target.Owner, map);
        }
        catch (Exception error) {
            operationFailure = error;
            throw;
        }
        finally {
            World.EndHostOperation(operationFailure);
        }
    }

    private static class DerivedBatch
    {
        private static bool Uses(
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods)] Type contract,
            string name, Type declaringType)
        {
            try {
                var map = typeof(TInnerHost).GetInterfaceMap(contract);
                for (var i = 0; i < map.InterfaceMethods.Length; i++) {
                    if (map.InterfaceMethods[i].Name == name) return map.TargetMethods[i]?.DeclaringType == declaringType;
                }
            }
            catch (Exception error) when (error is ArgumentException or InvalidCastException or NotSupportedException or TypeLoadException) {
                return false;
            }
            return false;
        }

        private static readonly Type s_base = typeof(BufferEntityHost<TEntity, ArrayBuffer<TEntity>>);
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

    private static bool UsesDefaultBatchAdd => RuntimeFeature.IsDynamicCodeSupported && DerivedBatch.s_defaultAdd;
    private static bool UsesDefaultBatchRemove => RuntimeFeature.IsDynamicCodeSupported && DerivedBatch.s_defaultRemove;

    private bool MatchesBatch(BufferEntityHost<TEntity, ArrayBuffer<TEntity>> source, scoped ReadOnlySpan<Entity> entities)
        => ReferenceEquals(source, InnerHost) && InnerHost.GetType() == typeof(TInnerHost)
            && ReferenceEquals(source.World, World)
            && !entities.IsEmpty && entities.SequenceEqual(source.EntityHandles)
            && source.EntityHandles.Length == source.Storage.Count && CanMoveAll(source.EntityHandles);

    internal bool TryBatchAdd<TComponent, TBuffer>(
        BufferEntityHost<TEntity, TBuffer> buffer, ReadOnlySpan<Entity> entities, in TComponent initial)
        where TBuffer : notnull, IBuffer<TEntity>
    {
        if (!World.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        if (!RuntimeFeature.IsDynamicCodeSupported || !DerivedBatch.s_canAdd
            || buffer is not BufferEntityHost<TEntity, ArrayBuffer<TEntity>> source || !MatchesBatch(source, entities)
            || !TEntity.IsStandard || EntityIndexer<TEntity, TComponent>.Offset != -1
            || !World.TryGetHost<HList<TComponent, TEntity>, ArrayEntityHost<HList<TComponent, TEntity>>>(out var target)
            || !CanMoveTo(target) || !HasNoAddListeners<TComponent>()) return false;
        MoveAddedRows(source, target, new BatchRows<TEntity>.AddHead<TComponent>(initial));
        return true;
    }

    internal bool TryBatchRemove<TComponent, TBuffer>(
        BufferEntityHost<TEntity, TBuffer> buffer, ReadOnlySpan<Entity> entities, TypeProxy<TComponent> head)
        where TBuffer : notnull, IBuffer<TEntity>
    {
        if (!World.IsOwnerThread) throw new InvalidOperationException(World.NotOwnerMessage);
        if (!RuntimeFeature.IsDynamicCodeSupported || !DerivedBatch.s_canRemove
            || buffer is not BufferEntityHost<TEntity, ArrayBuffer<TEntity>> source || !MatchesBatch(source, entities)) return false;
        var remove = new BatchRemoveHead<TComponent>(this, source);
        TEntity.HandleTailType(head, ref remove);
        return remove.Applied;
    }

    private struct BatchRemoveHead<TComponent>(
        WorldEntityHost<TEntity, TInnerHost> host, BufferEntityHost<TEntity, ArrayBuffer<TEntity>> source)
        : IGenericStructTypeHandler<IHList>
    {
        public bool Applied;

        public void Handle<TTail>()
            where TTail : struct, IHList
        {
            if (!host.World.TryGetHost<TTail, ArrayEntityHost<TTail>>(out var target)
                || typeof(TEntity) != typeof(HList<TComponent, TTail>)
                || !host.CanMoveTo(target)
                || !host.World.Dispatcher.HasNoTypedListeners<WorldEvents.Remove<TComponent>>()) return;
            host.MoveRemovedRows<TComponent, TTail>(source, target);
            Applied = true;
        }
    }
}
