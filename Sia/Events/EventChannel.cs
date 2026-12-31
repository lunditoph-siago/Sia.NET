using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

public class EventChannel<TTarget, TEvent> : IEventSender<TTarget, TEvent>
    where TEvent : IEvent
{
    private interface ISender
    {
        TTarget Target { get; }
        void Send(IEventSender<TTarget, TEvent> receiver);
    }

    private class Sender<UEvent>(TTarget target, in UEvent e) : ISender
        where UEvent : TEvent
    {
        public TTarget Target { get; set; } = target;
        public UEvent Event = e;

        public void Send(IEventSender<TTarget, TEvent> receiver)
            => receiver.Send(Target, Event);
    }

    private readonly record struct EventEntry(int Index, int Priority, ISender Sender);
    private readonly record struct DeferredEventEntry(IDeferrableEvent<TTarget> Event, ISender Sender);

    public int Count => (_swapTag == 0 ? _events1 : _events2).Count;

    private readonly List<EventEntry> _events1 = [];
    private readonly List<EventEntry> _events2 = [];

    private readonly List<DeferredEventEntry> _deferrableEventsToAdd1 = [];
    private readonly List<DeferredEventEntry> _deferrableEventsToAdd2 = [];

    private readonly LinkedList<DeferredEventEntry> _deferredEvents = new();

    private int _swapTag;
    private bool _retryPending;
    private readonly object _relayLock = new();

    private static readonly Comparison<EventEntry> CompareEntries
        = static (first, second) => {
            var priority = first.Priority.CompareTo(second.Priority);
            return priority == 0 ? first.Index.CompareTo(second.Index) : priority;
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetEventPriority<UEvent>(in UEvent e)
        where UEvent : IEvent
        => e is ISortableEvent sortable ? sortable.Priority : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int InterlockedXor(ref int location1, int value)
    {
        var current = location1;
        while (true) {
            var newValue = current ^ value;
            var oldValue = Interlocked.CompareExchange(ref location1, newValue, current);
            if (oldValue == current) {
                return oldValue;
            }
            current = oldValue;
        }
    }

    public void Send<UEvent>(TTarget target, in UEvent e)
        where UEvent : TEvent
    {
        var sender = new Sender<UEvent>(target, e);

        if (e is IDeferrableEvent<TTarget> deferrableEvent) {
            var eventsToAdd = _swapTag == 0 ? _deferrableEventsToAdd1 : _deferrableEventsToAdd2;
            eventsToAdd.Add(new(deferrableEvent, sender));
        }
        else {
            var receivingEvents = _swapTag == 0 ? _events1 : _events2;
            receivingEvents.Add(new(receivingEvents.Count, GetEventPriority(e), sender));
        }
    }

    public void Relay(IEventSender<TTarget, TEvent> receiver)
    {
        if (Monitor.IsEntered(_relayLock)) throw new InvalidOperationException("Cannot relay the same channel recursively.");
        lock (_relayLock) {
            DoRelay(receiver);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void DoRelay(IEventSender<TTarget, TEvent> receiver)
    {
        var tag = _retryPending ? _swapTag ^ 1 : InterlockedXor(ref _swapTag, 1);
        var relayingEvents = tag == 0 ? _events1 : _events2;
        var deferrableEventsToAdd = tag == 0 ? _deferrableEventsToAdd1 : _deferrableEventsToAdd2;

        if (_deferredEvents.Count != 0 || deferrableEventsToAdd.Count != 0) {
            _retryPending = true;
            ProcessDeferredEvents(relayingEvents, deferrableEventsToAdd);
        }
        _retryPending = false;

        if (relayingEvents.Count != 0) {
            var span = CollectionsMarshal.AsSpan(relayingEvents);
            for (var i = 1; i < span.Length; i++) {
                if (span[i - 1].Priority > span[i].Priority) {
                    relayingEvents.Sort(CompareEntries);
                    break;
                }
            }

            var count = 0;
            try {
                foreach (ref var entry in span) {
                    ++count;
                    entry.Sender.Send(receiver);
                }
            }
            catch {
                RemoveDelivered(relayingEvents, count);
                _retryPending = relayingEvents.Count != 0;
                throw;
            }
            relayingEvents.Clear();
        }

        static void RemoveDelivered(List<EventEntry> events, int count)
        {
            events.RemoveRange(0, count);
            var remaining = CollectionsMarshal.AsSpan(events);
            for (var i = 0; i < remaining.Length; i++) {
                remaining[i] = remaining[i] with { Index = i };
            }
        }
    }

    private void ProcessDeferredEvents(List<EventEntry> ready, List<DeferredEventEntry> incoming)
    {
        var node = _deferredEvents.First;
        while (node != null) {
            var next = node.Next;
            var (e, sender) = node.ValueRef;
            if (!e.ShouldDefer(sender.Target)) {
                ready.Add(new(ready.Count, GetEventPriority(e), sender));
                _deferredEvents.Remove(node);
            }
            node = next;
        }

        var entries = CollectionsMarshal.AsSpan(incoming);
        var classified = 0;
        try {
            for (; classified < entries.Length; classified++) {
                var entry = entries[classified];
                var (e, sender) = entry;
                if (e.ShouldDefer(sender.Target)) _deferredEvents.AddLast(entry);
                else ready.Add(new(ready.Count, GetEventPriority(e), sender));
            }
        }
        finally {
            incoming.RemoveRange(0, classified);
        }
    }
}
