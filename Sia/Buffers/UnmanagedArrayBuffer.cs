using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

public sealed unsafe class UnmanagedArrayBuffer<T> : IBuffer<T>
{
    private void* _memory;
    private int _allocatedLength;
    private int _count;

    public bool IsManaged => false;
    public int Capacity => int.MaxValue;
    internal bool IsReservingRows { get; set; }

    public int Count {
        get => _count;
        set {
            if (value == _count) return;
            if (IsReservingRows) ThrowRowsReserved();
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            if (value > _allocatedLength) Grow(value);
            _count = value;
        }
    }

    public UnmanagedArrayBuffer(int initialCapacity)
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>()) {
            throw new NotSupportedException("Unmanaged storage requires elements without managed references.");
        }
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
        if (initialCapacity != 0) {
            _memory = NativeMemory.Alloc((nuint)initialCapacity, (nuint)Unsafe.SizeOf<T>());
        }
        _allocatedLength = initialCapacity;
    }

    public UnmanagedArrayBuffer() : this(0) {}

    private void Grow(int count)
    {
        ObjectDisposedException.ThrowIf(_allocatedLength < 0, this);
        var powerOfTwo = BitOperations.RoundUpToPowerOf2((uint)count);
        var length = (int)Math.Clamp(powerOfTwo, 8u, (uint)int.MaxValue);
        var bytes = checked((nuint)length * (nuint)Unsafe.SizeOf<T>());
        _memory = NativeMemory.Realloc(_memory, bytes);
        _allocatedLength = length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowRowsReserved()
        => throw new InvalidOperationException("Cannot modify the buffer during entity storage growth.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T GetRef(int index) => ref AsSpan()[index];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T GetRefOrNullRef(int index)
    {
        var span = AsSpan();
        return ref (uint)index < (uint)span.Length ? ref span[index] : ref Unsafe.NullRef<T>();
    }

    public Span<T> AsSpan() => MemoryMarshal.CreateSpan(ref Unsafe.AsRef<T>(_memory), Count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
        if (IsReservingRows) ThrowRowsReserved();
        NativeMemory.Free(_memory);
        _memory = null;
        _allocatedLength = -1;
        _count = 0;
    }
}
