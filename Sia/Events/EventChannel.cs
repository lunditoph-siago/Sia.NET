using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sia;

public class EventChannel<TTarget, TEvent> : IEventSender<TTarget, TEvent>
    where TEvent : IEvent
{
    private interface ISender
    {
        public TTarget Target { get; }
        public void Send(IEventSender<TTarget, TEvent> receiver);
    }

    private sealed class Sender<UEvent>(TTarget target, in UEvent e) : ISender
        where UEvent : TEvent
    {
        public TTarget Target { get; } = target;
        private readonly UEvent _event = e;

        public void Send(IEventSender<TTarget, TEvent> receiver)
            => receiver.Send(Target, _event);
    }

    private readonly record struct EventEntry(int Index, int Priority, ISender Sender);
    private readonly record struct DeferredEventEntry(IDeferrableEvent<TTarget> Event, ISender Sender);

    private sealed class EventBatch : List<EventEntry>
    {
        public readonly List<DeferredEventEntry> Incoming = [];
        public bool HasPriority;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Enqueue(int priority, ISender sender)
        {
            if (priority != 0) HasPriority = true;
            Add(new(Count, priority, sender));
        }
    }

    private volatile EventBatch _receiving = new();
    private EventBatch _delivering = new();
    private readonly LinkedList<DeferredEventEntry> _deferredEvents = new();
    private bool _retryPending;
    private readonly object _relayLock = new();

    public int Count => _receiving.Count;

    private static readonly Comparison<EventEntry> CompareEntries
        = static (first, second) => {
            var priority = first.Priority.CompareTo(second.Priority);
            return priority == 0 ? first.Index.CompareTo(second.Index) : priority;
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetEventPriority<UEvent>(in UEvent e)
        where UEvent : IEvent
        => e is ISortableEvent sortable ? sortable.Priority : 0;

    public void Send<UEvent>(TTarget target, in UEvent e)
        where UEvent : TEvent
    {
        var sender = new Sender<UEvent>(target, e);
        if (e is IDeferrableEvent<TTarget> deferrableEvent) {
            _receiving.Incoming.Add(new(deferrableEvent, sender));
            return;
        }
        var priority = GetEventPriority(e);
        _receiving.Enqueue(priority, sender);
    }

    public void Relay(IEventSender<TTarget, TEvent> receiver)
    {
        if (Monitor.IsEntered(_relayLock)) throw new InvalidOperationException("Cannot relay the same channel recursively.");
        lock (_relayLock) {
            if (!_retryPending) (_receiving, _delivering) = (_delivering, _receiving);
            var batch = _delivering;
            if (_deferredEvents.Count != 0 || batch.Incoming.Count != 0) {
                _retryPending = true;
                ProcessDeferredEvents(batch);
            }
            _retryPending = false;
            if (batch.Count != 0) Deliver(batch, receiver);
        }
    }

    private void Deliver(EventBatch ready, IEventSender<TTarget, TEvent> receiver)
    {
        var events = CollectionsMarshal.AsSpan(ready);
        if (ready.HasPriority) {
            for (var i = 1; i < events.Length; i++) {
                if (events[i - 1].Priority > events[i].Priority) {
                    ready.Sort(CompareEntries);
                    break;
                }
            }
        }

        var delivered = 0;
        try {
            foreach (ref readonly var entry in events) {
                delivered++;
                entry.Sender.Send(receiver);
            }
        }
        catch {
            ready.RemoveRange(0, delivered);
            var remaining = CollectionsMarshal.AsSpan(ready);
            for (var i = 0; i < remaining.Length; i++) {
                remaining[i] = remaining[i] with { Index = i };
            }
            _retryPending = !remaining.IsEmpty;
            throw;
        }
        ready.HasPriority = false;
        ready.Clear();
    }

    private void ProcessDeferredEvents(EventBatch ready)
    {
        var node = _deferredEvents.First;
        while (node != null) {
            var next = node.Next;
            var (e, sender) = node.ValueRef;
            if (!e.ShouldDefer(sender.Target)) {
                ready.Enqueue(GetEventPriority(e), sender);
                _deferredEvents.Remove(node);
            }
            node = next;
        }

        var incoming = ready.Incoming;
        var entries = CollectionsMarshal.AsSpan(incoming);
        var classified = 0;
        try {
            for (; classified < entries.Length; classified++) {
                var entry = entries[classified];
                var (e, sender) = entry;
                if (e.ShouldDefer(sender.Target)) _deferredEvents.AddLast(entry);
                else ready.Enqueue(GetEventPriority(e), sender);
            }
        }
        finally {
            incoming.RemoveRange(0, classified);
        }
    }
}
