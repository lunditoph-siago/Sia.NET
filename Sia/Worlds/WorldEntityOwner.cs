using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Sia;

internal interface IEntityRemovalObserver
{
    void Restore(Entity entity, IReactiveEntityHost? destination, Delegate notification);
}

internal class WorldEntityOwner(IWorldEntityHost host, EntityDescriptor? descriptor = null, ArrayPoolState? pool = null)
    : EntityOwner(host, descriptor, pool)
{
    private sealed class CreationFrame
    {
        public Entity Entity;
        public Delegate.InvocationListEnumerator<EntityHandler> Remaining;
        public CreationFrame? Nested;
    }

    [ThreadStatic] private static CreationFrame? s_creation;

    private volatile IEntityIndex[]? _indexes;

    public bool HasIndexes => _indexes is not null;
    public ReadOnlySpan<IEntityIndex> Indexes => _indexes;

    public EntityMigrationHandler? MovedOut;
    public EntityMigrationHandler? MovedIn;

    public bool HasMoveOutObservers => HasIndexes || Volatile.Read(ref MovedOut) is not null;
    public bool HasMoveInObservers => HasIndexes || Volatile.Read(ref MovedIn) is not null;

    public static void NotifyCreated(Entity entity, EntityHandler observers)
    {
        var creation = s_creation ??= new();
        while (creation.Entity != default) creation = creation.Nested ??= new();
        creation.Entity = entity;
        creation.Remaining = Delegate.EnumerateInvocationList(observers);
        var result = Outcome<Exception>.Success;
        try {
            while (creation.Remaining.MoveNext()) {
                try {
                    creation.Remaining.Current(entity);
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }
        }
        finally {
            creation.Entity = default;
            creation.Remaining = default;
        }
        result.ThrowIfFailed();
    }

    public static bool IsCreationPending(Entity entity, IEntityRemovalObserver subscription)
    {
        for (var creation = s_creation; creation != null && creation.Entity != default; creation = creation.Nested) {
            if (creation.Entity != entity) continue;
            var remaining = creation.Remaining;
            while (remaining.MoveNext()) {
                if (remaining.Current.Target == subscription) return true;
            }
            break;
        }
        return false;
    }

    public void PrepareMove(Entity entity, EntityState state, IReactiveEntityHost destination, ref IndexChanges changes)
    {
        if (Volatile.Read(ref MovedOut) is { } observers) {
            using var move = state.BeginMove(entity);
            changes.NotifyMoveOut(entity, destination, observers, ref MovedOut);
            if (!entity.References(state) || !ReferenceEquals(state.Host, Host)) {
                throw new InvalidOperationException("Entity changed its host during its migration callback.");
            }
        }
        if (Indexes is { IsEmpty: false } indexes) changes.Prepare(entity, destination, indexes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PublishMove(Entity entity, IReactiveEntityHost source, scoped in IndexChanges changes)
    {
        var observers = Volatile.Read(ref MovedIn);
        if (observers == null) {
            changes.PublishMove(entity, Indexes, source);
            return;
        }
        var result = Outcome<Exception>.Success;
        try {
            changes.PublishMove(entity, Indexes, source);
        }
        catch (Exception error) {
            result = Outcome<Exception>.Failure(error);
        }
        if (result.IsSuccess && observers is { HasSingleTarget: true }) {
            observers(entity, source);
            return;
        }
        foreach (var observer in Delegate.EnumerateInvocationList(observers)) {
            result = result.Attempt((observer, entity, source),
                static (in item) => item.observer(item.entity, item.source));
        }
        result.ThrowIfFailed();
    }

    public static Outcome<Exception> RestoreMembership<THandler>(THandler? handlers,
        Entity entity, IReactiveEntityHost? destination, Outcome<Exception> result, int notified = int.MaxValue)
        where THandler : Delegate
    {
        foreach (var handler in Delegate.EnumerateInvocationList(handlers)) {
            if (notified-- == 0) break;
            if (handler.Target is IEntityRemovalObserver observer) {
                result = result.Attempt((observer, entity, destination, handler),
                    static (in item) => item.observer.Restore(item.entity, item.destination, item.handler));
            }
        }
        return result;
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
                if (Host is IEntityRowSource { FixedRows: not null }) {
                    ImmutableInterlocked.Update(ref released,
                        static (handlers, first) => first + handlers, (EntityHandler)PublishIndexChanges<IndexChanges.Release>);
                }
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
                if (Host is IEntityRowSource { FixedRows: not null }) {
                    ImmutableInterlocked.Update(ref released,
                        static (handlers, first) => handlers - first, (EntityHandler)PublishIndexChanges<IndexChanges.Release>);
                }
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
