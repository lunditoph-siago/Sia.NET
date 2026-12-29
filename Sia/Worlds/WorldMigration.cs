using System.Runtime.CompilerServices;

namespace Sia;

internal static class WorldMigration<TEntity, TBuffer>
    where TEntity : struct, IHList
    where TBuffer : notnull, IBuffer<TEntity>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Move<T>(BufferEntityHost<TEntity, TBuffer> rows, Entity entity, EntityState state, in T data)
        where T : struct, IHList
    {
        if (RuntimeFeature.IsDynamicCodeSupported && typeof(T) != typeof(TEntity)) {
            if (typeof(TBuffer) == typeof(ArrayBuffer<TEntity>)
                && state.Host is WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> managed
                && ReferenceEquals(rows, managed.ManagedHost) && ReferenceEquals(rows.World, managed.World)
                && managed.World.TryGetHost<T, ArrayEntityHost<T>>(out var managedTarget)
                && managedTarget.ManagedHost is { } array) {
                Transfer(rows, managed, managedTarget, array, entity, state, data);
                return;
            }
            if (typeof(TBuffer) == typeof(UnmanagedArrayBuffer<TEntity>)
                && state.Host is WorldEntityHost<TEntity, UnmanagedArrayEntityHost<TEntity>> native
                && ReferenceEquals(rows, native.NativeHost) && ReferenceEquals(rows.World, native.World)
                && native.World.TryGetHost<T, UnmanagedArrayEntityHost<T>>(out var nativeTarget)
                && nativeTarget.NativeHost is { } buffer) {
                Transfer(rows, native, nativeTarget, buffer, entity, state, data);
                return;
            }
        }
        MoveViaSibling(rows, entity, data);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transfer<TDestination, TStorage, TSourceHost, TTargetHost>(
        BufferEntityHost<TEntity, TBuffer> rows, WorldEntityHost<TEntity, TSourceHost> source,
        WorldEntityHost<TDestination, TTargetHost> target,
        BufferEntityHost<TDestination, TStorage> destination, Entity entity, EntityState state, in TDestination data)
        where TDestination : struct, IHList
        where TStorage : notnull, IBuffer<TDestination>
        where TSourceHost : notnull, IEntityHost<TEntity>, new()
        where TTargetHost : notnull, IEntityHost<TDestination>, new()
    {
        target.ValidateDestination(source.World, destination.IsClosed);
        if (source.Owner.HasMoveOutObservers || target.Owner.HasMoveInObservers
            || !destination.HasRowCapacity(checked(destination.Storage.Count + 1))) {
            MoveWithCallbacks(rows, source, target, destination, entity, state, data);
            return;
        }
        destination.ThrowIfGrowingRows();
        rows.MoveRow(destination, target.Owner, entity, state, data);
    }

    private static void MoveWithCallbacks<TDestination, TStorage, TSourceHost, TTargetHost>(
        BufferEntityHost<TEntity, TBuffer> rows, WorldEntityHost<TEntity, TSourceHost> source,
        WorldEntityHost<TDestination, TTargetHost> target,
        BufferEntityHost<TDestination, TStorage> destination, Entity entity, EntityState state, in TDestination data)
        where TDestination : struct, IHList
        where TStorage : notnull, IBuffer<TDestination>
        where TSourceHost : notnull, IEntityHost<TEntity>, new()
        where TTargetHost : notnull, IEntityHost<TDestination>, new()
    {
        var world = source.World;
        state.NotifyingMigration = true;
        world.BeginHostCallback();
        Exception? failure = null;
        IndexChanges changes = default;
        try {
            if (source.Owner.HasMoveOutObservers) {
                source.Owner.PrepareMove(entity, state, target, ref changes);
                target.ValidateDestination(world, destination.IsClosed);
                rows.ValidateRow(in entity);
            }
            destination.EnsureRowCapacity(checked(destination.Storage.Count + 1));
            rows.MoveRow(destination, target.Owner, entity, state, data);
            target.Owner.PublishMove(entity, source, changes);
        }
        catch (Exception error) {
            failure = error;
            throw;
        }
        finally {
            changes.Dispose();
            if (entity.References(state)) state.NotifyingMigration = false;
            world.EndHostCallback(failure);
        }
    }

    internal static void MoveViaSibling<T>(BufferEntityHost<TEntity, TBuffer> rows, Entity entity, in T data)
        where T : struct, IHList
    {
        var state = rows.ValidateRow(entity);
        state.EnsureCanMigrate();
        var host = state.Host!;
        var world = host.World;
        world?.BeginHostOperation();
        Exception? operationFailure = null;
        try {
            IEntityHost<T> sibling;
            state.NotifyingMigration = true;
            world?.BeginHostCallback();
            try {
                using var move = state.BeginMove(entity);
                sibling = host.GetSiblingHost<T>();
            }
            finally {
                state.NotifyingMigration = false;
                world?.EndHostCallback(null);
            }
            host.MoveOut(entity, sibling);
            sibling.MoveIn(entity, data, host);
        }
        catch (Exception error) {
            operationFailure = error;
            throw;
        }
        finally {
            world?.EndHostOperation(operationFailure);
        }
    }
}
