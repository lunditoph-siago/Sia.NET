using System.Collections;
using System.Runtime.CompilerServices;

namespace Sia.Reactors;

internal sealed class EntitySet : IReadOnlySet<Entity>
{
    // Head belongs to the bucket at this index. Only Entity and Next move with a dense slot.
    private struct Entry
    {
        public Entity Entity;
        public int Head;
        public int Next;
    }

    private Entry[] _entries = new Entry[2];
    private int _version;

    public int Count { get; private set; }
    public Entity First => _entries[0].Entity;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref int Bucket(Entry[] entries, Entity entity)
    {
        var hash = unchecked((uint)entity.Id.Value * 0x9E3779B9u);
        return ref entries[hash >> int.LeadingZeroCount(entries.Length - 1)].Head;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref int Find(Entity entity)
    {
        var entries = _entries;
        ref var link = ref Bucket(entries, entity);
        while (link != 0) {
            ref var entry = ref entries[link - 1];
            if (entry.Entity == entity) break;
            link = ref entry.Next;
        }
        return ref link;
    }

    public bool Contains(Entity entity) => Find(entity) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Add(Entity entity)
    {
        ref var link = ref Find(entity);
        if (link != 0) return false;
        if (Count == _entries.Length) {
            Grow();
            link = ref Find(entity);
        }
        _entries[Count].Entity = entity;
        link = ++Count;
        _version++;
        return true;
    }

    private void Grow()
    {
        var entries = new Entry[checked(Count * 2)];
        for (var i = 0; i < Count; i++) {
            var entity = _entries[i].Entity;
            ref var head = ref Bucket(entries, entity);
            entries[i].Entity = entity;
            entries[i].Next = head;
            head = i + 1;
        }
        _entries = entries;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(Entity entity)
    {
        ref var link = ref Find(entity);
        if (link == 0) return false;

        var entries = _entries;
        var index = link - 1;
        ref var entry = ref entries[index];
        link = entry.Next;
        var lastIndex = --Count;
        ref var last = ref entries[lastIndex];
        if (index != lastIndex) {
            ref var tail = ref Bucket(entries, last.Entity);
            while (tail != lastIndex + 1) {
                tail = ref entries[tail - 1].Next;
            }
            tail = index + 1;
            entry.Entity = last.Entity;
            entry.Next = last.Next;
        }
        last.Entity = default;
        last.Next = 0;
        return true;
    }

    public void Clear()
    {
        Array.Clear(_entries);
        Count = 0;
    }

    public IEnumerator<Entity> GetEnumerator()
    {
        var version = _version;
        for (var i = 0; i < Count;) {
            var entity = _entries[i].Entity;
            yield return entity;
            if (version != _version) throw new InvalidOperationException("The group changed during enumeration.");
            // Removing the current member moves the tail into this slot.
            if (_entries[i].Entity == entity) i++;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Overlaps(IEnumerable<Entity> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        foreach (var entity in other) {
            if (Contains(entity)) return true;
        }
        return false;
    }

    public bool IsSupersetOf(IEnumerable<Entity> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        foreach (var entity in other) {
            if (!Contains(entity)) return false;
        }
        return true;
    }

    public bool IsSubsetOf(IEnumerable<Entity> other)
        => Compare(other).Matched == Count;

    public bool IsProperSubsetOf(IEnumerable<Entity> other)
        => Compare(other) == (Count, true);

    public bool IsProperSupersetOf(IEnumerable<Entity> other)
    {
        var (matched, extra) = Compare(other);
        return !extra && matched < Count;
    }

    public bool SetEquals(IEnumerable<Entity> other)
        => Compare(other) == (Count, false);

    private (int Matched, bool Extra) Compare(IEnumerable<Entity> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var words = (Count + 31) >> 5;
        Span<uint> seen = words <= 128 ? stackalloc uint[words] : new uint[words];
        seen.Clear();
        var matched = 0;
        var extra = false;
        foreach (var entity in other) {
            var index = Find(entity) - 1;
            if (index < 0) {
                extra = true;
                continue;
            }
            ref var word = ref seen[index >> 5];
            var bit = 1u << index;
            if ((word & bit) != 0) continue;
            word |= bit;
            matched++;
        }
        return (matched, extra);
    }
}
