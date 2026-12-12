using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

internal class EntityOwner(IEntityHost host)
{
    public readonly IEntityHost Host = host;
    private readonly EntityDescriptor? _layout;
    private readonly ImmutableArray<nint> _offsets;
    private readonly nint _stride;
    private readonly StrongBox<Array?>? _rows;

    private EntityOwner(IEntityHost host, EntityDescriptor layout, StrongBox<Array?>? rows = null) : this(host)
    {
        _layout = layout;
        _offsets = layout.OffsetSlots;
        _stride = layout.MemorySize;
        _rows = rows;
    }

    public EntityDescriptor Descriptor => _layout ?? Host.Descriptor;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ComponentOffset<TComponent> GetOffset<TComponent>()
    {
        var offsets = _offsets;
        if (offsets.IsDefault) return Host.Descriptor.GetOffset<TComponent>();
        if (!EntityDescriptor.TryGetOffset(offsets, out ComponentOffset<TComponent> offset)) {
            EntityExceptionHelper.ThrowComponentNotFound<TComponent>();
        }
        return offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetOffset<TComponent>(out ComponentOffset<TComponent> offset)
    {
        if (!_offsets.IsDefault) return EntityDescriptor.TryGetOffset(_offsets, out offset);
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
        if (_rows is { } rows && Volatile.Read(ref rows.Value) is { } array) {
            // Only TEntity[] reaches this path. Its length is a row count, even through the byte view.
            var data = Unsafe.As<byte[]>(array);
            var slot = entity.GetStateUnchecked().Slot;
            if ((uint)slot < (uint)data.Length) {
                return ref Unsafe.AddByteOffset(ref MemoryMarshal.GetArrayDataReference(data), slot * _stride);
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
    private static void ThrowRowChanged()
        => throw new InvalidOperationException("The entity changed rows during component access.");

    public static EntityOwner Bind<TEntity, THost>(WorldEntityHost<TEntity, THost> host)
        where TEntity : struct, IHList
        where THost : IEntityHost<TEntity>, new()
    {
        if (host.NativeHost is { } native) return new Native<TEntity>(host, native);
        if (host.ManagedHost is { } managed) return new Managed<TEntity>(host, managed);
        return new(host);
    }

    private sealed class Managed<TEntity>(IEntityHost host, ArrayEntityHost<TEntity> storage)
        : EntityOwner(host, storage.Descriptor, storage.Storage.Retained) where TEntity : struct, IHList
    {
        private readonly ArrayBuffer<TEntity> _buffer = storage.Storage;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected override ref byte BorrowRow(scoped in Entity entity)
            => ref Unsafe.As<TEntity, byte>(ref _buffer.GetRef(entity.GetStateUnchecked().Slot));
    }

    private sealed class Native<TEntity>(IEntityHost host, UnmanagedArrayEntityHost<TEntity> storage)
        : EntityOwner(host, storage.Descriptor) where TEntity : struct, IHList
    {
        protected override ref byte BorrowRow(scoped in Entity entity)
        {
            var slot = entity.GetStateUnchecked().Slot;
            if (storage.GetEntity(slot) != entity) ThrowRowChanged();
            return ref storage.GetByteRef(slot);
        }
    }
}
