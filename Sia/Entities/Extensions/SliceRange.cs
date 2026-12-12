using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Sia.EntityExtensionsCommon;

namespace Sia;

internal readonly struct SliceRange(IEntityHost host, int from, int to)
{
    private const int MinimumManagedSliceLength = 64;
    private readonly EntityDescriptor _descriptor = host.Descriptor;

    internal interface IRows
    {
        void Bind(EntityDescriptor descriptor);
        void Handle(ref byte row);
    }

    // Only the synchronous query overload borrows the caller's mutable handler.
    public static void VisitAll<TRows>(IEntityQuery query, TRows rows)
        where TRows : struct, IRows, allows ref struct
    {
        var hosts = query.Hosts;
        var hostCount = hosts.Count;
        for (var i = 0; i < hostCount; i++) {
            var host = hosts[i];
            var count = host.Count;
            if (count == 0) continue;

            HostVersionGuard version = default;
            version.Capture(host);
            new SliceRange(host, 0, count).Visit(rows);
            version.Check(host);
        }
    }

    public void Visit<TRows>(TRows rows)
        where TRows : struct, IRows, allows ref struct
    {
        var end = to;
        if (from == end) return;

        rows.Bind(_descriptor);
        var size = _descriptor.MemorySize;
        if (host.TryGetSequentialBytes(out var bytes)) {
            ref var cursor = ref Unsafe.AddByteOffset(ref MemoryMarshal.GetReference(bytes), (nint)from * size);
            for (var i = from; i < end; i++) {
                rows.Handle(ref cursor);
                cursor = ref Unsafe.AddByteOffset(ref cursor, size);
            }
            GuardSequentialBytes(host, bytes);
        }
        else if (end - from < MinimumManagedSliceLength) {
            VisitSlots(host, from, end, rows);
        }
        else {
            var visitor = new ManagedVisitor<TRows>(host, from, end, rows);
            _descriptor.HandleType(ref visitor);
        }
    }

    private static void VisitSlots<TRows>(IEntityHost host, int from, int to, TRows rows)
        where TRows : struct, IRows, allows ref struct
    {
        for (var i = from; i < to; i++) {
            rows.Handle(ref host.GetByteRef(i));
        }
    }

    private ref struct ManagedVisitor<TRows>(IEntityHost host, int from, int to, TRows rows)
        : IGenericStructTypeHandler<IHList> where TRows : struct, IRows, allows ref struct
    {
        private readonly TRows _rows = rows;

        public void Handle<TEntity>() where TEntity : struct, IHList
        {
            if (BufferEntityHost<TEntity, ArrayBuffer<TEntity>>.GetManagedSliceBuffer(host) is not { } buffer) {
                VisitSlots(host, from, to, _rows);
                return;
            }

            // Keep the offsets local to this loop. ByRef still aliases the caller's handler.
            var target = _rows;
            var end = to;
            for (var i = from; i < end; i++) {
                target.Handle(ref Unsafe.As<TEntity, byte>(ref buffer.GetRef(i)));
            }
        }
    }
}
