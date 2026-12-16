using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Sia;

internal abstract class BufferGrowth
{
    public bool IsGrowingStorage { get; protected set; }
    public abstract IOwner GetOwner();
    public abstract void BeginStorageGrowth();
    public abstract void EndStorageGrowth();

    public interface IOwner
    {
        void CompleteGrowth(Exception? failure);
    }
}

internal sealed class ArrayPoolState(Array array, int elementSize)
{
    public readonly int ElementSize = elementSize;
    public Array? RetainedArray = array;
    public int BorrowCount;
    public int DetachedCapacity;
    public bool ReturnPending;
}

public sealed class ArrayBuffer<T> : IBuffer<T>
{
    public bool IsManaged => true;
    public int Capacity => int.MaxValue;

    internal delegate void RowsHandler<TDestination, TState>(
        scoped Span<T> source, scoped Span<TDestination> target, scoped in TState state)
        where TState : allows ref struct;

    public int Count {
        get;
        set {
            if (value == field) return;
            if (IsReservingRows || _growth is { IsGrowingStorage: true }) {
                throw new InvalidOperationException("Cannot change the buffer count during entity storage growth.");
            }
            if (value > _array.Length) GrowToCount(value);
            else field = value;

            void GrowToCount(int count)
            {
                var activity = _growth;
                var owner = activity?.GetOwner();
                IsReservingRows = true;
                activity?.BeginStorageGrowth();
                Exception? failure = null;
                try {
                    Resize(count);
                    field = count;
                }
                catch (Exception error) {
                    failure = error;
                    throw;
                }
                finally {
                    activity?.EndStorageGrowth();
                    IsReservingRows = false;
                    GC.KeepAlive(owner);
                    owner?.CompleteGrowth(failure);
                }
            }
        }
    }

    private T[] _array;
    private ArrayPoolState? _pool;
    private BufferGrowth? _growth;
    private bool _exposed;

    internal bool IsReservingRows { get; set; }
    internal ArrayPoolState? PoolState => _pool;

    // Only pooled storage can lack a retained array. Retained arrays never return to the pool.
    internal ref readonly Array? RetainedArray => ref _pool is { } pool
        ? ref pool.RetainedArray
        : ref Unsafe.As<T[], Array?>(ref _array);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private T[]? ReadRetainedArray()
    {
        // Read storage first so enabling pooling cannot expose a later rental.
        var array = Volatile.Read(ref _array);
        return Volatile.Read(ref _pool) is { } pool
            ? Unsafe.As<T[]>(Volatile.Read(ref pool.RetainedArray))
            : array;
    }

    public ArrayBuffer(int initialCapacity)
    {
        _array = initialCapacity == 0 ? [] : new T[initialCapacity];
    }

    public ArrayBuffer() : this(0) {}

    internal void EnablePooling(BufferGrowth growth)
    {
        _growth = growth;
        Interlocked.CompareExchange(ref _pool, new(_array, Unsafe.SizeOf<T>()), null);
    }

    internal void DetachHost() => _growth = null;

    internal void MarkExposed()
    {
        if (!Volatile.Read(ref _exposed)) Volatile.Write(ref _exposed, true);
    }

    internal void HandleRows<TDestination, TState>(ArrayBuffer<TDestination> destination,
        scoped in TState state, RowsHandler<TDestination, TState> handler)
        where TState : allows ref struct
    {
        var sourceRows = BorrowRows(out var sourcePool);
        try {
            var targetRows = destination.BorrowRows(out var targetPool);
            try {
                handler(sourceRows, targetRows, in state);
            }
            finally {
                destination.ReleaseRows(targetPool);
            }
        }
        finally {
            ReleaseRows(sourcePool);
        }
    }

    private Span<T> BorrowRows(out ArrayPoolState? pool)
    {
        if (ReadRetainedArray() is { } array) {
            pool = null;
            return array.AsSpan(0, Count);
        }

        pool = _pool!;
        lock (pool) {
            var rows = _array.AsSpan(0, Count);
            pool.BorrowCount++;
            return rows;
        }
    }

    private void ReleaseRows(ArrayPoolState? pool)
    {
        if (pool is null) return;

        T[]? rental = null;
        lock (pool) {
            if (--pool.BorrowCount == 0 && pool.ReturnPending) {
                pool.ReturnPending = false;
                if (Count == 0 && !Volatile.Read(ref _exposed) && pool.RetainedArray is null) {
                    rental = _array;
                    PublishArray(pool, Array.Empty<T>(), retain: false, detachedCapacity: rental.Length);
                }
            }
        }
        if (rental is not null) ReturnArray(rental);
    }

    internal void ClearRows()
    {
        var pool = Volatile.Read(ref _pool);
        if (pool is null) {
            _array.AsSpan(0, Count).Clear();
            Count = 0;
            return;
        }

        T[]? rental = null;
        lock (pool) {
            var rows = _array;
            var canReturn = rows.Length != 0 && !Volatile.Read(ref _exposed) && pool.RetainedArray is null;
            if (canReturn && pool.BorrowCount == 0) {
                Count = 0;
                rental = rows;
                PublishArray(pool, Array.Empty<T>(), retain: false, detachedCapacity: rental.Length);
            }
            else {
                rows.AsSpan(0, canReturn ? rows.Length : Count).Clear();
                Count = 0;
                pool.ReturnPending = canReturn;
            }
        }
        if (rental is not null) ReturnArray(rental);
    }

    private static void ReturnArray(T[] rows)
    {
        try {
            ArrayPool<T>.Shared.Return(rows, clearArray: true);
        }
        catch (OutOfMemoryException) {
        }
    }

    private T[] PublishArray(ArrayPoolState pool, T[] array, bool retain = true, int detachedCapacity = 0)
    {
        pool.DetachedCapacity = detachedCapacity;
        Volatile.Write(ref pool.RetainedArray, retain ? array : null);
        Volatile.Write(ref _array, array);
        return array;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetOwnedRef(int slot) => ref _array[slot];

    internal T ReadRow(int slot)
    {
        if (ReadRetainedArray() is { } array) {
            return array[slot];
        }

        var pool = _pool!;
        lock (pool) {
            if ((uint)slot < (uint)pool.DetachedCapacity) return default!;
            return _array[slot];
        }
    }

    internal int BackingLength => _array.Length;

    private static int CalculateArraySize(int requiredCapacity)
    {
        var powerOfTwo = BitOperations.RoundUpToPowerOf2((uint)requiredCapacity);
        var capacity = (int)Math.Clamp(powerOfTwo, 8u, (uint)Array.MaxLength);
        if (capacity < requiredCapacity) throw new OutOfMemoryException();
        return capacity;
    }

    internal void Resize(int requiredCapacity)
    {
        var capacity = CalculateArraySize(requiredCapacity);
        var pool = Volatile.Read(ref _pool);
        if (pool is null) {
            var resized = _array;
            Array.Resize(ref resized, capacity);
            Volatile.Write(ref _array, resized);
            return;
        }

        if (pool.DetachedCapacity != 0) {
            lock (pool) {
                if (pool.DetachedCapacity != 0) {
                    PublishArray(pool, new T[Math.Max(pool.DetachedCapacity, capacity)]);
                    return;
                }
                if (requiredCapacity <= _array.Length) return;
            }
        }

        var clearOnReturn = RuntimeHelpers.IsReferenceOrContainsReferences<T>();
        T[]? rental = null;
        if (capacity is >= 1_024 and <= 131_072
            && (long)capacity * Unsafe.SizeOf<T>() <= 2 * 1024 * 1024) {
            var candidate = ArrayPool<T>.Shared.Rent(capacity);
            if (candidate.Length == capacity) rental = candidate;
            else ArrayPool<T>.Shared.Return(candidate, clearOnReturn);
        }

        var next = rental ?? new T[capacity];
        T[]? previousRental;
        lock (pool) {
            var previous = _array;
            previous.CopyTo(next, 0);
            if (rental is not null) next.AsSpan(previous.Length).Clear();
            previousRental = previous.Length != 0 && pool.BorrowCount == 0 && pool.RetainedArray is null ? previous : null;
            pool.ReturnPending = false;
            PublishArray(pool, next, retain: rental is null);
        }
        if (previousRental is not null) ArrayPool<T>.Shared.Return(previousRental, clearOnReturn);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T GetRef(int index)
    {
        if (ReadRetainedArray() is { } array) return ref array[index];
        return ref BorrowLocked((long)(uint)index + 1)[index];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T GetRefOrNullRef(int index)
    {
        var array = ReadRetainedArray() ?? BorrowLocked((long)(uint)index + 1);
        return ref (uint)index < (uint)array.Length ? ref array[index] : ref Unsafe.NullRef<T>();
    }

    public Span<T> AsSpan()
    {
        if (ReadRetainedArray() is { } array) return array;
        return BorrowLocked(0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private T[] BorrowLocked(long requiredLength)
    {
        var pool = _pool!;
        lock (pool) {
            if (pool.DetachedCapacity != 0) {
                return requiredLength <= pool.DetachedCapacity
                    ? PublishArray(pool, new T[pool.DetachedCapacity]) : Array.Empty<T>();
            }

            var array = _array;
            if (requiredLength <= array.Length) Volatile.Write(ref pool.RetainedArray, array);
            return array;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose() {}
}
