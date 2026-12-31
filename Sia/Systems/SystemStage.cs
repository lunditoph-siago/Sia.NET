using System.Collections;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CommunityToolkit.HighPerformance;

namespace Sia;

public sealed class SystemStage : ISystemScheduleEntry, IDisposable
{
    public readonly record struct Entry(
        ISystem System, Action<WorldContext>? Action, IDisposable? Disposable)
    {
        private readonly IDisposable? _resource = Disposable;

        internal SystemStage? Stage { private get; init; }
        internal Action<WorldContext>? Run { get; private init; } = Action;

        public Action<WorldContext>? Action {
            get => Stage is { } stage && Run is { } run ? stage.Bind(run) : Run;
            init => Run = value;
        }

        public IDisposable? Disposable {
            get => _resource is AddonBinding binding ? binding.Resource : _resource;
            init => _resource = value;
        }

        internal AddonOwner? Owner => (_resource as AddonBinding)?.Owner;
    }

    private sealed class AddonBinding(ISystem system, Action<WorldContext>? action, IDisposable? resource) : IDisposable
    {
        public AddonOwner Owner { get; } = new();
        public IDisposable? Resource { get; } = resource;

        public void Execute(WorldContext context)
        {
            using var scope = new AddonSystemBase.Scope(system, context.World, Owner);
            action!(context);
        }

        public void Dispose() => Resource?.Dispose();
    }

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
        private readonly bool _canTrustHostSlot;
        private ReactiveQuery? _collector;
        private bool _disposed;

        public CollectedEntityHost(IReactiveEntityHost host, Dictionary<EntityId, CollectedSlot> collectedSlots)
        {
            Host = host;
            _collectedSlots = collectedSlots;
            _canTrustHostSlot = host is IEntityRowSource { BatchRows: not null };
        }

        public void Attach(ReactiveQuery? collector)
        {
            Host.OnEntityReleased += OnEntityReleased;
            if (collector == null || _disposed) return;

            _collector = collector;
            Host.OnEntityCreated += OnEntityCreated;
            foreach (var entity in Host) OnEntityCreated(entity);
        }

        private void OnEntityCreated(Entity entity) => _collector?.Collect(this, entity);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(Entity entity)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_collectedSlots, entity.Id, out var exists);
            if (exists) {
                if (ReferenceEquals(slot.CollectedHost, this)) return;
                slot.CollectedHost.RemoveAt(slot.Index);
                _collectedSlots.Add(entity.Id, new(this, _entities.Count));
            }
            else {
                slot = new(this, _entities.Count);
            }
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

        public void RefreshOwnership(Dictionary<IEntityHost, CollectedEntityHost> hosts)
        {
            for (var index = _entities.Count - 1; index >= 0; index--) {
                var entity = _entities[index];
                var currentHost = entity.Host;
                if (ReferenceEquals(currentHost, Host)) continue;

                RemoveAt(index);
                if (currentHost != null && hosts.TryGetValue(currentHost, out var destination)) {
                    destination.Add(entity);
                }
            }
        }

        public void ClearCollected(bool removeSlots)
        {
            if (removeSlots) {
                foreach (var entity in _entities) {
                    _collectedSlots.Remove(entity.Id);
                }
            }
            Version++;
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
            var result = Outcome<Exception>.Success;
            if (_collector != null) {
                _collector = null;
                result = result.Attempt(this, static (in collected) => collected.Host.OnEntityCreated -= collected.OnEntityCreated);
            }
            result = result.Attempt(this, static (in collected) => collected.Host.OnEntityReleased -= collected.OnEntityReleased);
            ClearCollected(removeSlots: true);
            result.ThrowIfFailed();
        }

        public Entity Create() => Host.Create();
        public void Release(Entity entity) => Host.Release(entity);

        public Entity GetEntity(int slot) => _entities[slot];

        private int GetHostSlot(int slot)
        {
            var entity = _entities[slot];
            var state = entity.GetState();
            var hostSlot = state.Slot;
            if (ReferenceEquals(state.Host, Host) && hostSlot >= 0
                && (_canTrustHostSlot || MatchesHostSlot(entity, state, hostSlot))) {
                return hostSlot;
            }
            throw new InvalidOperationException("Entity belongs to another host.");
        }

        private bool MatchesHostSlot(Entity entity, EntityState state, int slot)
        {
            var version = Host.Version;
            return Host.GetEntity(slot) == entity && Host.Version == version
                && state.Slot == slot && ReferenceEquals(entity.Host, Host);
        }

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
            => ref Host.GetByteRef(GetHostSlot(slot));

        public void GetHList<THandler>(int slot, in THandler handler)
            where THandler : IRefGenericHandler<IHList>
            => Host.GetHList(GetHostSlot(slot), handler);

        public object Box(int slot)
            => Host.Box(GetHostSlot(slot));

        public IEntityHost<UEntity> GetSiblingHost<UEntity>()
            where UEntity : struct, IHList
            => Host.GetSiblingHost<UEntity>();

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
        private readonly Dictionary<IEntityHost, CollectedEntityHost> _hostMap = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<EntityId, CollectedSlot> _collectedSlots = [];
        private readonly List<DeferredOp> _deferredOps = [];
        private HashSet<EntityId>? _pendingCollections;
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
                && _hostMap.TryGetValue(host, out var collected)) {
                collected.Add(target);
            }
            return false;
        }

        private bool OnFilter<TEvent>(Entity target, in TEvent e)
            where TEvent : IEvent
        {
            if (Executing) {
                if (_pendingCollections?.Remove(target.Id) == true) {
                    _deferredOps.Add(new(target, Collect: false));
                }
            }
            else {
                RemoveCollected(target.Id);
            }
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
            if (_collectedSlots.Count == 0) {
                return false;
            }
            foreach (var host in _hosts) {
                host.RefreshOwnership(_hostMap);
            }
            Executing = _collectedSlots.Count != 0;
            return Executing;
        }

        public void EndExecution()
        {
            var sparse = _collectedSlots.Count < _collectedSlots.Capacity / 16;
            if (!sparse) {
                _collectedSlots.Clear();
            }
            foreach (var host in _hosts) {
                host.ClearCollected(removeSlots: sparse);
            }
            Executing = false;
            var result = Outcome<Exception>.Success;
            var deferredOps = _deferredOps;
            for (var i = 0; i < deferredOps.Count; i++) {
                var op = deferredOps[i];
                try {
                    if (op.Collect) {
                        if (op.Entity.Host is { } host && _hostMap.TryGetValue(host, out var collected)) {
                            collected.Add(op.Entity);
                        }
                    }
                    else {
                        RemoveCollected(op.Entity.Id);
                    }
                }
                catch (Exception error) {
                    result = result.Combine(Outcome<Exception>.Failure(error));
                }
            }
            deferredOps.Clear();
            _pendingCollections?.Clear();
            result.ThrowIfFailed();
        }

        public void Collect(CollectedEntityHost host, Entity entity)
        {
            if (Executing) {
                if (_filterTypes.Count != 0) {
                    (_pendingCollections ??= []).Add(entity.Id);
                }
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
            var collectedHost = new CollectedEntityHost(host, _collectedSlots);
            _hostMap.Add(host, collectedHost);
            _hosts.Add(collectedHost);
            Version++;

            try {
                collectedHost.Attach(_collectsOnEntityCreated ? this : null);
            }
            catch (Exception error) {
                if (_hosts.Remove(collectedHost)) _hostMap.Remove(host);
                Outcome<Exception>.Failure(error)
                    .Attempt(collectedHost, static (in collected) => collected.Dispose())
                    .ThrowFailure();
            }
        }

        private void OnEntityHostRemoved(IReactiveEntityHost host)
        {
            if (!_hostMap.Remove(host, out var collectedHost)) {
                return;
            }
            Version++;
            _hosts.Remove(collectedHost);
            var result = Outcome<Exception>.Success;
            if (!Executing) {
                result = result.Attempt(
                    (Host: collectedHost, Hosts: _hostMap),
                    static (in state) => state.Host.RefreshOwnership(state.Hosts));
            }
            result.Attempt(collectedHost, static (in host) => host.Dispose()).ThrowIfFailed();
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
            foreach (var host in _hostMap.Values) {
                result = result.Attempt(host, static (in collected) => collected.Dispose());
            }
            _hostMap.Clear();
            _hosts.Clear();
            _deferredOps.Clear();
            _pendingCollections?.Clear();
            result.ThrowIfFailed();
        }
    }

    private sealed class CompositeDisposable(IDisposable query, SystemStage children) : IDisposable
    {
        private SystemStage? _children = children;
        public SystemStage? Children => Volatile.Read(ref _children);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _children, null) is not { } stage) return;
            var result = Outcome<Exception>.Success
                .Attempt(stage, static (in child) => child.Dispose(deferWhileExecuting: true));
            if (!result.IsSuccess && !stage.IsDisposed) {
                Volatile.Write(ref _children, stage);
                result.ThrowFailure();
            }
            result.Attempt(query, static (in resource) => resource.Dispose()).ThrowIfFailed();
        }
    }

    private enum StageState
    {
        Idle,
        Executing,
        DisposalPending,
        Disposed
    }

    public World World { get; }
    public ImmutableArray<Entry> Entries { get; }
    public bool IsDisposed => _state == StageState.Disposed;

    internal ExecutionPlan Plan { get; }
    internal List<ScheduleRegistration>? Registrations;

    private readonly Action<WorldContext>? _combinedAction;
    private StageState _state;

    public SystemStage(World world, ExecutionPlan plan)
    {
        world.EnsureOwnerThread();
        ObjectDisposedException.ThrowIf(world.IsDisposed, world);
        using var lifecycle = new World.LifecycleScope(world);
        if (world.HasPendingDisposals) world.RetryDisposals();
        World = world;
        Plan = plan;
        var entries = new Entry[plan.Entries.Length];
        var count = 0;
        try {
            foreach (var entry in plan.Entries) {
                var system = entry.Creator();
                var action = CreateSystemAction(world, system, out var disposable);
                if (system is AddonSystemBase) {
                    var binding = new AddonBinding(system, action, disposable);
                    if (action != null) action = binding.Execute;
                    disposable = binding;
                }
                entries[count++] = new(system, action, disposable) { Stage = this };
            }
        }
        catch (Exception compilationError) {
            DisposeResources(entries.AsSpan(0, count), Outcome<Exception>.Failure(compilationError))
                .ThrowFailure();
        }

        Entries = ImmutableCollectionsMarshal.AsImmutableArray(entries);
        _combinedAction = ComposeActions(world, Entries);

        for (var i = 0; i < Entries.Length; i++) {
            try {
                var system = Entries[i].System;
                if (system is ExtractSystemBase extract) {
                    extract.InitializeForStage(world);
                }
                else if (Entries[i].Owner is { } owner) {
                    using var scope = new AddonSystemBase.Scope(system, world, owner);
                    system.Initialize(world);
                }
                else system.Initialize(world);
            }
            catch (Exception initializationError) {
                DisposeInitialized(i, initializationError);
            }
        }
    }

    int ISystemScheduleEntry.Version => 0;
    ExecutionPlan? ISystemScheduleEntry.Plan => Plan;

    void ISystemScheduleEntry.TickSystem(int index, WorldContext context)
    {
        ValidateContext(context);
        using var tick = new World.Tick(World);
        Execute(context, Entries[index].Run);
    }

    private Action<WorldContext> Bind(Action<WorldContext> run) => context => {
        ValidateContext(context);
        using var tick = new World.Tick(World);
        Execute(context, run);
    };

    private void ValidateContext(WorldContext context)
    {
        if (context.World != World) {
            throw new ArgumentException("The stage belongs to another world.", nameof(context));
        }
    }

    public void Dispose()
        => Dispose(deferWhileExecuting: false);

    internal bool Owns(AddonOwner owner)
    {
        foreach (var entry in Entries) {
            if (entry.Owner == owner || Owns(entry.Disposable, owner)) return true;
        }
        return false;
    }

    internal static bool Owns(IDisposable? resource, AddonOwner owner)
        => resource switch {
            SystemStage stage => stage.Owns(owner),
            CompositeDisposable composite => composite.Children?.Owns(owner) == true,
            _ => false
        };

    internal void Dispose(bool deferWhileExecuting)
    {
        if (IsDisposed) {
            if (World.HasPendingDisposals) World.RetryDisposals();
            return;
        }
        if (World.Actor?.TryRunCleanup((Stage: this, deferWhileExecuting),
            static (in item) => item.Stage.Dispose(item.deferWhileExecuting)) == true) return;
        if (_state != StageState.Idle && !deferWhileExecuting) {
            throw new InvalidOperationException("Cannot dispose a system stage while it is executing.");
        }
        World.EnsureCanDisposeStage(this);
        if (_state == StageState.Idle) DisposeInitialized(Entries.Length);
        else _state = StageState.DisposalPending;
    }

    public void Tick(CancellationToken cancellation = default)
        => Execute(new WorldContext(World, cancellation), _combinedAction, applyCommands: true);

    internal void Execute(WorldContext context)
        => Execute(context, _combinedAction);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Execute(WorldContext context, Action<WorldContext>? action, bool applyCommands = false)
    {
        var world = World;
        world.EnsureOwnerThread();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ObjectDisposedException.ThrowIf(world.IsDisposed, world);
        if (_state != StageState.Idle) {
            throw new InvalidOperationException("The system stage is already executing.");
        }
        if (action is null && (!applyCommands || world.CanSkipTick)) return;
        Run(context, action, applyCommands);
    }

    private void Run(WorldContext context, Action<WorldContext>? action, bool applyCommands)
    {
        using var tick = applyCommands ? new World.Tick(World) : default;
        _state = StageState.Executing;

        Exception? executionError = null;
        try {
            action?.Invoke(context);
            tick.Commit();
        }
        catch (Exception error) {
            executionError = error;
            throw;
        }
        finally {
            if (_state == StageState.DisposalPending) {
                DisposeInitialized(Entries.Length, executionError);
            }
            else {
                _state = StageState.Idle;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DisposeInitialized(int initializedCount, Exception? error = null)
    {
        _state = StageState.Disposed;
        var world = World;
        using var lifecycle = new World.LifecycleScope(world);
        var entries = Entries;
        var result = error is null
            ? Outcome<Exception>.Success
            : Outcome<Exception>.Failure(error);
        if (Registrations is { } registrations) {
            Registrations = null;
            foreach (var registration in registrations) {
                result = result.Attempt(registration, static (in item) => item.Dispose());
            }
        }
        if (initializedCount < entries.Length && entries[initializedCount].Owner is { } failedOwner) {
            using var scope = new AddonSystemBase.Scope(entries[initializedCount].System, world, failedOwner);
            result = world.ReleaseStageAddons(entries[initializedCount].System, failedOwner, result);
        }
        for (var i = initializedCount - 1; i >= 0; i--) {
            var system = entries[i].System;
            if (entries[i].Owner is { } owner) {
                using var scope = new AddonSystemBase.Scope(system, world, owner);
                Uninitialize(system);
                result = world.ReleaseStageAddons(system, owner, result);
            }
            else Uninitialize(system);
        }
        DisposeResources(entries.AsSpan(), result).ThrowIfFailed();

        void Uninitialize(ISystem system)
            => result = result.Attempt((system, world),
                static (in state) => state.system.Uninitialize(state.world));
    }

    internal static bool NeedsDisposal(IDisposable? resource)
        => resource is SystemStage { IsDisposed: false } or CompositeDisposable { Children: not null };

    private Outcome<Exception> DisposeResources(
        ReadOnlySpan<Entry> entries,
        Outcome<Exception> result)
    {
        for (var i = entries.Length - 1; i >= 0; i--) {
            var resource = entries[i].Disposable;
            try {
                if (resource is SystemStage child) child.Dispose(deferWhileExecuting: true);
                else resource?.Dispose();
            }
            catch (Exception error) {
                if (NeedsDisposal(resource)) World.DeferDisposal(resource!);
                result = result.Combine(Outcome<Exception>.Failure(error));
            }
        }
        return result;
    }

    private static Action<WorldContext>? ComposeActions(World world, ImmutableArray<Entry> entries)
    {
        if (entries.Length > 1) {
            var actions = entries
                .Where(static entry => entry.Run != null)
                .Select(static entry => entry.Run!)
                .ToArray();

            return actions.Length switch {
                0 => null,
                1 => actions[0],
                _ => context => {
                    actions[0](context);
                    for (var i = 1; i < actions.Length; i++) {
                        world.EnsureOwnerThread();
                        ObjectDisposedException.ThrowIf(world.IsDisposed, world);
                        actions[i](context);
                    }
                }
            };
        }
        return entries.IsEmpty ? null : entries[0].Run;
    }

    private static Action<WorldContext>? CreateSystemAction(World world, ISystem system, out IDisposable? disposable)
    {
        var matcher = system.Matcher;
        var children = system.Children;

        if (matcher == null || matcher == Matchers.None) {
            if (children == null) {
                disposable = null;
                return null;
            }
            else {
                var childrenStage = children.CreateStage(world);
                disposable = childrenStage;
                return childrenStage.Execute;
            }
        }

        var trigger = system.Trigger;
        var filter = system.Filter;
        var dispatcher = world.Dispatcher;

        Action<WorldContext>? selfAction;
        IDisposable? selfDisposable;

        if (trigger == null && filter == null) {
            if (matcher == Matchers.Any) {
                selfDisposable = null;
                selfAction = context => system.Execute(context, world);
            }
            else {
                var query = world.Query(matcher);
                selfDisposable = null;
                selfAction = context => system.Execute(context, query);
            }
        }
        else {
            var query = world.Query(matcher);
            var reactiveQuery = new ReactiveQuery(query, dispatcher, trigger, filter);

            selfDisposable = reactiveQuery;
            selfAction = context => {
                if (!reactiveQuery.TryBeginExecution()) {
                    return;
                }
                try {
                    system.Execute(context, reactiveQuery);
                }
                finally {
                    reactiveQuery.EndExecution();
                }
            };
        }

        if (children != null) {
            SystemStage childrenStage;
            try {
                childrenStage = children.CreateStage(world);
            }
            catch (Exception creationError) {
                var result = Outcome<Exception>.Failure(creationError);
                if (selfDisposable != null) {
                    result = result.Attempt(selfDisposable, static (in resource) => resource.Dispose());
                }
                childrenStage = result.ThrowFailure<SystemStage>();
            }
            disposable = selfDisposable != null
                ? new CompositeDisposable(selfDisposable, childrenStage)
                : childrenStage;

            return context => {
                selfAction(context);
                childrenStage.Execute(context);
            };
        }
        else {
            disposable = selfDisposable;
            return selfAction;
        }
    }
}
