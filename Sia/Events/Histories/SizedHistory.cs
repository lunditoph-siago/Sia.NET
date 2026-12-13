using System.Collections;
using System.Runtime.CompilerServices;
using CommunityToolkit.HighPerformance.Buffers;

namespace Sia;

public class SizedHistory<TTarget, TEvent>(int capacity) : IHistory<TTarget, TEvent>
    where TTarget : notnull
    where TEvent : IEvent
{
    public struct Enumerator : IEnumerator<EventPair<TTarget, TEvent>>
    {
        public readonly EventPair<TTarget, TEvent> Current {
            get {
                if ((uint)_index >= (uint)_history.Count) {
                    throw new InvalidOperationException("The enumerator is not positioned on an event");
                }
                return _history[_index];
            }
        }

        readonly object IEnumerator.Current => Current;

        private readonly SizedHistory<TTarget, TEvent> _history;

        private uint _version;
        private int _index = -1;

        internal Enumerator(SizedHistory<TTarget, TEvent> history)
        {
            _history = history;
            _version = _history._version;
        }

        public readonly void Dispose() {}

        public bool MoveNext()
        {
            if (_version != _history._version) {
                throw new InvalidOperationException("History was modified during enumeration");
            }

            if (_index < _history.Count) _index++;
            return _index < _history.Count;
        }

        public void Reset()
        {
            _version = _history._version;
            _index = -1;
        }
    }

    public EventPair<TTarget, TEvent>? Last { get; private set; }

    public int Capacity {
        get;
        set {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            if (value == field) return;

            var count = Math.Min(Count, value);
            var events = _events.Span[..Count];
            var newer = Math.Min(_first, count);
            var older = count - newer;
            var newMem = MemoryOwner<EventPair<TTarget, TEvent>>.Allocate(value);
            var destination = newMem.Span;
            events[^older..].CopyTo(destination);
            events.Slice(_first - newer, newer).CopyTo(destination[older..]);

            ReleaseEvents();
            _events = newMem;
            _first = 0;
            Count = count;
            field = value;
            _version++;
        }
    } = capacity > 0 ? capacity : throw new ArgumentException("Capacity must be bigger than 0");

    public EventPair<TTarget, TEvent> this[int index] {
        get {
            if ((uint)index >= (uint)Count) {
                throw new IndexOutOfRangeException("Index out of range");
            }
            var tail = Capacity - _first;
            return _events.Span[index < tail ? _first + index : index - tail];
        }
    }

    public int Count { get; private set; }

    private uint _version;
    private int _first;

    public MemoryOwner<EventPair<TTarget, TEvent>> _events = MemoryOwner<EventPair<TTarget, TEvent>>.Allocate(capacity);

    private bool _disposed;

    public void Record(in TTarget target, in TEvent e)
    {
        var events = _events.Span;
        var pair = new EventPair<TTarget, TEvent>(target, e);
        if (Count == Capacity) {
            events[_first] = pair;
            if (++_first == Capacity) _first = 0;
        }
        else {
            events[Count] = pair;
            Count++;
        }
        Last = pair;
        _version++;
    }

    public bool Contains(in EventPair<TTarget, TEvent> pair)
        => IndexOf(pair) >= 0;

    public int IndexOf(EventPair<TTarget, TEvent> item)
    {
        var events = _events.Span[..Count];
        var index = events[_first..].IndexOf(item);
        if (index >= 0) return index;
        index = events[.._first].IndexOf(item);
        return index < 0 ? -1 : Count - _first + index;
    }

    public void CopyTo(EventPair<TTarget, TEvent>[] array, int arrayIndex)
    {
        var events = _events.Span[..Count];
        var destination = array.AsSpan(arrayIndex, Count);
        events[_first..].CopyTo(destination);
        events[.._first].CopyTo(destination[^_first..]);
    }

    public EventPair<TTarget, TEvent>[] ToArray()
    {
        var result = new EventPair<TTarget, TEvent>[Count];
        CopyTo(result, 0);
        return result;
    }

    public Enumerator GetEnumerator() => new(this);

    IEnumerator<EventPair<TTarget, TEvent>> IEnumerable<EventPair<TTarget, TEvent>>.GetEnumerator()
        => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator()
        => GetEnumerator();

    private void ReleaseEvents()
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<EventPair<TTarget, TEvent>>()) {
            _events.Span[..Count].Clear();
        }
        _events.Dispose();
    }

    private void Dispose(bool disposing)
    {
        if (_disposed) { return; }
        _disposed = true;

        if (disposing) {
            ReleaseEvents();
            Last = null;
            Count = _first = 0;
        }
        _version++;
    }

    ~SizedHistory()
    {
        Dispose(false);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
