using System.Runtime.CompilerServices;

namespace Sia;

public sealed partial class World : IReactiveEntityQuery, IEventSender
{
    public event Action<World>? OnDisposed;

    public int Count { get; internal set; }
    public bool IsDisposed { get; private set; }
    public int Version { get; internal set; }

    public WorldDispatcher Dispatcher { get; }
    public IWorldCommandQueue Commands => Volatile.Read(ref _commands) ?? InitializeCommands();

    private WorldCommandQueue? _commands;
    private int _tickThread;
    private bool _tickCommitted;
    private long _tickGeneration;
    private int _stageLifecycleDepth;

    internal readonly ref struct StageLifecycle
    {
        private readonly World _world;

        public StageLifecycle(World world)
        {
            _world = world;
            world._stageLifecycleDepth++;
        }

        public void Dispose() => _world._stageLifecycleDepth--;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WorldCommandQueue InitializeCommands()
    {
        var commands = new WorldCommandQueue(this);
        return Interlocked.CompareExchange(ref _commands, commands, null) ?? commands;
    }

    internal bool CanSkipTick {
        get {
            var thread = Volatile.Read(ref _tickThread);
            if (thread != 0) return thread == Environment.CurrentManagedThreadId;
            // A different thread could have drained the queue while entering its tick.
            return Volatile.Read(ref _commands) is not { IsEmpty: false } && Volatile.Read(ref _tickThread) == 0;
        }
    }

    internal readonly ref struct Tick
    {
        public World? Owner { get; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Tick(World world)
        {
            var thread = Environment.CurrentManagedThreadId;
            if (Volatile.Read(ref world._tickThread) == thread) return;
            if (Interlocked.CompareExchange(ref world._tickThread, thread, 0) != 0) {
                throw new InvalidOperationException("The world is ticking on another thread.");
            }
            // Binding and shutdown acquire the same slot. Validate the state they published.
            if (world.IsDisposed || world.Actor != null) ValidateOwnership(world);
            Owner = world;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ValidateOwnership(World world)
        {
            if (!world.IsDisposed && world.Actor!.IsOwnerThread) return;
            Volatile.Write(ref world._tickThread, 0);
            ObjectDisposedException.ThrowIf(world.IsDisposed, world);
            ThrowNotOwner();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Commit()
        {
            if (Owner is { } world) Volatile.Read(ref world._commands)?.Drain(world);
        }

        public void Dispose()
        {
            if (Owner is { } world) Volatile.Write(ref world._tickThread, 0);
        }
    }

    public ref struct TickScope
    {
        private Tick _tick;
        private readonly long _generation;

        public readonly World? Owner
            => _tick.Owner is { } world && Volatile.Read(ref world._tickGeneration) == _generation
                ? world : null;

        public TickScope(World world)
        {
            world.EnsureOwnerThread();
            ObjectDisposedException.ThrowIf(world.IsDisposed, world);
            _tick = new Tick(world);
            _generation = world._tickGeneration;
        }

        public readonly void Commit()
        {
            if (Owner is not { } world || world._tickCommitted) return;
            world._tickCommitted = true;
            _tick.Commit();
        }

        public void Dispose()
        {
            if (Owner is not { } world) return;
            world._tickCommitted = false;
            Volatile.Write(ref world._tickGeneration, unchecked(_generation + 1));
            _tick.Dispose();
            _tick = default;
        }
    }

    internal EntityStatePool EntityStates { get; } = new();

    private readonly object _actorLifecycleLock = new();
    private WorldActor? _actor;

    public World()
    {
        Dispatcher = new WorldDispatcher(this);
    }

    ~World()
    {
        Dispose(false);
    }

    private void Dispose(bool disposing)
    {
        WorldActor.DisposalScope ownership;
        lock (_actorLifecycleLock) {
            if (IsDisposed) { return; }

            if (_actor is { IsCompleted: false }) {
                if (!disposing) return;
                throw new InvalidOperationException(
                    "The world is bound to a WorldActor that has not completed. " +
                    "Call WorldActor.CompleteAndDispose(...) instead of World.Dispose() directly.");
            }

            ownership = new(_actor);
            try {
                using var tick = disposing ? new Tick(this) : default;
                if (disposing) EnsureLifecycleIdle();
                IsDisposed = true;
            }
            catch {
                ownership.Dispose();
                throw;
            }
        }

        using (ownership) {
            var result = Outcome<Exception>.Success
                .Attempt(this, static (in world) => world.ClearHosts())
                .Attempt(EntityStates, static (in states) => states.Retire())
                .Attempt(this, static (in world) => world.ClearAddons());
            if (_pendingIndexes is not null) {
                foreach (var changes in _pendingIndexes.Values) changes.Dispose();
                _pendingIndexes = null;
            }
            result = NotifyObservers(OnDisposed, this, result)
                .Attempt(Dispatcher, static (in dispatcher) => dispatcher.Clear());
            OnDisposed = null;
            OnAddonCreated = null;
            OnAddonRemoved = null;
            OnEntityHostAdded = null;
            OnEntityHostRemoved = null;
            if (disposing) result.ThrowIfFailed();
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private static Outcome<Exception> NotifyObservers<T>(Action<T>? observers, T value, Outcome<Exception> result)
    {
        foreach (var observer in Delegate.EnumerateInvocationList(observers)) {
            result = result.Attempt((observer, value), static (in call) => call.observer(call.value));
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Send<TEvent>(Entity target, in TEvent e)
        where TEvent : IEvent
        => Dispatcher.Send(target, e);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Execute<TCommand>(Entity target, in TCommand command)
        where TCommand : ICommand
    {
        EnsureOwnerThread();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ThrowIfForeignEntity(target);
        command.Execute(this, target);
        Dispatcher.Publish(target, command);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Execute<TComponent, TCommand>(
        Entity target, ref TComponent component, in TCommand command)
        where TCommand : ICommand<TComponent>
    {
        EnsureOwnerThread();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ThrowIfForeignEntity(target);
        command.Execute(this, target, ref component);
        Dispatcher.Publish(target, command);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfForeignEntity(Entity target)
    {
        var owner = EntityWorldOwner.TryGet(target);
        if (owner is not null && !ReferenceEquals(owner, this)) {
            throw new ArgumentException(
                "The entity belongs to a different world.", nameof(target));
        }
    }

    private void EnsureLifecycleIdle()
    {
        if (HostsInUse || _hostOperationDepth != 0 || _stageLifecycleDepth != 0
            || Dispatcher.IsSending || Dispatcher.PendingAfterSendActionCount != 0
            || _clearingAddons || _activeAddon >= 0 || _initializingQueries.Count != 0) {
            throw new InvalidOperationException("Cannot change world ownership during lifecycle operations.");
        }
        for (int i = 0, remaining = _addonCount; remaining != 0; ++i) {
            if (_addons[i] is { } addon) {
                remaining--;
                if (addon is Scheduler { DisposalErrorMessage: { } message }) {
                    throw new InvalidOperationException(message);
                }
            }
        }
    }

    internal void BindActor(WorldActor actor)
    {
        lock (_actorLifecycleLock) {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (_actor is not null) throw new InvalidOperationException("The world is already bound to an actor.");
            using var tick = new Tick(this);
            if (tick.Owner == null) throw new InvalidOperationException("The world is ticking.");
            EnsureLifecycleIdle();
            Volatile.Write(ref _actor, actor);
        }
    }

    public WorldActor? Actor => Volatile.Read(ref _actor);

    private WorldActor BoundActor => Actor ?? throw new InvalidOperationException("The world is not bound to an actor.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Post(IWorldMessage message) => BoundActor.Post(message);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Post(in CommandRequest request) => BoundActor.Post(request);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Post<TEvent>(Entity target, in TEvent e)
        where TEvent : IEvent
        => BoundActor.Post(target, e);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureOwnerThread()
    {
        var actor = Actor;
        if (actor != null && !actor.IsOwnerThread) ThrowNotOwner();
    }

    private static void ThrowNotOwner()
        => throw new InvalidOperationException(
            "World operations must run on the actor owner thread. " +
            "Post a message to the WorldActor instead.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public WorldEntity Spawn()
        => new(this, this.Create());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public WorldEntity Spawn<TEntity>(in TEntity initial)
        where TEntity : struct, IHList
        => new(this, this.Create(initial));
}
