using System.Collections;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using CommunityToolkit.HighPerformance;

namespace Sia;

public partial class SystemStage
{
    private readonly record struct HostEntry(CollectedEntityHost CollectedHost, EntityHandler? OnEntityCreated);

    private readonly record struct CollectedSlot(CollectedEntityHost CollectedHost, int Index);

    private sealed class CollectedEntityHost : IEntityHost
    {
        public IReactiveEntityHost Host { get; }

        public event Action<IEntityHost>? OnDisposed {
            add => Host.OnDisposed += value;
            remove => Host.OnDisposed -= value;
        }

        public Type EntityType => Host.EntityType;
        public EntityDescriptor Descriptor => Host.Descriptor;
        public World? World => Host.World;

        public int Capacity => Host.Capacity;
        public int Count => _entities.Count;
        public int Version { get; private set; }

        private readonly List<Entity> _entities = [];
        private readonly Dictionary<EntityId, CollectedSlot> _collectedSlots;
        private int _checkedHostVersion;
        private bool _disposed;

        public CollectedEntityHost(IReactiveEntityHost host, Dictionary<EntityId, CollectedSlot> collectedSlots)
        {
            Host = host;
            _collectedSlots = collectedSlots;
            Host.OnEntityReleased += OnEntityReleased;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(Entity entity)
        {
            if (_collectedSlots.TryGetValue(entity.Id, out var previous)) {
                if (ReferenceEquals(previous.CollectedHost, this)) return;
                previous.CollectedHost.RemoveAt(previous.Index);
            }
            _collectedSlots.Add(entity.Id, new(this, _entities.Count));
            Version++;
            _entities.Add(entity);
        }

        private void OnEntityReleased(Entity entity)
        {
            if (_collectedSlots.TryGetValue(entity.Id, out var slot) && ReferenceEquals(slot.CollectedHost, this)) {
                RemoveAt(slot.Index);
            }
        }

        public void RemoveAt(int index)
        {
            _collectedSlots.Remove(_entities[index].Id);
            Version++;
            var lastIndex = _entities.Count - 1;
            if (index != lastIndex) {
                var lastEntity = _entities[lastIndex];
                _entities[index] = lastEntity;
                _collectedSlots[lastEntity.Id] = new(this, index);
            }
            _entities.RemoveAt(lastIndex);
        }

        public void RefreshOwnership(Dictionary<IEntityHost, HostEntry> hosts)
        {
            if (_checkedHostVersion == Host.Version) {
                return;
            }
            _checkedHostVersion = Host.Version;
            for (var index = _entities.Count - 1; index >= 0; index--) {
                var entity = _entities[index];
                var currentHost = entity.Host;
                if (ReferenceEquals(currentHost, Host)) {
                    continue;
                }
                RemoveAt(index);
                if (currentHost is not null && hosts.TryGetValue(currentHost, out var destination)) {
                    destination.CollectedHost.Add(entity);
                }
            }
        }

        public void ClearCollected()
        {
            Version++;
            foreach (var entity in _entities) {
                _collectedSlots.Remove(entity.Id);
            }
            _entities.Clear();
        }

        public IEnumerator<Entity> GetEnumerator() => _entities.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => _entities.GetEnumerator();

        public void Dispose()
        {
            if (_disposed) {
                return;
            }
            _disposed = true;
            Host.OnEntityReleased -= OnEntityReleased;
            ClearCollected();
        }

        public Entity Create() => Host.Create();
        public void Release(Entity entity) => Host.Release(entity);

        public Entity GetEntity(int slot)
            => Host.GetEntity(_entities[slot].Slot);

        public void MoveOut(Entity entity, IEntityHost destination)
            => Host.MoveOut(entity, destination);

        public void Add<TComponent>(Entity entity, in TComponent initial)
            => Host.Add(entity, initial);

        public void AddMany<TList>(Entity entity, in TList bundle)
            where TList : struct, IHList
            => Host.AddMany(entity, bundle);

        public void Set<TComponent>(Entity entity, in TComponent initial)
            => Host.Set(entity, initial);

        public void Remove<TComponent>(Entity entity, out bool success)
            => Host.Remove<TComponent>(entity, out success);

        public void RemoveMany<TList>(Entity entity)
            where TList : struct, IHList
            => Host.RemoveMany<TList>(entity);

        public ref byte GetByteRef(int slot)
            => ref Host.GetByteRef(_entities[slot].Slot);

        public void GetHList<THandler>(int slot, in THandler handler)
            where THandler : IRefGenericHandler<IHList>
            => Host.GetHList(_entities[slot].Slot, handler);

        public object Box(int slot)
            => Host.Box(_entities[slot].Slot);

        public IEntityHost<UEntity> GetSiblingHost<UEntity>()
            where UEntity : struct, IHList
            => Host.GetSiblingHost<UEntity>();

        public void GetSiblingHostType<UEntity, THandler>(in THandler hostTypeHandler)
            where UEntity : struct, IHList
            where THandler : IGenericConcreteTypeHandler<IEntityHost<UEntity>>
            => Host.GetSiblingHostType<UEntity, THandler>(hostTypeHandler);

        public Span<Entity> UnsafeGetEntitySpan()
            => _entities.AsSpan();
    }

    private sealed class ReactiveQuery : IEntityQuery
    {
        private readonly record struct DeferredOp(Entity Entity, bool Collect);

        private readonly struct TriggerRegistrar(ReactiveQuery query)
            : IGenericTypeHandler<IEvent>
        {
            public void Handle<TEvent>()
                where TEvent : IEvent
                => query.ListenTrigger<TEvent>();
        }

        private readonly struct FilterRegistrar(ReactiveQuery query)
            : IGenericTypeHandler<IEvent>
        {
            public void Handle<TEvent>()
                where TEvent : IEvent
                => query.ListenFilter<TEvent>();
        }

        public int Count {
            get {
                var count = 0;
                var span = _hosts.AsSpan();
                for (var i = 0; i != span.Length; ++i) {
                    count += span[i].Count;
                }
                return count;
            }
        }

        public int Version { get; private set; }
        public bool Executing { get; private set; }

        public IReadOnlyList<IEntityHost> Hosts => _hosts;
        private readonly List<CollectedEntityHost> _hosts = [];
        private readonly Dictionary<IEntityHost, HostEntry> _hostMap = [];
        private readonly Dictionary<EntityId, CollectedSlot> _collectedSlots = [];
        private readonly List<DeferredOp> _deferredOps = [];
        private readonly List<Action> _unlisteners = [];

        private readonly IReactiveEntityQuery _query;
        private readonly WorldDispatcher _dispatcher;

        private readonly FrozenSet<Type> _filterTypes;
        private readonly bool _collectsOnEntityCreated;
        private bool _disposed;

        public ReactiveQuery(
            IReactiveEntityQuery query, WorldDispatcher dispatcher,
            IEventUnion? trigger, IEventUnion? filter)
        {
            _query = query;
            _dispatcher = dispatcher;

            var triggerTypes = trigger?.EventTypes.TypeSet ?? FrozenSet<Type>.Empty;
            _filterTypes = filter?.EventTypes.TypeSet ?? FrozenSet<Type>.Empty;
            var validTriggerCount = triggerTypes.Count(type => !_filterTypes.Contains(type));
            if (validTriggerCount == 0) {
                throw new InvalidSystemConfigurationException(
                    "Invalid system configuration: reactive system must have at least one valid trigger");
            }

            _collectsOnEntityCreated = validTriggerCount == 1
                && triggerTypes.Contains(typeof(WorldEvents.Add))
                && !_filterTypes.Contains(typeof(WorldEvents.Add));

            try {
                _query.OnEntityHostAdded += OnEntityHostAdded;
                _query.OnEntityHostRemoved += OnEntityHostRemoved;

                foreach (var host in _query.Hosts) {
                    OnEntityHostAdded(host);
                }
                if (!_collectsOnEntityCreated) {
                    trigger!.Handle(new TriggerRegistrar(this));
                }
                if (_filterTypes.Count != 0) {
                    filter!.Handle(new FilterRegistrar(this));
                }
            }
            catch (Exception attachmentError) {
                Outcome<Exception>.Failure(attachmentError)
                    .Attempt(this, static (in query) => query.Dispose())
                    .ThrowFailure();
            }
        }

        private void ListenTrigger<TEvent>()
            where TEvent : IEvent
        {
            if (_filterTypes.Contains(typeof(TEvent))) {
                return;
            }
            WorldDispatcher.Listener<TEvent> listener = OnTrigger;
            _dispatcher.Listen(listener);
            _unlisteners.Add(() => _dispatcher.RetireListener(listener));
        }

        private void ListenFilter<TEvent>()
            where TEvent : IEvent
        {
            WorldDispatcher.Listener<TEvent> listener = OnFilter;
            _dispatcher.Listen(listener);
            _unlisteners.Add(() => _dispatcher.RetireListener(listener));
        }

        private bool OnTrigger<TEvent>(Entity target, in TEvent e)
            where TEvent : IEvent
        {
            if (!Executing && target.Host is { } host
                && _hostMap.TryGetValue(host, out var entry)) {
                entry.CollectedHost.Add(target);
            }
            return false;
        }

        private bool OnFilter<TEvent>(Entity target, in TEvent e)
            where TEvent : IEvent
        {
            if (Executing) {
                _deferredOps.Add(new(target, Collect: false));
                return false;
            }
            RemoveCollected(target.Id);
            return false;
        }

        private void RemoveCollected(EntityId id)
        {
            if (_collectedSlots.TryGetValue(id, out var slot)) {
                slot.CollectedHost.RemoveAt(slot.Index);
            }
        }

        public bool TryBeginExecution()
        {
            foreach (var host in _hosts) {
                host.RefreshOwnership(_hostMap);
            }
            Executing = Count != 0;
            return Executing;
        }

        public void EndExecution()
        {
            List<Exception>? errors = null;
            var hosts = _hosts;
            for (var i = 0; i < hosts.Count; i++) {
                try {
                    hosts[i].ClearCollected();
                }
                catch (Exception error) {
                    (errors ??= []).Add(error);
                }
            }
            Executing = false;
            var deferredOps = _deferredOps;
            for (var i = 0; i < deferredOps.Count; i++) {
                var op = deferredOps[i];
                try {
                    if (op.Collect) {
                        if (op.Entity.Host is { } host && _hostMap.TryGetValue(host, out var entry)) {
                            entry.CollectedHost.Add(op.Entity);
                        }
                    }
                    else {
                        RemoveCollected(op.Entity.Id);
                    }
                }
                catch (Exception error) {
                    (errors ??= []).Add(error);
                }
            }
            deferredOps.Clear();
            if (errors != null) {
                ThrowCollected(errors);
            }
        }

        private static void ThrowCollected(List<Exception> errors)
        {
            var result = Outcome<Exception>.Failure(errors[0]);
            for (var i = 1; i < errors.Count; i++) {
                result = result.Combine(Outcome<Exception>.Failure(errors[i]));
            }
            result.ThrowFailure();
        }

        private void Collect(CollectedEntityHost host, Entity entity)
        {
            if (Executing) {
                _deferredOps.Add(new(entity, Collect: true));
            }
            else {
                host.Add(entity);
            }
        }

        private void OnEntityHostAdded(IReactiveEntityHost host)
        {
            if (_disposed) {
                return;
            }
            Version++;
            var collectedHost = new CollectedEntityHost(host, _collectedSlots);
            _hosts.Add(collectedHost);

            EntityHandler? onEntityCreated = null;
            try {
                if (_collectsOnEntityCreated) {
                    onEntityCreated = entity => Collect(collectedHost, entity);
                    host.OnEntityCreated += onEntityCreated;
                }
                _hostMap.Add(host, new(collectedHost, onEntityCreated));

                if (onEntityCreated != null) {
                    foreach (var entity in host) {
                        onEntityCreated(entity);
                    }
                }
            }
            catch (Exception error) {
                Outcome<Exception>.Failure(error)
                    .Attempt(() => _hostMap.Remove(host))
                    .Attempt(() => _hosts.Remove(collectedHost))
                    .Attempt(() => {
                        if (onEntityCreated != null) {
                            host.OnEntityCreated -= onEntityCreated;
                        }
                    })
                    .Attempt(collectedHost, static (in collected) => collected.Dispose())
                    .ThrowFailure();
            }
        }

        private void OnEntityHostRemoved(IReactiveEntityHost host)
        {
            if (!_hostMap.Remove(host, out var entry)) {
                return;
            }
            Version++;
            _hosts.Remove(entry.CollectedHost);
            DetachHost(entry);
        }

        public void Dispose()
        {
            if (_disposed) {
                return;
            }
            _disposed = true;
            var result = Outcome<Exception>.Success
                .Attempt(() => _query.OnEntityHostAdded -= OnEntityHostAdded)
                .Attempt(() => _query.OnEntityHostRemoved -= OnEntityHostRemoved);
            foreach (var unlisten in _unlisteners) {
                result = result.Attempt(unlisten);
            }
            _unlisteners.Clear();
            foreach (var entry in _hostMap.Values) {
                result = result.Attempt(entry, DetachHost);
            }
            _hostMap.Clear();
            _hosts.Clear();
            _deferredOps.Clear();
            result.ThrowIfFailed();
        }

        private static void DetachHost(in HostEntry entry)
        {
            var result = Outcome<Exception>.Success.Attempt(entry.CollectedHost, static (in host) => host.Dispose());
            if (entry.OnEntityCreated is not null) {
                result = result.Attempt(entry, static (in item) => item.CollectedHost.Host.OnEntityCreated -= item.OnEntityCreated);
            }
            result.ThrowIfFailed();
        }
    }
}
