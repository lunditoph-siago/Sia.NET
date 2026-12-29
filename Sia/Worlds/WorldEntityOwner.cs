using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Sia;

internal class WorldEntityOwner(IWorldEntityHost host, EntityDescriptor? descriptor = null, ArrayPoolState? pool = null)
    : EntityOwner(host, descriptor, pool)
{
    private volatile IEntityIndex[]? _indexes;

    public bool HasIndexes => _indexes is not null;
    public ReadOnlySpan<IEntityIndex> Indexes => _indexes;

    internal EntityMigrationHandler? MovedOut;
    internal EntityMigrationHandler? MovedIn;

    internal bool HasMoveOutObservers => HasIndexes || Volatile.Read(ref MovedOut) is not null;
    internal bool HasMoveInObservers => HasIndexes || Volatile.Read(ref MovedIn) is not null;

    internal void PrepareMove(Entity entity, EntityState state, IReactiveEntityHost destination, ref IndexChanges changes)
    {
        if (Volatile.Read(ref MovedOut) is { } observer) {
            using var move = state.BeginMove(entity);
            observer(entity, destination);
            if (!entity.References(state) || !ReferenceEquals(state.Host, Host)) {
                throw new InvalidOperationException("Entity changed its host during its migration callback.");
            }
        }
        if (Indexes is { IsEmpty: false } indexes) changes.Prepare(entity, destination, indexes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void PublishMove(Entity entity, IReactiveEntityHost source, scoped in IndexChanges changes)
    {
        changes.PublishMove(entity, Indexes, source);
        Volatile.Read(ref MovedIn)?.Invoke(entity, source);
    }

    public void AttachIndex(World world, IEntityIndex index,
        scoped ref EntityHandler? created, scoped ref EntityHandler? released)
    {
        lock (world.HostState) {
            if (_indexes is { } current) {
                _indexes = [.. current, index];
            }
            else {
                _indexes = [index];
                ImmutableInterlocked.Update(ref created,
                    static (handlers, first) => first + handlers, (EntityHandler)PublishIndexChanges<IndexChanges.Add>);
                ImmutableInterlocked.Update(ref released,
                    static (handlers, first) => first + handlers, (EntityHandler)PublishIndexChanges<IndexChanges.Release>);
            }
            world.InvalidateBatchObservers();
        }
    }

    public void DetachIndex(World world, IEntityIndex index,
        scoped ref EntityHandler? created, scoped ref EntityHandler? released)
    {
        lock (world.HostState) {
            if (_indexes is not { } current) return;
            var position = Array.IndexOf(current, index);
            if (position < 0) return;
            if (current.Length == 1) {
                ImmutableInterlocked.Update(ref created,
                    static (handlers, first) => handlers - first, (EntityHandler)PublishIndexChanges<IndexChanges.Add>);
                ImmutableInterlocked.Update(ref released,
                    static (handlers, first) => handlers - first, (EntityHandler)PublishIndexChanges<IndexChanges.Release>);
                _indexes = null;
            }
            else {
                _indexes = [.. current.AsSpan(0, position), .. current.AsSpan(position + 1)];
            }
            world.InvalidateBatchObservers();
        }
    }

    private void PublishIndexChanges<TOperation>(Entity entity)
        where TOperation : struct, IndexChanges.IOperation
    {
        if (_indexes is { } indexes) IndexChanges.Publish<TOperation>(entity, indexes);
    }

    public static WorldEntityOwner Bind<TEntity, THost>(WorldEntityHost<TEntity, THost> host)
        where TEntity : struct, IHList
        where THost : notnull, IEntityHost<TEntity>, new()
    {
        if (host.NativeHost is { } native) return new Native<TEntity>(host, native);
        if (host.ManagedHost is { } managed) return new Managed<TEntity>(host, managed.Storage);
        return new(host);
    }

    private sealed class Managed<TEntity>(IWorldEntityHost host, ArrayBuffer<TEntity> buffer)
        : WorldEntityOwner(host, host.Descriptor, buffer.PoolState) where TEntity : struct, IHList
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected override ref byte BorrowRow(scoped in Entity entity)
            => ref Unsafe.As<TEntity, byte>(ref buffer.GetRef(entity.GetStateUnchecked().Slot));
    }

    private sealed class Native<TEntity>(IWorldEntityHost host, UnmanagedArrayEntityHost<TEntity> storage)
        : WorldEntityOwner(host, storage.Descriptor) where TEntity : struct, IHList
    {
        protected override ref byte BorrowRow(scoped in Entity entity)
        {
            var slot = entity.GetStateUnchecked().Slot;
            if (storage.GetEntity(slot) != entity) ThrowRowChanged();
            return ref storage.GetByteRef(slot);
        }
    }
}
