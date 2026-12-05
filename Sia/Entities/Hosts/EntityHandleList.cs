using System.Buffers;
using System.Collections;
using System.Runtime.CompilerServices;

namespace Sia;

internal sealed class EntityHandleList
{
    private static readonly ArrayPool<Entity> s_pool = ArrayPool<Entity>.Create();

    private Entity[] _items = [];
    private int _version;
    private bool _borrowed;

    internal int Count { get; private set; }
    internal int Capacity => _items.Length;
    private Span<Entity> ActiveItems => _items.AsSpan(0, Count);

    internal Entity this[int index] {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            return _items[index];
        }
        set {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            _items[index] = value;
            _version++;
        }
    }

    internal void EnsureCapacity(int count)
    {
        if (count <= _items.Length) return;
        var items = _items;
        var capacity = items.Length == 0 ? 4 : (int)Math.Min(2L * items.Length, Array.MaxLength);
        var replacement = s_pool.Rent(Math.Max(capacity, count));
        bool borrowed;
        lock (this) {
            items.AsSpan(0, Count).CopyTo(replacement);
            borrowed = _borrowed;
            _items = replacement;
            _borrowed = false;
        }
        if (!borrowed && items.Length != 0) s_pool.Return(items, clearArray: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AddWithinCapacity(Entity entity)
    {
        // The host reserves both handle and component storage before publishing a row.
        _items[Count] = entity;
        Count++;
        _version++;
    }

    internal void AddRangeWithinCapacity(EntityHandleList source)
    {
        var end = checked(Count + source.Count);
        source.AsSpan().CopyTo(_items.AsSpan(Count));
        Count = end;
        _version++;
    }

    internal void RemoveAt(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        var items = _items;
        var remaining = --Count - index;
        if (remaining != 0) items.AsSpan(index + 1, remaining).CopyTo(items.AsSpan(index));
        items[Count] = default;
        _version++;
    }

    internal void Clear()
    {
        ActiveItems.Clear();
        Count = 0;
        _version++;
    }

    // Immediate access by the storage owner does not retain the array.
    internal ReadOnlySpan<Entity> AsSpan() => ActiveItems;

    // An escaping span keeps this backing out of the pool after growth or disposal.
    internal Span<Entity> BorrowSpan()
    {
        lock (this) {
            if (_items.Length != 0) _borrowed = true;
            return ActiveItems;
        }
    }

    internal void Dispose()
    {
        Entity[] items;
        bool borrowed;
        lock (this) {
            items = _items;
            borrowed = _borrowed;
            var count = Count;
            _items = [];
            Count = 0;
            _version++;
            _borrowed = false;
            if (borrowed) {
                items.AsSpan(0, count).Clear();
            }
        }
        if (!borrowed && items.Length != 0) s_pool.Return(items, clearArray: true);
    }

    public Enumerator GetEnumerator() => new(this);

    public struct Enumerator(EntityHandleList owner) : IEnumerator<Entity>
    {
        private readonly int _version = owner._version;
        private int _index;

        public Entity Current { readonly get; private set; }
        readonly object IEnumerator.Current => _index == 0 || _index == owner.Count + 1
            ? throw new InvalidOperationException("The enumerator does not have a current entity.")
            : Current;

        public bool MoveNext()
        {
            if (_version != owner._version) throw new InvalidOperationException("The entity collection changed.");
            if ((uint)_index < (uint)owner.Count) {
                Current = owner._items[_index++];
                return true;
            }
            _index = owner.Count + 1;
            Current = default;
            return false;
        }

        void IEnumerator.Reset()
        {
            if (_version != owner._version) throw new InvalidOperationException("The entity collection changed.");
            _index = 0;
            Current = default;
        }

        public readonly void Dispose() {}
    }
}
