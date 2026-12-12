using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Sia;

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
            if (IsReservingRows || _hostActivity is { IsGrowingStorage: true }) {
                throw new InvalidOperationException("Cannot change the buffer count during entity storage growth.");
            }
            if (value > _array.Length) GrowToCount(value);
            else field = value;

            void GrowToCount(int count)
            {
                var activity = _hostActivity;
                var world = activity?.GetWorld();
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
                    GC.KeepAlive(world);
                    world?.FlushHostReleases(failure);
                }
            }
        }
    }

    private T[] _array;
    private object? _poolLock;
    private World.HostActivity? _hostActivity;
    internal bool IsReservingRows { get; set; }

    // Only pooled storage can lack a retained array. Retained arrays never return to the pool.
    internal readonly StrongBox<Array?> Retained = new();
    private ref T[]? RetainedRows => ref Unsafe.As<Array?, T[]?>(ref Retained.Value);
    internal ref readonly Array? RetainedArray => ref Retained.Value;
    private bool _exposed;
    private int _rowBorrows;
    private int _detachedCapacity;
    private bool _returnPending;

    public ArrayBuffer(int initialCapacity)
    {
        _array = initialCapacity == 0 ? [] : new T[initialCapacity];
        RetainedRows = _array;
    }

    public ArrayBuffer() : this(0) {}

    internal void EnablePooling(World world)
    {
        var activity = world.HostState;
        activity.AttachWorld(world);
        _hostActivity = activity;
        Interlocked.CompareExchange(ref _poolLock, Retained, null);
    }

    internal void DetachHost() => _hostActivity = null;

    internal void MarkExposed()
    {
        if (!Volatile.Read(ref _exposed)) Volatile.Write(ref _exposed, true);
    }

    internal void HandleRows<TDestination, TState>(ArrayBuffer<TDestination> destination,
        scoped in TState state, RowsHandler<TDestination, TState> handler)
        where TState : allows ref struct
    {
        var sourceRows = BorrowRows(out var sourceLock);
        try {
            var targetRows = destination.BorrowRows(out var targetLock);
            try {
                handler(sourceRows, targetRows, in state);
            }
            finally {
                destination.ReleaseRows(targetLock);
            }
        }
        finally {
            ReleaseRows(sourceLock);
        }
    }

    private Span<T> BorrowRows(out object? poolLock)
    {
        if (Volatile.Read(ref RetainedRows) is { } array) {
            poolLock = null;
            return array.AsSpan(0, Count);
        }

        poolLock = _poolLock!;
        lock (poolLock) {
            var rows = _array.AsSpan(0, Count);
            _rowBorrows++;
            return rows;
        }
    }

    private void ReleaseRows(object? poolLock)
    {
        if (poolLock is null) return;

        T[]? rental = null;
        lock (poolLock) {
            if (--_rowBorrows == 0 && _returnPending) {
                _returnPending = false;
                if (Count == 0 && !Volatile.Read(ref _exposed) && RetainedRows is null) {
                    rental = _array;
                    PublishArray(Array.Empty<T>(), retain: false, detachedCapacity: rental.Length);
                }
            }
        }
        if (rental is not null) ReturnArray(rental);
    }

    internal void ClearRows()
    {
        var poolLock = Volatile.Read(ref _poolLock);
        if (poolLock is null) {
            _array.AsSpan(0, Count).Clear();
            Count = 0;
            return;
        }

        T[]? rental = null;
        lock (poolLock) {
            var rows = _array;
            var canReturn = rows.Length != 0 && !Volatile.Read(ref _exposed) && RetainedRows is null;
            if (canReturn && _rowBorrows == 0) {
                Count = 0;
                rental = rows;
                PublishArray(Array.Empty<T>(), retain: false, detachedCapacity: rental.Length);
            }
            else {
                rows.AsSpan(0, canReturn ? rows.Length : Count).Clear();
                Count = 0;
                _returnPending = canReturn;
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

    private T[] PublishArray(T[] array, bool retain = true, int detachedCapacity = 0)
    {
        _detachedCapacity = detachedCapacity;
        Volatile.Write(ref RetainedRows, retain ? array : null);
        Volatile.Write(ref _array, array);
        return array;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetOwnedRef(int slot) => ref _array[slot];

    internal T ReadRow(int slot)
    {
        if (Volatile.Read(ref RetainedRows) is { } array) {
            return array[slot];
        }

        lock (_poolLock!) {
            if ((uint)slot < (uint)_detachedCapacity) return default!;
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
        var poolLock = Volatile.Read(ref _poolLock);
        if (poolLock is null) {
            var resized = _array;
            Array.Resize(ref resized, capacity);
            PublishArray(resized);
            return;
        }

        if (_detachedCapacity != 0) {
            lock (poolLock) {
                if (_detachedCapacity != 0) {
                    PublishArray(new T[Math.Max(_detachedCapacity, capacity)]);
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
        lock (poolLock) {
            var previous = _array;
            previous.CopyTo(next, 0);
            if (rental is not null) next.AsSpan(previous.Length).Clear();
            previousRental = previous.Length != 0 && _rowBorrows == 0 && RetainedRows is null ? previous : null;
            _returnPending = false;
            PublishArray(next, retain: rental is null);
        }
        if (previousRental is not null) ArrayPool<T>.Shared.Return(previousRental, clearOnReturn);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T GetRef(int index)
    {
        if (Volatile.Read(ref RetainedRows) is { } array) return ref array[index];
        return ref BorrowLocked((long)(uint)index + 1)[index];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T GetRefOrNullRef(int index)
    {
        var array = Volatile.Read(ref RetainedRows) ?? BorrowLocked((long)(uint)index + 1);
        return ref (uint)index < (uint)array.Length ? ref array[index] : ref Unsafe.NullRef<T>();
    }

    public Span<T> AsSpan()
    {
        if (Volatile.Read(ref RetainedRows) is { } array) return array;
        return BorrowLocked(0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private T[] BorrowLocked(long requiredLength)
    {
        lock (_poolLock!) {
            if (_detachedCapacity != 0) {
                return requiredLength <= _detachedCapacity
                    ? PublishArray(new T[_detachedCapacity]) : Array.Empty<T>();
            }

            var array = _array;
            if (requiredLength <= array.Length) Volatile.Write(ref RetainedRows, array);
            return array;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose() {}
}
