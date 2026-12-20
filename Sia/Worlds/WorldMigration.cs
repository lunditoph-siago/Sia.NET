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
                && state.Host is WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> { ManagedHost: { } managedSource } managed
                && ReferenceEquals(rows, managedSource) && ReferenceEquals(rows.World, managed.World)
                && managed.World.TryGetHost<T, ArrayEntityHost<T>>(out var managedTarget)
                && managedTarget.ManagedHost is { } array
                && ReferenceEquals(array.World, managed.World)) {
                managedTarget.ValidateDestination(managed.World, array.IsClosed);
                Transfer(rows, managed.World, managed.Owner, managedTarget.Owner, array, entity, state, data);
                return;
            }
            if (typeof(TBuffer) == typeof(UnmanagedArrayBuffer<TEntity>)
                && state.Host is WorldEntityHost<TEntity, UnmanagedArrayEntityHost<TEntity>> { NativeHost: { } nativeSource } native
                && ReferenceEquals(rows, nativeSource) && ReferenceEquals(rows.World, native.World)
                && native.World.TryGetHost<T, UnmanagedArrayEntityHost<T>>(out var nativeTarget)
                && nativeTarget.NativeHost is { } buffer
                && ReferenceEquals(buffer.World, native.World)) {
                nativeTarget.ValidateDestination(native.World, buffer.IsClosed);
                Transfer(rows, native.World, native.Owner, nativeTarget.Owner, buffer, entity, state, data);
                return;
            }
        }
        MoveViaSibling(rows, entity, data);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transfer<TDestination, TStorage>(
        BufferEntityHost<TEntity, TBuffer> rows, World world, WorldEntityOwner source, WorldEntityOwner target,
        BufferEntityHost<TDestination, TStorage> destination, Entity entity, EntityState state, in TDestination data)
        where TDestination : struct, IHList
        where TStorage : notnull, IBuffer<TDestination>
    {
        if (source.HasMoveOutObservers || target.HasMoveInObservers
            || !destination.HasRowCapacity(checked(destination.Storage.Count + 1))) {
            MoveWithCallbacks(rows, world, source, target, destination, entity, state, data);
            return;
        }
        destination.ThrowIfGrowingRows();
        rows.MoveRow(destination, target, entity, state, data);
    }

    private static void MoveWithCallbacks<TDestination, TStorage>(
        BufferEntityHost<TEntity, TBuffer> rows, World world, WorldEntityOwner source, WorldEntityOwner target,
        BufferEntityHost<TDestination, TStorage> destination, Entity entity, EntityState state, in TDestination data)
        where TDestination : struct, IHList
        where TStorage : notnull, IBuffer<TDestination>
    {
        state.NotifyingMigration = true;
        world.BeginHostCallback();
        Exception? failure = null;
        IndexChanges changes = default;
        try {
            if (source.HasMoveOutObservers) {
                source.PrepareMove(entity, state, (IWorldEntityHost)target.Host, ref changes);
                ObjectDisposedException.ThrowIf(target.Host.IsClosed, target.Host);
                if (!ReferenceEquals(destination.World, world)) {
                    throw new InvalidOperationException("Migration destination belongs to another world.");
                }
                rows.ValidateRow(in entity);
            }
            destination.EnsureRowCapacity(checked(destination.Storage.Count + 1));
            rows.MoveRow(destination, target, entity, state, data);
            target.PublishMove(entity, (IWorldEntityHost)source.Host, changes);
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
