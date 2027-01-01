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
            var host = state.Host;
            if (host is WorldEntityHost<TEntity, ArrayEntityHost<TEntity>> managed
                && ReferenceEquals(rows, managed.ManagedHost) && ReferenceEquals(rows.World, managed.World)
                && managed.World.TryGetHost<T, ArrayEntityHost<T>>(out var managedTarget)
                && managedTarget.ManagedHost is { } array) {
                Transfer(rows, managed, managedTarget, array, entity, state, data);
                return;
            }
            if (host is WorldEntityHost<TEntity, UnmanagedArrayEntityHost<TEntity>> native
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
            || !destination.TryReserveRowWithinCapacity(out var slot)) {
            MoveWithCallbacks(rows, source, target, destination, entity, state, data);
            return;
        }
        rows.MoveRow(destination, target.Owner, slot, entity, state, data);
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
            var outgoing = source.Owner.Indexes;
            var incoming = target.Owner.Indexes;
            if (Volatile.Read(ref source.Owner.MovedOut) == null && Volatile.Read(ref target.Owner.MovedIn) == null
                && outgoing.Length <= 1 && incoming.Length <= 1
                && (outgoing.IsEmpty || incoming.IsEmpty || outgoing[0] == incoming[0])
                && destination.TryReserveRowWithinCapacity(out var reserved)) {
                rows.MoveRow(destination, target.Owner, reserved, entity, state, data);
                if (outgoing.Length != incoming.Length) {
                    var change = outgoing.IsEmpty
                        ? incoming[0].Add(entity, source, defer: false)
                        : outgoing[0].Remove(entity, target, defer: false);
                    change.Publish(entity);
                }
                return;
            }

            if (source.Owner.HasMoveOutObservers) {
                source.Owner.PrepareMove(entity, state, target, ref changes);
                target.ValidateDestination(world, destination.IsClosed);
                rows.ValidateRow(in entity);
            }
            var slot = destination.ReserveRow();
            rows.MoveRow(destination, target.Owner, slot, entity, state, data);
            target.Owner.PublishMove(entity, source, changes);
        }
        catch (Exception error) {
            failure = error;
            if (entity.Owner == source.Owner) changes.RestoreMove(entity, target, error);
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
        if (state.IsTransitioning) EntityState.ThrowCannotMigrate();
        var owner = state.Owner!;
        var host = owner.Host;
        var world = host.World;
        world?.BeginHostCallback();
        Exception? operationFailure = null;
        try {
            IEntityHost<T> sibling;
            state.NotifyingMigration = true;
            try {
                using var move = state.BeginMove(entity);
                sibling = host.GetSiblingHost<T>();
            }
            finally {
                state.NotifyingMigration = false;
            }
            var slot = rows.ValidateRow(entity).Slot;
            var original = rows.ReadRow(slot);
            try {
                host.MoveOut(entity, sibling);
                sibling.MoveIn(entity, data, host);
            }
            catch (Exception error) when (state.Move == EntityState.MoveStatus.MovedOut && entity.Owner == owner) {
                using var pending = world?.TakeIndexes(entity) ?? default;
                try {
                    rows.RestoreRow(entity, owner, slot, original);
                }
                catch (Exception rollback) {
                    throw new AggregateException(error, rollback);
                }
                pending.RestoreMove(entity, sibling, error);
                throw;
            }
        }
        catch (Exception error) {
            operationFailure = error;
            throw;
        }
        finally {
            world?.EndHostCallback(operationFailure);
        }
    }
}
