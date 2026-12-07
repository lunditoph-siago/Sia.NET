using System.Runtime.CompilerServices;
using CommunityToolkit.HighPerformance;

namespace Sia;

public abstract class EventSystemBase(SystemChain? children = null)
    : SystemBase(Matchers.Any, children: children)
{
    private interface IEventCache
    {
        public void Handle(EventSystemBase system, int index, Entity entity);
        public void Clear();
    }

    private class EventCache<TEvent> : IEventCache
        where TEvent : IEvent
    {
        public readonly List<TEvent> List = [];

        public void Handle(EventSystemBase system, int index, Entity entity)
        {
            ref var evt = ref List.AsSpan()[index];
            try {
                system.HandleEvent(entity, evt);
            }
            catch (Exception exception) {
                system.HandleException(entity, evt, exception);
            }
        }

        public void Clear() => List.Clear();
    }

    private readonly struct EventRecorder(EventSystemBase sys)
        : IGenericTypeHandler<IEvent>
    {
        public void Handle<T>()
            where T : IEvent
            => sys.RecordEvent<T>();
    }

    protected event Action? OnUninitialize;

    public World World { get; private set; } = null!;

    private long _subscriptionVersion;
    private Dictionary<Type, IEventCache> _eventCaches = [];
    private Dictionary<Type, IEventCache> _eventCachesBack = [];
    private List<(Entity, IEventCache, int)> _events = [];
    private List<(Entity, IEventCache, int)> _eventsBack = [];

    public override void Initialize(World world)
        => World = world;

    public override void Uninitialize(World world)
    {
        _subscriptionVersion++;
        _eventCaches.Clear();
        _eventCachesBack.Clear();
        _events.Clear();
        _eventsBack.Clear();
        InvokeCleanup(OnUninitialize);
    }

    internal static void InvokeCleanup(Action? cleanup)
    {
        var outcome = Outcome<Exception>.Success;
        foreach (var callback in Delegate.EnumerateInvocationList(cleanup)) {
            outcome = outcome.Attempt(callback);
        }
        outcome.ThrowIfFailed();
    }

    protected abstract void HandleEvent<TEvent>(Entity entity, in TEvent @event)
        where TEvent : IEvent;

    protected virtual void HandleException<TEvent>(Entity entity, in TEvent @event, Exception exception)
        => Console.Error.WriteLine(exception);

    protected void RecordEvent<TEvent>()
        where TEvent : IEvent
    {
        var version = _subscriptionVersion;
        Listen<TEvent>(EventListener);

        bool EventListener(Entity entity, in TEvent e)
        {
            if (version != _subscriptionVersion) {
                return false;
            }
            var eventType = typeof(TEvent);
            if (!_eventCachesBack.TryGetValue(eventType, out var rawCache)) {
                rawCache = new EventCache<TEvent>();
                _eventCachesBack.Add(eventType, rawCache);
            }
            var eventCache = Unsafe.As<EventCache<TEvent>>(rawCache);
            var eventIndex = eventCache.List.Count;
            eventCache.List.Add(e);
            _eventsBack.Add((entity, eventCache, eventIndex));
            return false;
        }
    }

    private void Listen<TEvent>(WorldDispatcher.Listener<TEvent> listener)
        where TEvent : IEvent
    {
        var dispatcher = World.Dispatcher;
        dispatcher.Listen(listener);
        OnUninitialize += Retire;

        void Retire()
        {
            OnUninitialize -= Retire;
            dispatcher.RetireListener(listener);
        }
    }

    protected void RecordEvents<TEventUnion>()
        where TEventUnion : IEventUnion<TEventUnion>
        => TEventUnion.HandleEventTypes(new EventRecorder(this));

    public override void Execute(WorldContext context, IEntityQuery query)
    {
        var version = _subscriptionVersion;
        (_eventCaches, _eventCachesBack) = (_eventCachesBack, _eventCaches);
        (_events, _eventsBack) = (_eventsBack, _events);

        try {
            foreach (var (entity, cache, index) in _events) {
                cache.Handle(this, index, entity);
                if (version != _subscriptionVersion) break;
            }
        }
        finally {
            if (version == _subscriptionVersion) {
                _events.Clear();
                foreach (var cache in _eventCaches.Values) {
                    cache.Clear();
                }
            }
        }
    }
}

public abstract class SnapshotEventSystemBase<TSnapshot>(SystemChain? children = null)
    : SystemBase(Matchers.Any, children: children)
{
    private interface IEventCache
    {
        public void Handle(SnapshotEventSystemBase<TSnapshot> system, int index, Entity entity);
        public void Clear();
    }

    private class EventCache<TEvent> : IEventCache
        where TEvent : IEvent
    {
        public readonly List<(TSnapshot Snapshot, TEvent Event)> List = [];

        public void Handle(SnapshotEventSystemBase<TSnapshot> system, int index, Entity entity)
        {
            ref var entry = ref List.AsSpan()[index];
            try {
                system.HandleEvent(entity, entry.Snapshot, entry.Event);
            }
            catch (Exception exception) {
                system.HandleException(entity, entry.Snapshot, entry.Event, exception);
            }
        }

        public void Clear() => List.Clear();
    }

    protected event Action? OnUninitialize;

    public World World { get; private set; } = null!;

    private long _subscriptionVersion;
    private Dictionary<Type, IEventCache> _eventCaches = [];
    private Dictionary<Type, IEventCache> _eventCachesBack = [];
    private List<(Entity, IEventCache, int)> _events = [];
    private List<(Entity, IEventCache, int)> _eventsBack = [];

    private readonly Dictionary<EntityId, TSnapshot> _snapshots = [];
    private readonly List<EntityId?> _pendingSnapshots = [];

    public override void Initialize(World world)
        => World = world;

    public override void Uninitialize(World world)
    {
        _subscriptionVersion++;
        _eventCaches.Clear();
        _eventCachesBack.Clear();
        _events.Clear();
        _eventsBack.Clear();
        _snapshots.Clear();
        EventSystemBase.InvokeCleanup(OnUninitialize);
    }

    protected abstract TSnapshot Snapshot<TEvent>(Entity entity, in TEvent @event)
        where TEvent : IEvent;

    protected abstract void HandleEvent<TEvent>(Entity entity, in TSnapshot snapshot, in TEvent @event)
        where TEvent : IEvent;

    protected virtual void HandleException<TEvent>(
        Entity entity, in TSnapshot snapshot, in TEvent @event, Exception exception)
        where TEvent : IEvent
        => Console.Error.WriteLine(exception);

    protected void RecordFor<TComponent>()
    {
        RecordOnAdded<TComponent>();
        RecordOnSet<TComponent>();
        RecordRemovalEvent<WorldEvents.Remove<TComponent>>();
    }

    protected void RecordOnAdded<TComponent>()
        => RecordEvent<WorldEvents.Add<TComponent>>();

    protected void RecordOnSet<TComponent>()
        => RecordEvent<WorldEvents.Set<TComponent>>();

    protected void RecordEvent<TEvent>()
        where TEvent : IEvent
    {
        var version = _subscriptionVersion;
        Listen<TEvent>(EventListener);

        bool EventListener(Entity entity, in TEvent e)
        {
            if (version != _subscriptionVersion) {
                return false;
            }
            var id = entity.Id;
            var hadSnapshot = _snapshots.TryGetValue(id, out var lastSnapshot);
            var index = _pendingSnapshots.Count;
            _pendingSnapshots.Add(id);
            TSnapshot snapshot;
            bool current;
            try {
                snapshot = Snapshot(entity, e);
                current = _pendingSnapshots[index].HasValue;
            }
            finally {
                _pendingSnapshots.RemoveAt(index);
            }
            // Snapshot may dispose the stage and remount this system.
            if (version != _subscriptionVersion) {
                return false;
            }
            if (current) {
                _snapshots[id] = snapshot;
                InvalidatePendingSnapshots(id);
            }
            EnqueueEvent(entity, hadSnapshot ? lastSnapshot! : snapshot, e);
            return false;
        }
    }

    private void Listen<TEvent>(WorldDispatcher.Listener<TEvent> listener)
        where TEvent : IEvent
    {
        var dispatcher = World.Dispatcher;
        dispatcher.Listen(listener);
        OnUninitialize += Retire;

        void Retire()
        {
            OnUninitialize -= Retire;
            dispatcher.RetireListener(listener);
        }
    }

    protected void RecordRemovalEvent<TEvent>()
        where TEvent : IEvent
    {
        var version = _subscriptionVersion;
        Listen<TEvent>(EventListener);

        bool EventListener(Entity entity, in TEvent e)
        {
            if (version != _subscriptionVersion) {
                return false;
            }
            InvalidatePendingSnapshots(entity.Id);
            if (_snapshots.Remove(entity.Id, out var snapshot)) {
                EnqueueEvent(entity, snapshot, e);
            }
            return false;
        }
    }

    private void InvalidatePendingSnapshots(EntityId id)
    {
        for (var i = 0; i < _pendingSnapshots.Count; i++) {
            if (_pendingSnapshots[i] == id) {
                _pendingSnapshots[i] = null;
            }
        }
    }

    private void EnqueueEvent<TEvent>(Entity entity, in TSnapshot snapshot, in TEvent e)
        where TEvent : IEvent
    {
        var eventType = typeof(TEvent);
        if (!_eventCachesBack.TryGetValue(eventType, out var rawCache)) {
            rawCache = new EventCache<TEvent>();
            _eventCachesBack.Add(eventType, rawCache);
        }
        var eventCache = Unsafe.As<EventCache<TEvent>>(rawCache);
        var eventIndex = eventCache.List.Count;
        eventCache.List.Add((snapshot, e));
        _eventsBack.Add((entity, eventCache, eventIndex));
    }

    public override void Execute(WorldContext context, IEntityQuery query)
    {
        if (_eventsBack.Count == 0) {
            return;
        }

        var version = _subscriptionVersion;
        (_eventCaches, _eventCachesBack) = (_eventCachesBack, _eventCaches);
        (_events, _eventsBack) = (_eventsBack, _events);

        try {
            foreach (var (entity, cache, index) in _events.AsSpan()) {
                cache.Handle(this, index, entity);
                if (version != _subscriptionVersion) break;
            }
        }
        finally {
            if (version == _subscriptionVersion) {
                _events.Clear();
                foreach (var cache in _eventCaches.Values) {
                    cache.Clear();
                }
            }
        }
    }
}

public abstract class ComponentEventSystemBase<TComponent, TSnapshot>(SystemChain? children = null)
    : SnapshotEventSystemBase<TSnapshot>(children)
{
    public override void Initialize(World world)
    {
        base.Initialize(world);
        RecordComponentEvents();
    }

    private protected virtual void RecordComponentEvents() => RecordFor<TComponent>();
}

public abstract class ComponentEventSystemBase<TComponent>(SystemChain? children = null)
    : ComponentEventSystemBase<TComponent, TComponent>(children)
{
    protected override TComponent Snapshot<TEvent>(Entity entity, in TEvent e)
        => entity.Get<TComponent>();
}

public abstract class TemplateEventSystemBase<TComponent, TTemplate, TSnapshot>(SystemChain? children = null)
    : ComponentEventSystemBase<TSnapshot>(children)
    where TComponent : IGeneratedByTemplate<TComponent, TTemplate>
{
    private protected override void RecordComponentEvents()
    {
        if (typeof(TSnapshot) != typeof(TComponent)) {
            var inherited = base.Snapshot<WorldEvents.Add<TComponent>>;
            var current = Snapshot<WorldEvents.Add<TComponent>>;
            if (current == inherited) {
                base.RecordComponentEvents();
                return;
            }
        }
        RecordFor<TComponent>();
    }

    private readonly struct CommandRecorder(
        TemplateEventSystemBase<TComponent, TTemplate, TSnapshot> sys)
        : IGenericTypeHandler<ICommand<TComponent>>
    {
        public void Handle<T>()
            where T : ICommand<TComponent>
            => sys.RecordEvent<T>();
    }

    public override void Initialize(World world)
    {
        base.Initialize(world);
        TComponent.HandleCommandTypes(new CommandRecorder(this));
    }
}

public abstract class TemplateEventSystemBase<TComponent, TTemplate>(SystemChain? children = null)
    : TemplateEventSystemBase<TComponent, TTemplate, TComponent?>(children)
    where TComponent : IGeneratedByTemplate<TComponent, TTemplate>
{
    protected override TComponent? Snapshot<TEvent>(Entity entity, in TEvent e)
        => entity.Get<TComponent>();
}
