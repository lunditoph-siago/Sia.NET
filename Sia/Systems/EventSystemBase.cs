using CommunityToolkit.HighPerformance;

namespace Sia;

internal sealed class SystemEventBuffer<TSystem>
{
    public interface ICache
    {
        void Begin();
        void Handle(TSystem system, int index, Entity entity);
        void Clear();
    }

    public abstract class Cache<T>(SystemEventBuffer<TSystem> buffer) : ICache
    {
        private readonly long _version = buffer._version;
        private List<T> _pending = [];
        protected List<T> Events = [];

        public bool IsCurrent => _version == buffer._version;

        public void Add(Entity entity, in T value)
        {
            if (_pending.Count == 0) buffer._pending.Caches.Add(this);
            buffer._pending.Events.Add((entity, this, _pending.Count));
            _pending.Add(value);
        }

        void ICache.Begin() => (Events, _pending) = (_pending, Events);
        void ICache.Clear() => Events.Clear();
        public abstract void Handle(TSystem system, int index, Entity entity);
    }

    private readonly struct Batch()
    {
        public readonly List<ICache> Caches = [];
        public readonly List<(Entity, ICache, int)> Events = [];

        public void Clear()
        {
            Caches.Clear();
            Events.Clear();
        }
    }

    public event Action? OnUninitialize;

    private long _version;
    private Batch _pending = new();
    private Batch _current = new();

    public void Listen<TEvent>(WorldDispatcher dispatcher, WorldDispatcher.Listener<TEvent> listener)
        where TEvent : IEvent
    {
        dispatcher.Listen(listener);
        OnUninitialize += Retire;

        void Retire()
        {
            OnUninitialize -= Retire;
            dispatcher.RetireListener(listener);
        }
    }

    public void Uninitialize()
    {
        _version++;
        _current.Clear();
        _pending.Clear();

        var outcome = Outcome<Exception>.Success;
        foreach (var callback in Delegate.EnumerateInvocationList(OnUninitialize)) {
            outcome = outcome.Attempt(callback);
        }
        outcome.ThrowIfFailed();
    }

    public void Execute(TSystem system)
    {
        if (_pending.Events.Count == 0) return;

        var version = _version;
        (_current, _pending) = (_pending, _current);
        foreach (var cache in _current.Caches) cache.Begin();
        try {
            foreach (var (entity, cache, index) in _current.Events.AsSpan()) {
                cache.Handle(system, index, entity);
                if (version != _version) break;
            }
        }
        finally {
            if (version == _version) {
                foreach (var cache in _current.Caches) cache.Clear();
                _current.Clear();
            }
        }
    }
}

public abstract class EventSystemBase(SystemChain? children = null)
    : SystemBase(Matchers.Any, children: children)
{
    private sealed class EventCache<TEvent>(SystemEventBuffer<EventSystemBase> buffer)
        : SystemEventBuffer<EventSystemBase>.Cache<TEvent>(buffer)
        where TEvent : IEvent
    {
        public bool Record(Entity entity, in TEvent e)
        {
            if (IsCurrent) Add(entity, e);
            return false;
        }

        public override void Handle(EventSystemBase system, int index, Entity entity)
        {
            ref var evt = ref Events.AsSpan()[index];
            try {
                system.HandleEvent(entity, evt);
            }
            catch (Exception exception) {
                system.HandleException(entity, evt, exception);
            }
        }
    }

    private readonly struct EventRecorder(EventSystemBase sys)
        : IGenericTypeHandler<IEvent>
    {
        public void Handle<T>()
            where T : IEvent
            => sys.RecordEvent<T>();
    }

    private readonly SystemEventBuffer<EventSystemBase> _events = new();

    protected event Action? OnUninitialize {
        add => _events.OnUninitialize += value;
        remove => _events.OnUninitialize -= value;
    }

    public World World { get; private set; } = null!;

    public override void Initialize(World world)
        => World = world;

    public override void Uninitialize(World world)
        => _events.Uninitialize();

    protected abstract void HandleEvent<TEvent>(Entity entity, in TEvent @event)
        where TEvent : IEvent;

    protected virtual void HandleException<TEvent>(Entity entity, in TEvent @event, Exception exception)
        => Console.Error.WriteLine(exception);

    protected void RecordEvent<TEvent>()
        where TEvent : IEvent
        => _events.Listen<TEvent>(World.Dispatcher, new EventCache<TEvent>(_events).Record);

    protected void RecordEvents<TEventUnion>()
        where TEventUnion : IEventUnion<TEventUnion>
        => TEventUnion.HandleEventTypes(new EventRecorder(this));

    public override void Execute(WorldContext context, IEntityQuery query)
        => _events.Execute(this);
}

public abstract class SnapshotEventSystemBase<TSnapshot>(SystemChain? children = null)
    : SystemBase(Matchers.Any, children: children)
{
    private sealed class EventCache<TEvent>(SystemEventBuffer<SnapshotEventSystemBase<TSnapshot>> buffer)
        : SystemEventBuffer<SnapshotEventSystemBase<TSnapshot>>.Cache<(TSnapshot Snapshot, TEvent Event)>(buffer)
        where TEvent : IEvent
    {
        public override void Handle(SnapshotEventSystemBase<TSnapshot> system, int index, Entity entity)
        {
            ref var entry = ref Events.AsSpan()[index];
            try {
                system.HandleEvent(entity, entry.Snapshot, entry.Event);
            }
            catch (Exception exception) {
                system.HandleException(entity, entry.Snapshot, entry.Event, exception);
            }
        }
    }

    protected event Action? OnUninitialize {
        add => _events.OnUninitialize += value;
        remove => _events.OnUninitialize -= value;
    }

    public World World { get; private set; } = null!;

    private readonly SystemEventBuffer<SnapshotEventSystemBase<TSnapshot>> _events = new();

    private readonly Dictionary<EntityId, TSnapshot> _snapshots = [];
    private readonly List<EntityId?> _pendingSnapshots = [];

    public override void Initialize(World world)
        => World = world;

    public override void Uninitialize(World world)
    {
        _snapshots.Clear();
        _events.Uninitialize();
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
        var cache = new EventCache<TEvent>(_events);
        _events.Listen<TEvent>(World.Dispatcher, EventListener);

        bool EventListener(Entity entity, in TEvent e)
        {
            if (!cache.IsCurrent) return false;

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
            if (!cache.IsCurrent) return false;

            if (current) {
                _snapshots[id] = snapshot;
                InvalidatePendingSnapshots(id);
            }
            cache.Add(entity, (hadSnapshot ? lastSnapshot! : snapshot, e));
            return false;
        }
    }

    protected void RecordRemovalEvent<TEvent>()
        where TEvent : IEvent
    {
        var cache = new EventCache<TEvent>(_events);
        _events.Listen<TEvent>(World.Dispatcher, EventListener);

        bool EventListener(Entity entity, in TEvent e)
        {
            if (!cache.IsCurrent) return false;

            InvalidatePendingSnapshots(entity.Id);
            if (_snapshots.Remove(entity.Id, out var snapshot)) {
                cache.Add(entity, (snapshot, e));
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

    public override void Execute(WorldContext context, IEntityQuery query)
        => _events.Execute(this);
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
        // Legacy subclasses may rely on the inherited snapshot reading TSnapshot itself.
        if (typeof(TSnapshot) != typeof(TComponent)) {
            var inherited = base.Snapshot<WorldEvents.Add<TComponent>>;
            if (inherited == Snapshot<WorldEvents.Add<TComponent>>) {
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
    private protected sealed override void RecordComponentEvents() => RecordFor<TComponent>();

    protected override TComponent? Snapshot<TEvent>(Entity entity, in TEvent e)
        => entity.Get<TComponent>();
}
