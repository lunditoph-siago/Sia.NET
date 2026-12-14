using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

internal class EntityOwner(IEntityHost host, EntityDescriptor? descriptor = null, ArrayPoolState? pool = null)
{
    public readonly IEntityHost Host = host;

    private readonly EntityDescriptor? _descriptor = descriptor;
    private readonly ImmutableArray<nint> _offsetSlots = descriptor?.OffsetSlots ?? default;
    private readonly ArrayPoolState? _pool = pool;

    public EntityDescriptor Descriptor => _descriptor ?? Host.Descriptor;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ComponentOffset<TComponent> GetOffset<TComponent>()
    {
        var slots = _offsetSlots;
        if (slots.IsDefault) return Host.Descriptor.GetOffset<TComponent>();
        if (!EntityDescriptor.TryGetOffset(slots, out ComponentOffset<TComponent> offset)) {
            EntityExceptionHelper.ThrowComponentNotFound<TComponent>();
        }
        return offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetOffset<TComponent>(out ComponentOffset<TComponent> offset)
    {
        if (!_offsetSlots.IsDefault) return EntityDescriptor.TryGetOffset(_offsetSlots, out offset);
        return TryGetHostOffset(Host, out offset);

        static bool TryGetHostOffset(IEntityHost host, out ComponentOffset<TComponent> offset)
        {
            try {
                return host.Descriptor.TryGetOffset(out offset);
            }
            catch {
                offset = -1;
                return false;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref byte GetByteRef(scoped in Entity entity)
    {
        if (_pool is { } pool && Volatile.Read(ref pool.RetainedArray) is { } array) {
            // TEntity[] keeps its row count through the byte view.
            var rows = Unsafe.As<byte[]>(array);
            var slot = entity.GetStateUnchecked().Slot;
            if ((uint)slot < (uint)rows.Length) {
                ref var first = ref MemoryMarshal.GetArrayDataReference(rows);
                return ref Unsafe.AddByteOffset(ref first, (nint)slot * pool.ElementSize);
            }
        }
        return ref BorrowRow(in entity);
    }

    protected virtual ref byte BorrowRow(scoped in Entity entity)
    {
        // A custom host can move or release the entity during any of these calls.
        var state = entity.GetState();
        if (!ReferenceEquals(state.Owner, this)) {
            throw new InvalidOperationException("The entity changed hosts during component access.");
        }
        var host = Host;
        var slot = state.Slot;
        var version = host.Version;
        if (host.GetEntity(slot) != entity || !IsCurrent(in entity)) ThrowRowChanged();
        ref var byteRef = ref host.GetByteRef(slot);
        if (!IsCurrent(in entity)) ThrowRowChanged();
        return ref byteRef;

        bool IsCurrent(scoped in Entity current)
            => host.Version == version && state.Slot == slot && ReferenceEquals(current.Owner, this);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private protected static void ThrowRowChanged()
        => throw new InvalidOperationException("The entity changed rows during component access.");
}

internal class WorldEntityOwner(IWorldEntityHost host, EntityDescriptor? descriptor = null, ArrayPoolState? pool = null)
    : EntityOwner(host, descriptor, pool)
{
    private volatile IEntityIndex[]? _indexes;

    public bool HasIndexes => _indexes is not null;
    public ReadOnlySpan<IEntityIndex> Indexes => _indexes;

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
        if (_indexes is { } indexes) default(IndexChanges).Publish<TOperation>(entity, indexes);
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
