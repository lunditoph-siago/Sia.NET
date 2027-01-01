using System.Collections;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Sia.Reactors;

internal sealed class EntitySet : IReadOnlySet<Entity>
{
    // Head indexes a bucket. Next links occupied slots in that bucket or free slots for reuse.
    private struct Entry
    {
        public Entity Entity;
        public int Head;
        public int Next;
    }

    private Entry[] _entries = new Entry[2];
    private ulong[] _occupied = new ulong[1];
    private int _free;
    private int _firstWord;
    private int _version;

    public int Count { get; private set; }
    public uint Generation { get; private set; }
    public bool Exposed { get; set; }

    public bool TryRecycle()
    {
        if (Count != 0) Clear();
        if (Exposed || Generation == uint.MaxValue) return false;
        Generation++;
        return true;
    }

    public Entity First {
        get {
            var word = _firstWord;
            while (_occupied[word] == 0) word++;
            _firstWord = word;
            return _entries[(word << 6) + BitOperations.TrailingZeroCount(_occupied[word])].Entity;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref int Bucket(Entry[] entries, Entity entity)
    {
        var id = (uint)entity.Id.Value;
        if (entries.Length == 2) return ref entries[id & 1].Head;
        var length = (uint)entries.Length;
        // Keep consecutive IDs together and spread the starting buckets of successive blocks.
        var bits = BitOperations.Log2(length);
        var block = unchecked((id >> bits) * 0x9E3779B9u);
        var index = unchecked(id + (block >> (32 - bits))) & (length - 1);
        return ref entries[index].Head;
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

    public bool Add(Entity entity)
    {
        ref var link = ref Find(entity);
        if (link != 0) return false;
        if (Count == _entries.Length) {
            Grow();
            link = ref Find(entity);
        }

        var index = _free == 0 ? Count : _free - 1;
        ref var entry = ref _entries[index];
        if (_free != 0) _free = entry.Next;
        entry.Entity = entity;
        entry.Next = 0;
        link = index + 1;

        var word = index >> 6;
        _occupied[word] |= 1UL << index;
        _firstWord = Math.Min(_firstWord, word);
        Count++;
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
        if (entries.Length > 64) Array.Resize(ref _occupied, entries.Length >> 6);
        _entries = entries;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(Entity entity)
    {
        ref var link = ref Find(entity);
        if (link == 0) return false;

        var index = link - 1;
        ref var entry = ref _entries[index];
        link = entry.Next;
        entry.Entity = default;
        entry.Next = _free;
        Count--;
        _free = Count == 0 ? 0 : index + 1;
        _occupied[index >> 6] &= ~(1UL << index);
        return true;
    }

    public void Clear()
    {
        Array.Clear(_entries);
        Array.Clear(_occupied);
        _firstWord = 0;
        _free = 0;
        Count = 0;
    }

    public IEnumerator<Entity> GetEnumerator()
    {
        var version = _version;
        for (var word = _firstWord; word < _occupied.Length; word++) {
            var bits = _occupied[word];
            while (bits != 0) {
                yield return _entries[(word << 6) + BitOperations.TrailingZeroCount(bits)].Entity;
                if (version != _version) throw new InvalidOperationException("The group changed during enumeration.");
                bits = (bits & (bits - 1)) & _occupied[word];
            }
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
        var words = _occupied.Length;
        Span<ulong> seen = words <= 64 ? stackalloc ulong[words] : new ulong[words];
        seen.Clear();
        var matched = 0;
        var extra = false;
        foreach (var entity in other) {
            var index = Find(entity) - 1;
            if (index < 0) {
                extra = true;
                continue;
            }
            ref var word = ref seen[index >> 6];
            var bit = 1UL << index;
            if ((word & bit) != 0) continue;
            word |= bit;
            matched++;
        }
        return (matched, extra);
    }
}
