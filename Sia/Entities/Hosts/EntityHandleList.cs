using System.Buffers;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Sia;

internal sealed class EntityHandleList
{
    private static readonly ArrayPool<Entity> s_pool = ArrayPool<Entity>.Create();

    private Entity[] _items = [];
    private int _version;
    private bool _borrowed;

    public int Count { get; private set; }
    public int Capacity => _items.Length;
    private Span<Entity> ActiveItems => _items.AsSpan(0, Count);

    public Entity this[int index] {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            return _items[index];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsAt(int index, scoped in Entity entity)
        => (uint)index < (uint)Count && _items[index] == entity;

    public void ReserveCapacity(int count)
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
    public void AddWithinCapacity(Entity entity)
    {
        _items[Count] = entity;
        Count++;
        _version++;
    }

    public void AddRangeWithinCapacity(EntityHandleList source)
    {
        var end = checked(Count + source.Count);
        source.AsSpan().CopyTo(_items.AsSpan(Count));
        Count = end;
        _version++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RemoveAt(int slot)
    {
        var lastSlot = Count - 1;
        if (slot != lastSlot) {
            var last = _items[lastSlot];
            last.GetStateUnchecked().Slot = slot;
            _items[slot] = last;
        }
        _items[lastSlot] = default;
        Count = lastSlot;
        _version++;
    }

    public void Swap(int first, int second)
    {
        (_items[first], _items[second]) = (_items[second], _items[first]);
        _items[first].GetStateUnchecked().Slot = first;
        _items[second].GetStateUnchecked().Slot = second;
        _version++;
    }

    public void Clear()
    {
        ActiveItems.Clear();
        Count = 0;
        _version++;
    }

    public ReadOnlySpan<Entity> AsSpan() => ActiveItems;

    public Span<Entity> BorrowSpan()
    {
        lock (this) {
            if (_items.Length != 0) _borrowed = true;
            return ActiveItems;
        }
    }

    public void Dispose()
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
            if (_version != owner._version) ThrowCollectionChanged();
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
            if (_version != owner._version) ThrowCollectionChanged();
            _index = 0;
            Current = default;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [DoesNotReturn]
        private static void ThrowCollectionChanged()
            => throw new InvalidOperationException("The entity collection changed.");

        public readonly void Dispose() {}
    }
}
